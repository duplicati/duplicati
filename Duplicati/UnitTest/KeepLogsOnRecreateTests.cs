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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main.Database;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The log of the earlier runs is kept when the local database is recreated, as it is often
    /// what is needed to find out why the database had to be recreated (issue #2365)
    /// </summary>
    [TestFixture]
    public class KeepLogsOnRecreateTests : BasicSetupHelper
    {
        private Dictionary<string, string?> Options => TestOptions.Expand(new { no_encryption = true });

        private async Task BackupAsync()
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
            using var c = new Library.Main.Controller("file://" + TARGETFOLDER, Options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }

        private async Task RepairAsync()
        {
            using var c = new Library.Main.Controller("file://" + TARGETFOLDER, Options, null);
            TestUtils.AssertResults(await c.RepairAsync());
        }

        /// <summary>
        /// The log entries, oldest first, as "table: text"
        /// </summary>
        private async Task<List<string>> ReadLogAsync()
        {
            await using var con = await SQLiteLoader.LoadConnectionAsync(DBFILE);
            await using var cmd = con.CreateCommand();
            var result = new List<string>();
            await using (var rd = await cmd.SetCommandAndParameters(@"SELECT ""Type"", ""Message"" FROM ""LogData"" ORDER BY ""ID""").ExecuteReaderAsync(CancellationToken.None))
                while (await rd.ReadAsync())
                    result.Add($"LogData: {rd.GetString(0)} {rd.GetString(1)}");
            await using (var rd = await cmd.SetCommandAndParameters(@"SELECT ""Operation"", ""Path"" FROM ""RemoteOperation"" ORDER BY ""ID""").ExecuteReaderAsync(CancellationToken.None))
                while (await rd.ReadAsync())
                    result.Add($"RemoteOperation: {rd.GetString(0)} {rd.GetString(1)}");
            return result;
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var con = await SQLiteLoader.LoadConnectionAsync(DBFILE);
            await using var cmd = con.CreateCommand();
            await cmd.SetCommandAndParameters(sql).ExecuteNonQueryAsync(CancellationToken.None);
        }

        /// <summary>
        /// A repair that cannot use the database sets it aside and recreates it, with the log
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task ARecreateOfAnUnusableDatabaseKeepsTheLogAsync()
        {
            await BackupAsync();
            var before = await ReadLogAsync();
            Assert.That(before.Any(x => x.StartsWith("RemoteOperation: put ")), Is.True);
            Assert.That(before.Any(x => x.StartsWith("LogData: Result ") && x.Contains("\"MainOperation\":\"Backup\"")), Is.True);

            // The repair recreates a database that knows no remote volumes
            await ExecuteAsync(@"DELETE FROM ""Remotevolume""");
            await RepairAsync();

            var after = await ReadLogAsync();
            Assert.That(after.Where(x => x.StartsWith("LogData: ")).Take(before.Count(x => x.StartsWith("LogData: "))), Is.EqualTo(before.Where(x => x.StartsWith("LogData: "))), "The old log comes first, in its order");
            Assert.That(after.Where(x => x.StartsWith("RemoteOperation: ")).Take(before.Count(x => x.StartsWith("RemoteOperation: "))), Is.EqualTo(before.Where(x => x.StartsWith("RemoteOperation: "))), "The old remote log comes first, in its order");
            Assert.That(after.Any(x => x.StartsWith("LogData: Result ") && x.Contains("\"MainOperation\":\"Repair\"")), Is.True, "The repair adds its own result");
        }

        /// <summary>
        /// Deleting the database keeps its log next to it until the recreate takes it back
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task ARecreateAfterDeletingTheDatabaseKeepsTheLogAsync()
        {
            await BackupAsync();
            var before = await ReadLogAsync();

            await Library.Main.Database.Local.LocalJobLog.DeleteDatabaseKeepingLogAsync(DBFILE, CancellationToken.None);
            Assert.That(File.Exists(DBFILE), Is.False);
            Assert.That(File.Exists(Library.Main.Database.Local.LocalJobLog.GetSetAsidePath(DBFILE)), Is.True);

            await RepairAsync();

            var after = await ReadLogAsync();
            Assert.That(after.Where(x => x.StartsWith("LogData: ")).Take(before.Count(x => x.StartsWith("LogData: "))), Is.EqualTo(before.Where(x => x.StartsWith("LogData: "))));
            Assert.That(after.Where(x => x.StartsWith("RemoteOperation: ")).Take(before.Count(x => x.StartsWith("RemoteOperation: "))), Is.EqualTo(before.Where(x => x.StartsWith("RemoteOperation: "))));
            Assert.That(File.Exists(Library.Main.Database.Local.LocalJobLog.GetSetAsidePath(DBFILE)), Is.False, "The kept log is in the database now");
        }
    }
}
