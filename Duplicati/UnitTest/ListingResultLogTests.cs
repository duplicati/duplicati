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
using System.IO;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.SQLiteHelper;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Every version list and every folder that is opened in the UI is an operation of its own.
    /// Each of them used to add an entry to the job log, between the entries of the backups.
    /// </summary>
    [TestFixture]
    public class ListingResultLogTests : BasicSetupHelper
    {
        /// <summary>
        /// Reads the names of the operations that have a result in the job log, the oldest first.
        /// </summary>
        private async Task<List<string?>> ReadLoggedOperationsAsync()
        {
            var operations = new List<string?>();
            await using var con = await SQLiteLoader.LoadConnectionAsync(DBFILE);
            await using var cmd = con.CreateCommand();
            cmd.SetCommandAndParameters(@"SELECT ""Message"" FROM ""LogData"" WHERE ""Type"" = 'Result' ORDER BY ""ID""");
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                operations.Add((string?)JObject.Parse(rd.ConvertValueToString(0) ?? "")["MainOperation"]);

            return operations;
        }

        /// <summary>
        /// Makes a backup of a single file and returns the options it was made with.
        /// </summary>
        private async Task<Dictionary<string, string?>> BackupAsync()
        {
            var testopts = TestOptions.Expand(new { no_encryption = true });
            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "some data");
            using (var c = new Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

            Assert.That(await ReadLoggedOperationsAsync(), Is.EqualTo(new[] { "Backup" }));
            return testopts;
        }

        private static readonly Dictionary<string, Func<Controller, string, Task<IBasicResults>>> Listings = new()
        {
            ["Filesets"] = async (c, _) => await c.ListFilesetsAsync(),
            ["Folder"] = async (c, folder) => await c.ListFolderAsync([folder], 0, 100, false),
            ["FileVersions"] = async (c, folder) => await c.ListFileVersionsAsync([Path.Combine(folder, "file.txt")], 0, 100),
            ["Search"] = async (c, _) => await c.SearchEntriesAsync(null, new Library.Utility.FilterExpression("*file*"), false, 0, 100, false, false),
            ["List"] = async (c, _) => await c.ListAsync("*"),
        };

        [Test]
        [Category("Serialization")]
        [TestCase("Filesets")]
        [TestCase("Folder")]
        [TestCase("FileVersions")]
        [TestCase("Search")]
        [TestCase("List")]
        public async Task AListingIsNotWrittenToTheJobLogAsync(string listing)
        {
            var testopts = await BackupAsync();

            using (var c = new Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await Listings[listing](c, Library.Common.IO.Util.AppendDirSeparator(DATAFOLDER)));

            Assert.That(await ReadLoggedOperationsAsync(), Is.EqualTo(new[] { "Backup" }), "The listing was written to the job log");
        }

        /// <summary>
        /// A listing that fails is still written, as the job log is where the reason can be found.
        /// </summary>
        [Test]
        [Category("Serialization")]
        public async Task AListingThatFailsIsWrittenToTheJobLogAsync()
        {
            var testopts = await BackupAsync();

            await using (var con = await SQLiteLoader.LoadConnectionAsync(DBFILE))
            await using (var cmd = con.CreateCommand())
                await cmd.SetCommandAndParameters(@"ALTER TABLE ""Fileset"" RENAME TO ""FilesetGone""").ExecuteNonQueryAsync();

            using (var c = new Controller("file://" + TARGETFOLDER, testopts, null))
                Assert.That(async () => await c.ListFilesetsAsync(), Throws.Exception);

            Assert.That(await ReadLoggedOperationsAsync(), Has.Count.EqualTo(2), "The failed listing is missing in the job log");
        }

        /// <summary>
        /// Other operations that are started by hand are still written.
        /// </summary>
        [Test]
        [Category("Serialization")]
        public async Task ATestIsWrittenToTheJobLogAsync()
        {
            var testopts = await BackupAsync();

            using (var c = new Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await c.TestAsync(1));

            Assert.That(await ReadLoggedOperationsAsync(), Is.EqualTo(new[] { "Backup", "Test" }));
        }
    }
}
