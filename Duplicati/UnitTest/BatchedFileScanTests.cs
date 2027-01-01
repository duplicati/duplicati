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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup passes the files it finds on a number at a time, looks the files of a folder up in
/// the previous backup with one query, and adds the unmodified files to the new backup together.
/// The folders here have more files than are passed on at a time, and few enough to be looked
/// up one by one.
/// </summary>
public class BatchedFileScanTests : BasicSetupHelper
{
    /// <summary>
    /// More files than are passed on together, and not a multiple of that number
    /// </summary>
    private const int MANY_FILES = 300;

    /// <summary>
    /// Fewer files than it takes for a folder to be looked up with one query
    /// </summary>
    private const int FEW_FILES = 5;

    private async Task<IBackupResults> BackupAsync(Dictionary<string, string?> options)
    {
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.BackupAsync([DATAFOLDER]);
        Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
        Assert.That(results.Warnings, Is.Empty, string.Join("\n", results.Warnings));
        return results;
    }

    private async Task AssertRestoreMatchesSourceAsync(Dictionary<string, string?> options)
    {
        if (Directory.Exists(RESTOREFOLDER))
            Directory.Delete(RESTOREFOLDER, true);

        using var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(options) { ["restore-path"] = RESTOREFOLDER }, null);
        var results = await c.RestoreAsync(null);
        Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
        Assert.That(results.Warnings, Is.Empty, string.Join("\n", results.Warnings));

        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, false, "Restore");
    }

    private static string FileName(string folder, int index)
        => Path.Combine(folder, $"file-{index:000}.txt");

    private (string Many, string Few) WriteSource()
    {
        var many = Path.Combine(DATAFOLDER, "many");
        var few = Path.Combine(DATAFOLDER, "few");
        Directory.CreateDirectory(many);
        Directory.CreateDirectory(few);

        File.WriteAllText(Path.Combine(DATAFOLDER, "root.txt"), "root");
        for (var i = 0; i < MANY_FILES; i++)
            File.WriteAllText(FileName(many, i), $"many {i}");
        for (var i = 0; i < FEW_FILES; i++)
            File.WriteAllText(FileName(few, i), $"few {i}");

        return (many, few);
    }

    private static void Change(string path)
    {
        File.WriteAllText(path, File.ReadAllText(path) + ", changed");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
    }

    [Test]
    [Category("Border")]
    public async Task UnchangedFilesAreAllKeptAsync()
    {
        WriteSource();
        var options = TestOptions.Expand(new { no_encryption = true });
        var total = MANY_FILES + FEW_FILES + 1;

        var first = await BackupAsync(options);
        Assert.That(first.AddedFiles, Is.EqualTo(total));
        Assert.That(first.ExaminedFiles, Is.EqualTo(total));

        var second = await BackupAsync(options);
        Assert.That(second.ExaminedFiles, Is.EqualTo(total));
        Assert.That(second.SizeOfExaminedFiles, Is.EqualTo(first.SizeOfExaminedFiles));
        Assert.That(second.OpenedFiles, Is.EqualTo(0));
        Assert.That(second.AddedFiles, Is.EqualTo(0));
        Assert.That(second.ModifiedFiles, Is.EqualTo(0));
        Assert.That(second.DeletedFiles, Is.EqualTo(0));

        // The files of the second backup are the ones that were added without being read
        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new");
        var third = await BackupAsync(options);
        Assert.That(third.AddedFiles, Is.EqualTo(1));
        Assert.That(third.DeletedFiles, Is.EqualTo(0));

        await AssertRestoreMatchesSourceAsync(options);
    }

    [Test]
    [Category("Border")]
    public async Task ChangesAmongUnchangedFilesAreStoredAsync()
    {
        var (many, few) = WriteSource();
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);

        // One file among the first files of the folder, which are looked up one by one,
        // and files further in, also in a later group of files
        Change(FileName(many, 2));
        Change(FileName(many, 150));
        Change(FileName(many, MANY_FILES - 1));
        Change(FileName(few, 3));
        File.Delete(FileName(many, 200));
        File.Delete(FileName(few, 0));
        File.WriteAllText(Path.Combine(many, "added.txt"), "added");
        File.WriteAllText(Path.Combine(few, "added.txt"), "added");

        var results = await BackupAsync(options);
        Assert.That(results.ModifiedFiles, Is.EqualTo(4));
        Assert.That(results.AddedFiles, Is.EqualTo(2));
        Assert.That(results.DeletedFiles, Is.EqualTo(2));
        Assert.That(results.OpenedFiles, Is.EqualTo(6));
        Assert.That(results.ExaminedFiles, Is.EqualTo(MANY_FILES + FEW_FILES + 1));

        await AssertRestoreMatchesSourceAsync(options);

        // Nothing is seen as changed by the next backup
        var next = await BackupAsync(options);
        Assert.That(next.OpenedFiles, Is.EqualTo(0));
        Assert.That(next.DeletedFiles, Is.EqualTo(0));
    }

    /// <summary>
    /// A file that was a folder in the previous backup, in a folder that is looked up with one query
    /// </summary>
    [Test]
    [Category("Border")]
    public async Task FileThatReplacesAFolderIsStoredAsync()
    {
        var (many, _) = WriteSource();
        var replaced = Path.Combine(many, "replaced");
        Directory.CreateDirectory(replaced);
        File.WriteAllText(Path.Combine(replaced, "inner.txt"), "inner");
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);

        Directory.Delete(replaced, true);
        File.WriteAllText(replaced, "now a file");

        var results = await BackupAsync(options);
        Assert.That(results.AddedFiles, Is.EqualTo(1));
        Assert.That(results.OpenedFiles, Is.EqualTo(1));

        await AssertRestoreMatchesSourceAsync(options);
    }

    /// <summary>
    /// With only the time of the files checked, the files are looked up one by one
    /// </summary>
    [Test]
    [Category("Border")]
    public async Task ChangesAreStoredWhenOnlyTheFileTimeIsCheckedAsync()
    {
        var (many, _) = WriteSource();
        var options = TestOptions.Expand(new { no_encryption = true, check_filetime_only = true });

        await BackupAsync(options);
        Change(FileName(many, 150));

        var results = await BackupAsync(options);
        Assert.That(results.ModifiedFiles, Is.EqualTo(1));
        Assert.That(results.OpenedFiles, Is.EqualTo(1));
        Assert.That(results.ExaminedFiles, Is.EqualTo(MANY_FILES + FEW_FILES + 1));

        await AssertRestoreMatchesSourceAsync(options);
    }
}
