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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The write-ahead log of the database keeps the size of the largest transaction for as long as a connection
    /// is open. It is flushed before the checks of a repair, which need the disk space to sort in.
    /// </summary>
    public class WriteAheadLogFlushTests : BasicSetupHelper
    {
        private string DBFILE_LOG => DBFILE + "-wal";

        private async Task BackupAsync(Dictionary<string, string?> options)
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "content");
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false));
        }

        [Test]
        [Category("Repair")]
        public async Task FlushEmptiesTheLogAnOpenConnectionLeftBehind_Async()
        {
            await BackupAsync(new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" }).ConfigureAwait(false);

            // A connection that stays open, as the log is removed when the last connection closes
            using var writer = await SQLiteLoader.LoadConnectionAsync(DBFILE).ConfigureAwait(false);
            using (var command = writer.CreateCommand())
            {
                command.CommandText = @"
                    CREATE TABLE ""FlushTest"" (""Value"" TEXT NOT NULL);
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000)
                    INSERT INTO ""FlushTest"" SELECT 'a row that takes up some room in the log ' || i FROM n;";
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            Assert.That(new FileInfo(DBFILE_LOG).Length, Is.GreaterThan(100 * 1024), "The rows should be in the log");

            var flush = await LocalDatabase.FlushWriteAheadLogAsync(DBFILE, CancellationToken.None).ConfigureAwait(false);

            Assert.That(flush.Complete, Is.True, "Nothing should keep the log from being moved");
            Assert.That(flush.LogBytesBefore, Is.GreaterThan(100 * 1024), "The flush should report the size the log had");
            Assert.That(flush.LogBytesAfter, Is.EqualTo(0), "The flush should report the log as empty");
            Assert.That(new FileInfo(DBFILE_LOG).Length, Is.EqualTo(0), "The log should be empty after the flush");

            using (var command = writer.CreateCommand())
            {
                command.CommandText = @"SELECT COUNT(*) FROM ""FlushTest""";
                Assert.That(Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false)), Is.EqualTo(20000), "The rows should be in the database");
            }
        }

        [Test]
        [Category("Repair")]
        public async Task RepairAfterAFlushLeavesTheBackupIntact_Async()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            await BackupAsync(options).ConfigureAwait(false);

            // Without a database the repair recreates it, and then runs its checks on the recreated database
            File.Delete(DBFILE);
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var results = await c.RepairAsync().ConfigureAwait(false);
                Assert.That(results.Errors, Is.Empty, "The recreate and the checks after it should succeed");
                Assert.That(results.Warnings.Where(x => x.Contains("WriteAheadLogNotFlushed")), Is.Empty, "The log should be flushed before the checks");
            }

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false));
        }
    }
}
