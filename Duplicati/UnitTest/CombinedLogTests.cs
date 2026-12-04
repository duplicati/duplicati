// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The log of a backup read together with the server log for that backup (#1152)
/// </summary>
[TestFixture]
public class CombinedLogTests
{
    private static CombinedLogEntryDto Entry(string source, long timestamp, long id)
        => new(source, timestamp, "Error", $"{source} {id}", null, id, null);

    /// <summary>
    /// A log held in memory, the way the database reads it
    /// </summary>
    private static CombinedLog.Source InMemory(IEnumerable<CombinedLogEntryDto> entries)
    {
        var list = entries.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.ID).ToList();
        return new CombinedLog.Source(
            (before, limit) => list.Where(x => before == null || x.Timestamp < before).Take(limit),
            at => list.Where(x => x.Timestamp == at));
    }

    [Test]
    public void TheEntriesOfBothLogsAreMergedTheNewestFirst()
    {
        var backup = InMemory([Entry("Backup", 10, 1), Entry("Backup", 30, 2)]);
        var server = InMemory([Entry("Server", 20, 1), Entry("Server", 40, 2)]);

        var (entries, next) = CombinedLog.ReadPage([backup, server], null, 100);

        Assert.That(entries.Select(x => (x.Source, x.Timestamp)), Is.EqualTo(new[] { ("Server", 40L), ("Backup", 30L), ("Server", 20L), ("Backup", 10L) }));
        Assert.That(next, Is.Null, "there are no older entries");
    }

    [Test]
    public void PagingReadsEveryEntryOnceAndNeverSplitsASecond()
    {
        // Many entries share a second, in both logs
        var backupEntries = Enumerable.Range(1, 40).Select(i => Entry("Backup", 100 + i / 7, i)).ToList();
        var serverEntries = Enumerable.Range(1, 30).Select(i => Entry("Server", 100 + i / 5, i)).ToList();
        var sources = new[] { InMemory(backupEntries), InMemory(serverEntries) };

        var read = new List<CombinedLogEntryDto>();
        long? offset = null;
        for (var page = 0; page < 100; page++)
        {
            var (entries, next) = CombinedLog.ReadPage(sources, offset, 10);
            read.AddRange(entries);
            Assert.That(entries.Select(x => x.Timestamp), Is.Ordered.Descending);
            if (next == null)
                break;

            Assert.That(entries.Min(x => x.Timestamp), Is.EqualTo(next), "a page ends with all the entries of its last second");
            offset = next;
        }

        Assert.That(read.Select(x => (x.Source, x.ID)), Is.EquivalentTo(backupEntries.Concat(serverEntries).Select(x => (x.Source, x.ID))),
            "every entry is read once");
    }

    [Test]
    public void TheServerLogIsReadForTheBackupOnly()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"CREATE TABLE ""ErrorLog"" (""BackupID"" INTEGER, ""Message"" TEXT NOT NULL, ""Exception"" TEXT, ""Timestamp"" INTEGER NOT NULL);
            INSERT INTO ""ErrorLog"" VALUES (1, 'first', NULL, 10), (2, 'other', 'boom', 20), (1, 'second', 'trace', 30), (-1, 'none', NULL, 40);";
        cmd.ExecuteNonQuery();

        var entries = CombinedLog.ReadServerLog(cmd, 1, null, null, null);
        Assert.That(entries.Select(x => (x.Message, x.Exception, x.Timestamp, x.Source, x.Type)),
            Is.EqualTo(new[] { ("second", (string?)"trace", 30L, "Server", "Error"), ("first", (string?)null, 10L, "Server", "Error") }));

        Assert.That(CombinedLog.ReadServerLog(cmd, 1, 30, null, null).Select(x => x.Message), Is.EqualTo(new[] { "first" }), "older than the offset");
        Assert.That(CombinedLog.ReadServerLog(cmd, 1, null, 30, null).Select(x => x.Message), Is.EqualTo(new[] { "second" }), "at a second");
        Assert.That(CombinedLog.ReadServerLog(cmd, 1, null, null, 1).Select(x => x.Message), Is.EqualTo(new[] { "second" }), "limited");
    }

    [Test]
    public void TheLogOfABackupAndOfASyncJobIsRead([Values(true, false)] bool withOperation)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        // The log of a sync job has no operation IDs
        cmd.CommandText = withOperation
            ? @"CREATE TABLE ""LogData"" (""ID"" INTEGER PRIMARY KEY, ""OperationID"" INTEGER NOT NULL, ""Timestamp"" INTEGER NOT NULL, ""Type"" TEXT NOT NULL, ""Message"" TEXT NOT NULL, ""Exception"" TEXT NULL);
                INSERT INTO ""LogData"" VALUES (1, 7, 10, 'Result', '{}', NULL), (2, 8, 20, 'Error', 'failed', 'trace');"
            : @"CREATE TABLE ""LogData"" (""ID"" INTEGER PRIMARY KEY AUTOINCREMENT, ""Timestamp"" INTEGER NOT NULL, ""Type"" TEXT NOT NULL, ""Message"" TEXT NOT NULL, ""Exception"" TEXT NULL);
                INSERT INTO ""LogData"" VALUES (1, 10, 'Result', '{}', NULL), (2, 20, 'Error', 'failed', 'trace');";
        cmd.ExecuteNonQuery();

        var entries = CombinedLog.ReadBackupLog(cmd, null, null, null);
        Assert.That(entries.Select(x => (x.ID, x.Timestamp, x.Type, x.Message, x.Exception, x.Source)),
            Is.EqualTo(new[] { (2L, 20L, "Error", "failed", (string?)"trace", "Backup"), (1L, 10L, "Result", "{}", (string?)null, "Backup") }));
        Assert.That(entries.Select(x => x.OperationID), Is.EqualTo(withOperation ? new long?[] { 8, 7 } : new long?[] { null, null }));
    }
}
