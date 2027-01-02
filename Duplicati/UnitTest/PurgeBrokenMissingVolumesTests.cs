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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// What purge-broken-files removes when the missing files are not, or not only, data files that a
/// version needs.
/// </summary>
[TestFixture]
public class PurgeBrokenMissingVolumesTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private string[] RemoteFiles(string pattern)
        => Directory.GetFiles(TARGETFOLDER, pattern).OrderBy(x => x).ToArray();

    private void WriteFile(string name, int seed)
    {
        var data = new byte[100 * 1024];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, name), data);
    }

    /// <summary>
    /// Runs a backup and returns the data files it uploaded
    /// </summary>
    private async Task<string[]> BackupAsync()
    {
        var before = RemoteFiles("*.dblock.*");
        using var c = new Controller(Target, TestOptions.Expand(new { no_auto_compact = true }), null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        return RemoteFiles("*.dblock.*").Except(before).ToArray();
    }

    private async Task<IPurgeBrokenFilesResults> PurgeBrokenAsync(object options)
    {
        using var c = new Controller(Target, TestOptions.Expand(options), null);
        var result = await c.PurgeBrokenFilesAsync(null);
        Assert.That(result.Errors, Is.Empty);
        return result;
    }

    private async Task<int> VersionCountAsync()
    {
        using var c = new Controller(Target, TestOptions, null);
        return (await c.ListAsync()).Filesets.Count();
    }

    /// <summary>
    /// Makes three versions and deletes the one in the middle, so a data file is left that no version needs
    /// </summary>
    /// <returns>The data file that is no longer needed</returns>
    private async Task<string> MakeUnusedDataFileAsync()
    {
        WriteFile("kept", 1);
        await BackupAsync();
        WriteFile("removed", 2);
        var unused = (await BackupAsync()).Single();
        File.Delete(Path.Combine(DATAFOLDER, "removed"));
        WriteFile("kept", 3);
        await BackupAsync();

        using var c = new Controller(Target, TestOptions.Expand(new { version = 1, no_auto_compact = true }), null);
        TestUtils.AssertResults(await c.DeleteAsync());
        return unused;
    }

    [Test]
    [Category("Purge")]
    public async Task AMissingDataFileThatNoVersionNeedsIsPurged()
    {
        File.Delete(await MakeUnusedDataFileAsync());
        WriteFile("new", 4);

        using (var c = new Controller(Target, TestOptions, null))
            Assert.CatchAsync<UserInformationException>(async () => await c.BackupAsync([DATAFOLDER]));

        // A dry run must leave the problem in place
        await PurgeBrokenAsync(new { dry_run = true });
        using (var c = new Controller(Target, TestOptions, null))
            Assert.CatchAsync<UserInformationException>(async () => await c.BackupAsync([DATAFOLDER]));

        await PurgeBrokenAsync(new { });
        await BackupAsync();
        Assert.That(await VersionCountAsync(), Is.EqualTo(3));

        using (var c = new Controller(Target, TestOptions.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(null));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore");
    }

    [Test]
    [Category("Purge")]
    public async Task TheDatabaseIsNotChangedWhenTheCheckAfterThePurgeFails()
    {
        WriteFile("kept", 1);
        await BackupAsync();
        WriteFile("removed", 2);
        var dataFile = (await BackupAsync()).Single();
        var filelist = RemoteFiles("*.dlist.*").Last();

        // Leave the files of a version in the database without the version, so removing its data makes them invalid
        await using (var db = await SQLiteLoader.LoadConnectionAsync(DBFILE))
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = @"
                DELETE FROM ""FilesetEntry"" WHERE ""FilesetID"" = (SELECT MAX(""ID"") FROM ""Fileset"");
                DELETE FROM ""Fileset"" WHERE ""ID"" = (SELECT MAX(""ID"") FROM ""Fileset"");
                DELETE FROM ""RemoteVolume"" WHERE ""Name"" = @Name;";
            cmd.Parameters.AddWithValue("@Name", Path.GetFileName(filelist));
            await cmd.ExecuteNonQueryAsync();
        }
        File.Delete(filelist);
        File.Delete(dataFile);

        using (var c = new Controller(Target, TestOptions, null))
            Assert.ThrowsAsync<DatabaseInconsistencyException>(async () => await c.PurgeBrokenFilesAsync(null));

        await using (var db = await SQLiteLoader.LoadConnectionAsync(DBFILE))
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = @"SELECT ""State"" FROM ""RemoteVolume"" WHERE ""Name"" = @Name";
            cmd.Parameters.AddWithValue("@Name", Path.GetFileName(dataFile));
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("Uploaded").Or.EqualTo("Verified"));
        }
    }

    [Test]
    [Category("Purge")]
    public async Task NothingIsPurgedWhenOnlyAnotherVersionIsBroken()
    {
        WriteFile("first", 1);
        var oldest = (await BackupAsync()).Single();
        File.Delete(Path.Combine(DATAFOLDER, "first"));
        WriteFile("second", 2);
        await BackupAsync();
        File.Delete(oldest);

        var scoped = await PurgeBrokenAsync(new { version = 0 });
        Assert.That(scoped.Warnings.Any(x => x.Contains("BrokenFilesetsOutsideSelection")), Is.True, string.Join("\n", scoped.Warnings));

        // The broken version is still found, and can be purged
        var full = await PurgeBrokenAsync(new { });
        Assert.That(full.PurgeResults ?? (object?)full.DeleteResults, Is.Not.Null);
        await BackupAsync();
    }

    [Test]
    [Category("Purge")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AVersionWithOnlyItsFilelistMissingIsKept(bool dataFileMissing)
    {
        WriteFile("a", 1);
        await BackupAsync();
        WriteFile("b", 2);
        await BackupAsync();
        WriteFile("c", 3);
        var newest = (await BackupAsync()).Single();

        // The version in the middle has all its data
        File.Delete(RemoteFiles("*.dlist.*")[1]);
        if (dataFileMissing)
            File.Delete(newest);

        var result = await PurgeBrokenAsync(new { });
        Assert.That(result.Warnings.Any(x => x.Contains("MissingFilelistsNotPurged")), Is.True, string.Join("\n", result.Warnings));

        using (var c = new Controller(Target, TestOptions, null))
            TestUtils.AssertResults(await c.RepairAsync());
        await BackupAsync();

        // Without its data file, the newest version no longer has the file, so the backup adds a version
        var versions = dataFileMissing ? 4 : 3;
        Assert.That(await VersionCountAsync(), Is.EqualTo(versions));
        Assert.That(RemoteFiles("*.dlist.*"), Has.Length.EqualTo(versions));

        // The version whose filelist was made again can be restored
        File.Delete(Path.Combine(DATAFOLDER, "c"));
        using (var c = new Controller(Target, TestOptions.Expand(new { restore_path = RESTOREFOLDER, version = versions - 2 }), null))
            TestUtils.AssertResults(await c.RestoreAsync(null));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore");
    }

    [Test]
    [Category("Purge")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AMissingIndexFileIsLeftForTheRepair(bool dataFileMissing)
    {
        WriteFile("a", 1);
        await BackupAsync();
        var indexFiles = RemoteFiles("*.dindex.*");
        WriteFile("b", 2);
        var newest = (await BackupAsync()).Single();

        File.Delete(RemoteFiles("*.dindex.*").Except(indexFiles).Single());
        if (dataFileMissing)
            File.Delete(newest);

        // With its data file gone as well, the index file has nothing to describe, and is dropped with it
        var result = await PurgeBrokenAsync(new { });
        Assert.That(result.Warnings.Any(x => x.Contains("MissingIndexFilesNotPurged")), Is.EqualTo(!dataFileMissing), string.Join("\n", result.Warnings));

        if (!dataFileMissing)
        {
            using var c = new Controller(Target, TestOptions, null);
            TestUtils.AssertResults(await c.RepairAsync());
            Assert.That(RemoteFiles("*.dindex.*"), Has.Length.EqualTo(RemoteFiles("*.dblock.*").Length));
        }

        await BackupAsync();

        using (var c = new Controller(Target, TestOptions.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(null));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore");
    }
}
