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
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The same block can be in two volumes, such as after a compact that was interrupted. When the volume it
/// is read from is lost, the block is still there, so the files that use it are not broken.
/// </summary>
public class BrokenFilesDuplicateBlockTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private Dictionary<string, string> Options => TestOptions.Expand(new
    {
        no_encryption = true,
        no_auto_compact = true,
        // Small blocks, so a file can have more than one block and a list of them
        blocksize = "10kb",
        number_of_retries = 0
    });

    private void WriteFile(string name, int seed, int size)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, name), data);
    }

    private string RemoteFile(string type) => Directory.GetFiles(TARGETFOLDER, $"*.{type}.*").Single();

    private void Execute(string sql, params string[] volumes)
    {
        using var db = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < volumes.Length; i++)
            cmd.Parameters.AddWithValue($"@Volume{i}", Path.GetFileName(volumes[i]));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Makes a backup of two files where another volume also has the blocks of the first one, or of both
    /// </summary>
    /// <param name="ofBoth">True if the other volume has the blocks of both files</param>
    /// <returns>The volume the blocks are read from, and the other one</returns>
    private async Task<(string First, string Second)> MakeBackupWithDuplicateBlocksAsync(bool ofBoth)
    {
        // The file that is in both volumes has several blocks, so its list of blocks needs a copy too
        WriteFile("both.bin", 1, 35 * 1024);
        WriteFile("first.bin", 2, 5 * 1024);
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        var first = RemoteFile("dblock");

        // Another backup of the same files, where the second one can have changed
        var kept = Path.Combine(RESTOREFOLDER, "kept");
        Directory.CreateDirectory(kept);
        foreach (var file in Directory.GetFiles(TARGETFOLDER))
            File.Move(file, Path.Combine(kept, Path.GetFileName(file)));
        File.Delete(DBFILE);
        if (!ofBoth)
            WriteFile("first.bin", 3, 5 * 1024);
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        var second = RemoteFile("dblock");

        // The volume of that backup is added to the first backup
        File.Delete(RemoteFile("dlist"));
        foreach (var file in Directory.GetFiles(kept))
            File.Move(file, Path.Combine(TARGETFOLDER, Path.GetFileName(file)));
        File.Delete(DBFILE);
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        // Which of the two volumes the blocks are read from depends on the names of the files
        Execute(@"
            UPDATE ""Block"" SET ""VolumeID"" = (SELECT ""ID"" FROM ""RemoteVolume"" WHERE ""Name"" = @Volume0)
            WHERE ""ID"" IN (SELECT ""BlockID"" FROM ""DuplicateBlock"");
            UPDATE ""DuplicateBlock"" SET ""VolumeID"" = (SELECT ""ID"" FROM ""RemoteVolume"" WHERE ""Name"" = @Volume1);
        ", first, second);
        return (first, second);
    }

    private async Task<string[]> ListBrokenFilesAsync()
    {
        using var c = new Controller(Target, Options, null);
        var result = await c.ListBrokenFilesAsync(null);
        // The path of a folder ends with a separator and has no file name. It is kept in the list,
        // so a folder that is broken is not overlooked.
        return (result.BrokenFiles ?? []).SelectMany(x => x.Item3).Select(x => Path.GetFileName(x.Item1)).Select(x => x.Length > 0 ? x : FOLDER).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The name that <see cref="ListBrokenFilesAsync"/> gives a folder
    /// </summary>
    private const string FOLDER = "<folder>";

    /// <summary>
    /// Makes the database again from the files at the destination, and checks all of them against it.
    /// This fails if the destination still has a file that depends on the lost volume.
    /// </summary>
    private async Task RecreateAndTestAsync()
    {
        File.Delete(DBFILE);
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.RepairAsync());
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileWhoseBlocksAreInAnotherVolumeIsNotPurgedAsync()
    {
        var (first, _) = await MakeBackupWithDuplicateBlocksAsync(false);
        File.Delete(first);

        Assert.That(await ListBrokenFilesAsync(), Is.EqualTo(new[] { "first.bin" }));

        using (var c = new Controller(Target, Options, null))
        {
            var result = await c.PurgeBrokenFilesAsync(null);
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.PurgeResults?.RemovedFileCount, Is.EqualTo(1));
        }

        // The blocks must come from the volume that is left, not from the source files
        var restore = Path.Combine(RESTOREFOLDER, "restored");
        using (var c = new Controller(Target, Options.Expand(new { restore_path = restore, restore_with_local_blocks = false }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        Assert.That(Directory.GetFiles(restore).Select(Path.GetFileName), Is.EqualTo(new[] { "both.bin" }));
        Assert.That(File.ReadAllBytes(Path.Combine(restore, "both.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "both.bin"))));

        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));

        await RecreateAndTestAsync();
    }

    /// <summary>
    /// When every block is in another volume, nothing is purged, but the database must no longer expect the volume
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task NothingIsPurgedWhenAllBlocksAreInAnotherVolumeAsync()
    {
        var (first, _) = await MakeBackupWithDuplicateBlocksAsync(true);
        File.Delete(first);

        Assert.That(await ListBrokenFilesAsync(), Is.Empty);

        using (var c = new Controller(Target, Options, null))
        {
            var result = await c.PurgeBrokenFilesAsync(null);
            TestUtils.AssertResults(result);
            Assert.That(result.PurgeResults, Is.Null);
            Assert.That(result.DeleteResults, Is.Null);
        }

        using (var c = new Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var restore = Path.Combine(RESTOREFOLDER, "restored");
        using (var c = new Controller(Target, Options.Expand(new { restore_path = restore, restore_with_local_blocks = false }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        foreach (var name in new[] { "both.bin", "first.bin" })
            Assert.That(File.ReadAllBytes(Path.Combine(restore, name)), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, name))));

        await RecreateAndTestAsync();
    }

    /// <summary>
    /// A copy does not help when it is lost too, or when its upload may not have finished
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AFileWhoseCopiesAreLostTooIsBrokenAsync([Values] bool uploading)
    {
        var (first, second) = await MakeBackupWithDuplicateBlocksAsync(false);
        File.Delete(first);
        File.Delete(second);
        if (uploading)
            Execute(@"UPDATE ""RemoteVolume"" SET ""State"" = 'Uploading' WHERE ""Name"" = @Volume0", second);

        Assert.That(await ListBrokenFilesAsync(), Does.Contain("both.bin").And.Contain("first.bin").And.Contain(FOLDER));
    }
}
