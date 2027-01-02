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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The replacement for lost metadata was stored before the first version was purged. A version that does
/// not use it removes everything that is not referenced, and with it the replacement, so the purge of the
/// next version stopped with "cannot be used as replacement metadata".
/// </summary>
[TestFixture]
public class PurgeReplacementMetadataOrderTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private string[] DataFiles()
        => Directory.GetFiles(TARGETFOLDER, "*.dblock.*");

    private async Task BackupAsync()
    {
        using var c = new Controller(Target, TestOptions.Expand(new { dblock_size = "200kb" }), null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    /// <summary>
    /// Finds a data file that holds only contents of the large file
    /// </summary>
    private async Task<string> FindDataFileOfTheLargeFileAsync()
    {
        using var db = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = @"
            SELECT ""Name"" FROM ""Remotevolume""
            WHERE ""Type"" = 'Blocks'
                AND ""ID"" IN (SELECT ""VolumeID"" FROM ""Block"")
                AND ""ID"" NOT IN (
                    SELECT ""Block"".""VolumeID"" FROM ""Block""
                    JOIN ""BlocksetEntry"" ON ""BlocksetEntry"".""BlockID"" = ""Block"".""ID""
                    WHERE ""BlocksetEntry"".""BlocksetID"" NOT IN (SELECT ""BlocksetID"" FROM ""FileLookup"" WHERE ""Path"" = 'large')
                )
            LIMIT 1";
        return (string)(await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException("No data file holds only the large file"));
    }

    [Test]
    [Category("Purge")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AVersionThatNeedsNoReplacementDoesNotRemoveIt(bool firstVersionBroken)
    {
        var data = new byte[900 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "large"), data);
        var small = Path.Combine(DATAFOLDER, "small");
        File.WriteAllText(small, "small");
        await BackupAsync();
        var first = DataFiles();

        // Only the metadata of the small file changes, and it is stored in the data file of the second version
        File.SetLastWriteTimeUtc(small, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(DATAFOLDER, "second"), "second");
        await BackupAsync();

        foreach (var file in DataFiles().Except(first))
            File.Delete(file);
        if (firstVersionBroken)
            File.Delete(Path.Combine(TARGETFOLDER, await FindDataFileOfTheLargeFileAsync()));

        using (var c = new Controller(Target, TestOptions, null))
            Assert.That((await c.PurgeBrokenFilesAsync(null)).Errors, Is.Empty);

        using (var c = new Controller(Target, TestOptions, null))
        {
            var newest = (await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)).ToArray();
            Assert.That(newest, Has.Member("small"));
            Assert.That(newest.Contains("large"), Is.EqualTo(!firstVersionBroken));
        }

        await BackupAsync();
        using (var c = new Controller(Target, TestOptions.Expand(new { full_remote_verification = true }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
    }

    /// <summary>
    /// A dry run rolls back after each version, so the replacement is obtained again for every version
    /// that needs it. The dry run must not change the destination, and the purge must work after it.
    /// </summary>
    [Test]
    [Category("Purge")]
    public async Task ADryRunWithTwoVersionsThatNeedTheReplacementChangesNothing()
    {
        var small = Path.Combine(DATAFOLDER, "small");
        File.WriteAllText(small, "small");
        await BackupAsync();
        var first = DataFiles();

        // Only the metadata of the small file changes, and each version stores it in its own data file.
        // The versions are spaced out, as a rewritten version needs an unused second between its neighbours.
        await Task.Delay(TimeSpan.FromSeconds(2));
        File.SetLastWriteTimeUtc(small, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await BackupAsync();
        await Task.Delay(TimeSpan.FromSeconds(2));
        File.SetLastWriteTimeUtc(small, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await BackupAsync();

        var lost = DataFiles().Except(first).ToArray();
        Assert.That(lost, Has.Length.EqualTo(2));
        foreach (var file in lost)
            File.Delete(file);

        var before = Directory.GetFiles(TARGETFOLDER).Order().ToArray();
        using (var c = new Controller(Target, TestOptions.Expand(new { dry_run = true }), null))
        {
            var res = await c.PurgeBrokenFilesAsync(null);
            Assert.That(res.Errors, Is.Empty);
            Assert.That(res.PurgeResults?.RewrittenFileLists, Is.EqualTo(2));
        }
        Assert.That(Directory.GetFiles(TARGETFOLDER).Order().ToArray(), Is.EqualTo(before));

        using (var c = new Controller(Target, TestOptions, null))
            Assert.That((await c.PurgeBrokenFilesAsync(null)).Errors, Is.Empty);

        for (var version = 0; version < 3; version++)
            using (var c = new Controller(Target, TestOptions.Expand(new { version }), null))
                Assert.That((await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)), Has.Member("small"));

        await BackupAsync();
        using (var c = new Controller(Target, TestOptions.Expand(new { full_remote_verification = true }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
    }
}
