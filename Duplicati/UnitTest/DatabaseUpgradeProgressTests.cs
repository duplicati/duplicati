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

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// An upgrade of the local database runs when an operation opens it, and can take hours on a
/// large database. It reports how far it is, so the progress bar is not empty all that time.
/// </summary>
[TestFixture]
[Category("Database")]
public class DatabaseUpgradeProgressTests : BasicSetupHelper
{
    /// <summary>
    /// Keeps the progress object the operation gives to its message sink, which is where the
    /// server reads the progress from, and reads it each time the upgrader says that a version
    /// is done. The upgrade runs before the operation sends its log to the sink, so the log is
    /// read from a scope around the operation. It is written on the thread of the upgrade, right
    /// after the progress is reported, so the value read is the one reported for that version.
    /// </summary>
    private sealed class UpgradeProgressSink : IMessageSink, ILogDestination
    {
        public volatile IOperationProgress? Progress;
        public readonly ConcurrentQueue<float> AtEachVersion = new();

        public void BackendEvent(BackendActionType action, BackendEventType type, string? path, long size) { }
        public void SetBackendProgress(IBackendProgress progress) { }
        public void SetOperationProgress(IOperationProgress progress) => Progress = progress;

        public void WriteMessage(LogEntry entry)
        {
            if (entry.Id?.EndsWith("UpgradedDatabaseVersion") == true)
            {
                var progress = -1f;
                Progress?.UpdateOverall(out _, out progress, out _, out _, out _, out _, out _);
                AtEachVersion.Enqueue(progress);
            }
        }
    }

    /// <summary>
    /// Takes a database at the latest version back two versions, with the downgrade scripts that
    /// an older release would run, so the upgrader has two versions to go
    /// </summary>
    /// <param name="dbfile">The database</param>
    private static async Task RewindTwoVersionsAsync(string dbfile)
    {
        using var db = await SQLiteLoader.LoadConnectionAsync(dbfile);
        DatabaseUpgrader.UpgradeDatabase(db, dbfile, typeof(DatabaseSchemaMarker));

        var scripts = DatabaseUpgrader.GetSchemaScripts(typeof(DatabaseSchemaMarker));
        var latest = scripts.LatestVersion;
        using var cmd = db.CreateCommand();
        foreach (var version in new[] { latest, latest - 1 })
        {
            var downgrade = scripts.GetDowngradeScript(version);
            Assert.That(downgrade, Is.Not.Null, $"Version {version} has no downgrade script");
            cmd.CommandText = downgrade;
            await cmd.ExecuteNonQueryAsync();
        }

        cmd.CommandText = @"UPDATE ""Version"" SET ""Version"" = " + (latest - 2);
        await cmd.ExecuteNonQueryAsync();
        await db.CloseAsync();
    }

    [Test]
    public async Task AnUpgradeReportsHowFarItIsAsync()
    {
        // A folder of its own, so the copies the upgrader keeps are deleted with it
        using var folder = new TempFolder();
        var dbfile = System.IO.Path.Combine(folder, "local.sqlite");
        await RewindTwoVersionsAsync(dbfile);

        var reported = new List<float>();
        using (var db = await SQLiteLoader.LoadConnectionAsync(dbfile))
        using (DatabaseUpgrader.ReportUpgradeProgressTo(reported.Add))
            DatabaseUpgrader.UpgradeDatabase(db, dbfile, typeof(DatabaseSchemaMarker));

        Assert.Multiple(() =>
        {
            Assert.That(reported.First(), Is.EqualTo(0f), "the upgrade starts from nothing");
            Assert.That(reported, Does.Contain(0.5f), "one of the two versions is done");
            Assert.That(reported.Last(), Is.EqualTo(1f), "the upgrade ends done");
            Assert.That(reported, Is.Ordered, "the progress does not go back");
        });
    }

    [Test]
    public async Task NothingIsReportedOutsideTheScopeOrWithoutAnUpgradeAsync()
    {
        // A folder of its own, so the copies the upgrader keeps are deleted with it
        using var folder = new TempFolder();
        var dbfile = System.IO.Path.Combine(folder, "local.sqlite");
        await RewindTwoVersionsAsync(dbfile);

        var reported = new List<float>();
        using (DatabaseUpgrader.ReportUpgradeProgressTo(reported.Add))
        {
        }

        using (var db = await SQLiteLoader.LoadConnectionAsync(dbfile))
            DatabaseUpgrader.UpgradeDatabase(db, dbfile, typeof(DatabaseSchemaMarker));

        // The database is now at the latest version, so there is nothing to upgrade
        using (var db = await SQLiteLoader.LoadConnectionAsync(dbfile))
        using (DatabaseUpgrader.ReportUpgradeProgressTo(reported.Add))
            DatabaseUpgrader.UpgradeDatabase(db, dbfile, typeof(DatabaseSchemaMarker));

        Assert.That(reported, Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    public async Task ABackupShowsTheProgressOfTheDatabaseUpgradeAsync()
    {
        System.IO.File.WriteAllText(System.IO.Path.Combine(DATAFOLDER, "a.txt"), "some data");

        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        await RewindTwoVersionsAsync(DBFILE);

        var sink = new UpgradeProgressSink();
        using (Log.StartScope(sink, LogMessageType.Verbose))
        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, sink))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Half way after the first version, and back to 0 once done, for the phase that follows
        Assert.That(sink.AtEachVersion.ToArray(), Is.EqualTo(new[] { 0.5f, 0f }));
    }
}
