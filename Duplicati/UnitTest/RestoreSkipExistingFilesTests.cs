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
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A restore that leaves the files already in the target as they are, and restores only the
/// missing ones (#1966)
/// </summary>
public class RestoreSkipExistingFilesTests : BasicSetupHelper
{
    private string KeptFile => Path.Combine(DATAFOLDER, "kept.txt");
    private string MissingFile => Path.Combine(DATAFOLDER, "sub", "missing.txt");

    [SetUp]
    public void WriteFiles()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MissingFile)!);
        File.WriteAllText(KeptFile, "as backed up");
        File.WriteAllText(MissingFile, "to be restored");
    }

    private async Task BackUpAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task RestoreAsync(Dictionary<string, string?> extraOptions)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var option in extraOptions)
            options[option.Key] = option.Value;

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        TestUtils.AssertResults(await c.RestoreAsync(["*"]));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheExistingFileIsKeptAndTheMissingOneRestoredAsync(
        [Values("true", "false")] string restoreLegacy,
        [Values("true", "false")] string overwrite)
    {
        await BackUpAsync();

        // The original location: one file was changed since, the other was deleted
        File.WriteAllText(KeptFile, "changed since");
        File.Delete(MissingFile);

        await RestoreAsync(new()
        {
            ["skip-existing-files"] = "true",
            ["restore-legacy"] = restoreLegacy,
            ["overwrite"] = overwrite,
        });

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(KeptFile), Is.EqualTo("changed since"), "the existing file is left as it is");
            Assert.That(File.ReadAllText(MissingFile), Is.EqualTo("to be restored"), "the missing file is restored");
            Assert.That(Directory.GetFiles(DATAFOLDER).Select(Path.GetFileName), Is.EquivalentTo(new[] { "kept.txt" }),
                "no copy of the existing file is made beside it");
        });
    }

    [Test]
    [Category("Targeted")]
    public async Task WithoutTheOptionTheChangedFileIsRestoredAsync()
    {
        await BackUpAsync();
        File.WriteAllText(KeptFile, "changed since");

        await RestoreAsync(new() { ["overwrite"] = "true" });

        Assert.That(File.ReadAllText(KeptFile), Is.EqualTo("as backed up"));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheVolumesOfTheExistingFilesAreNotDownloadedAsync([Values("true", "false")] string restoreLegacy)
    {
        await BackUpAsync();

        // Every file is still there, one of them changed, so restoring it would read its data.
        // Kept as it is, no data is read, and the restore works without the volumes that hold
        // it. The folders are restored with their metadata, which is in the same volumes, so
        // the metadata is left out here.
        File.WriteAllText(KeptFile, "changed since");
        foreach (var dblock in Directory.GetFiles(TARGETFOLDER, "*.dblock.*"))
            File.Delete(dblock);

        await RestoreAsync(new()
        {
            ["skip-existing-files"] = "true",
            ["restore-legacy"] = restoreLegacy,
            ["no-backend-verification"] = "true",
            ["restore-with-local-blocks"] = "false",
            ["skip-metadata"] = "true",
        });

        Assert.That(File.ReadAllText(KeptFile), Is.EqualTo("changed since"));
        Assert.That(File.ReadAllText(MissingFile), Is.EqualTo("to be restored"));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheKeptFilesAreCountedAsUnmodifiedAsync()
    {
        await BackUpAsync();
        File.WriteAllText(KeptFile, "changed since");
        File.Delete(MissingFile);

        var options = new Dictionary<string, string?>(TestOptions) { ["skip-existing-files"] = "true" };
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.RestoreAsync(["*"]);
        TestUtils.AssertResults(result);

        Assert.That(result.RestoredFiles, Is.EqualTo(1));
        Assert.That(result.UnmodifiedFiles, Is.EqualTo(1));
        Assert.That(result.SizeOfUnmodifiedFiles, Is.EqualTo("as backed up".Length), "the size is the one in the backup");
    }

    [Test]
    [Category("Targeted")]
    public async Task ManyExistingFilesAreKeptAsync()
    {
        // More than one chunk of IDs, so the existing files are removed from the list through a temporary table
        var folder = Path.Combine(DATAFOLDER, "many");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < LocalDatabase.CHUNK_SIZE + 72; i++)
            File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), "as backed up " + i);
        await BackUpAsync();

        for (var i = 0; i < LocalDatabase.CHUNK_SIZE + 72; i++)
            File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), "changed since " + i);
        File.Delete(MissingFile);

        var options = new Dictionary<string, string?>(TestOptions) { ["skip-existing-files"] = "true" };
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.RestoreAsync(["*"]);
        TestUtils.AssertResults(result);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(MissingFile), Is.EqualTo("to be restored"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "f0.txt")), Is.EqualTo("changed since 0"));
            Assert.That(File.ReadAllText(Path.Combine(folder, $"f{LocalDatabase.CHUNK_SIZE + 71}.txt")), Is.EqualTo("changed since " + (LocalDatabase.CHUNK_SIZE + 71)));
            // The kept file in the folder above, and the many files
            Assert.That(result.UnmodifiedFiles, Is.EqualTo(LocalDatabase.CHUNK_SIZE + 72 + 1));
            Assert.That(result.RestoredFiles, Is.EqualTo(1));
        });
    }
}
