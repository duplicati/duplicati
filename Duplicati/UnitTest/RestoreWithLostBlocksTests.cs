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
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A database that was recreated while a volume was missing lists files whose data it does not
/// have. A restore must report such a file, and neither write it without its data nor
/// touch a file that is in its place (issue #8772).
/// </summary>
[TestFixture]
[Category("Targeted")]
public class RestoreWithLostBlocksTests : BasicSetupHelper
{
    /// <summary>
    /// Backs up a small file, then a larger one, and recreates the database after volumes of the second backup are lost
    /// </summary>
    /// <param name="allBlocks">Whether all data of the larger file is lost, or only a part of it</param>
    /// <returns>The options to restore with, and the contents of the larger file</returns>
    private async Task<(Dictionary<string, string> Options, byte[] Lost)> BackupAndLoseDataAsync(bool allBlocks)
    {
        var options = new Dictionary<string, string>(TestOptions) { ["no-encryption"] = "true", ["dblock-size"] = "1mb", ["blocksize"] = "100kb" };

        File.WriteAllBytes(Path.Combine(DATAFOLDER, "kept"), new byte[50000]);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        var first = Directory.GetFiles(TARGETFOLDER).ToHashSet();

        var lost = new byte[3000000];
        new Random(42).NextBytes(lost);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "lost"), lost);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The volumes of the second backup hold only the larger file. The largest is full of its data,
        // where a small one could hold nothing that the restore needs.
        var volumes = Directory.GetFiles(TARGETFOLDER, "*.dblock.zip").Where(x => !first.Contains(x)).OrderByDescending(x => new FileInfo(x).Length).ToArray();
        Assert.That(volumes, Has.Length.GreaterThan(2));
        foreach (var volume in allBlocks ? volumes : volumes.Take(1))
            File.Delete(volume);

        File.Delete(DBFILE);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            Assert.That(async () => await c.RepairAsync(), Throws.Exception, "The recreate reports the missing data");
        Assert.That(File.Exists(DBFILE), Is.True, "The recreated database is kept");

        return (options, lost);
    }

    [Test]
    public async Task AFileWithLostDataIsReportedAndNotWritten([Values] bool allBlocks)
    {
        var (options, _) = await BackupAndLoseDataAsync(allBlocks);
        options["restore-path"] = RESTOREFOLDER;

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.RestoreAsync(["*"], null);

        Assert.That(result.Errors, Is.Not.Empty, "The file that was not restored is reported");
        Assert.That(File.Exists(Path.Combine(RESTOREFOLDER, "lost")), Is.False, "A file without its data is not written");
        Assert.That(new FileInfo(Path.Combine(RESTOREFOLDER, "kept")).Length, Is.EqualTo(50000), "The other file is restored");
    }

    [Test]
    public async Task AFileInPlaceOfOneWithLostDataIsLeftAlone([Values] bool allBlocks, [Values] bool overwrite)
    {
        var (options, lost) = await BackupAndLoseDataAsync(allBlocks);
        options["overwrite"] = overwrite.ToString();

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.RestoreAsync(["*"], null);

        Assert.That(File.ReadAllBytes(Path.Combine(DATAFOLDER, "lost")), Is.EqualTo(lost), "The file on disk still has its contents");
        Assert.That(result.Errors, Is.Not.Empty, "The file that could not be restored is reported");
    }
}
