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
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// An empty file has no blocks, so the legacy restore handles it apart from the other files. The options
/// that protect the files that are there apply to it as well.
/// </summary>
public class LegacyRestoreEmptyFileTests : BasicSetupHelper
{
    private string TargetFile => Path.Combine(DATAFOLDER, "file.txt");

    [TearDown]
    public void ClearReadOnly()
    {
        if (File.Exists(TargetFile))
            File.SetAttributes(TargetFile, FileAttributes.Normal);
    }

    /// <summary>
    /// Backs up an empty file, with a timestamp in 2020
    /// </summary>
    private async Task BackupEmptyFileAsync(FileAttributes attributes)
    {
        File.WriteAllBytes(TargetFile, []);
        File.SetLastWriteTimeUtc(TargetFile, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        File.SetAttributes(TargetFile, attributes);
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task RestoreAsync(object options)
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions.Expand(options), null);
        TestUtils.AssertResults(await c.RestoreAsync(null));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task WithoutOverwriteTheFileIsRestoredBesideTheOneThatIsThereAsync()
    {
        await BackupEmptyFileAsync(FileAttributes.Normal);
        File.WriteAllText(TargetFile, "written after the backup");
        var changed = File.GetLastWriteTimeUtc(TargetFile);

        // The second restore finds the file that the first one made
        for (var i = 0; i < 2; i++)
        {
            await RestoreAsync(new { restore_legacy = true, overwrite = false });

            Assert.That(File.ReadAllText(TargetFile), Is.EqualTo("written after the backup"));
            Assert.That(File.GetLastWriteTimeUtc(TargetFile), Is.EqualTo(changed));
            var beside = Directory.GetFiles(DATAFOLDER).Single(x => x != TargetFile);
            Assert.That(new FileInfo(beside).Length, Is.Zero);
            Assert.That(File.GetLastWriteTimeUtc(beside).Year, Is.EqualTo(2020));
        }
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ADryRunChangesNothingAsync([Values] bool exists)
    {
        await BackupEmptyFileAsync(FileAttributes.Normal);
        File.Delete(TargetFile);
        if (exists)
            File.WriteAllText(TargetFile, "written after the backup");

        await RestoreAsync(new { restore_legacy = true, overwrite = true, dry_run = true });

        Assert.That(File.Exists(TargetFile), Is.EqualTo(exists));
        if (exists)
            Assert.That(File.ReadAllText(TargetFile), Is.EqualTo("written after the backup"));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task AReadOnlyFileIsRestoredWithOverwriteAsync()
    {
        await BackupEmptyFileAsync(FileAttributes.ReadOnly);
        File.SetAttributes(TargetFile, FileAttributes.Normal);
        File.WriteAllText(TargetFile, "written after the backup");
        File.SetAttributes(TargetFile, FileAttributes.ReadOnly);

        await RestoreAsync(new { restore_legacy = true, overwrite = true });

        Assert.That(new FileInfo(TargetFile).Length, Is.Zero);
        Assert.That(File.GetAttributes(TargetFile).HasFlag(FileAttributes.ReadOnly), Is.True);
    }
}
