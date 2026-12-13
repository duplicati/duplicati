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
using Duplicati.Library.Main.Operation;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the warning about many changed files (--changed-files-warning-threshold)
/// </summary>
public class ChangedFilesWarningTests : BasicSetupHelper
{
    private const int FileCount = 200;
    private const string WarningId = "ManyFilesChanged";

    private string FilePath(int i) => Path.Combine(DATAFOLDER, $"file{i}.txt");

    private void CreateFiles()
    {
        for (var i = 0; i < FileCount; i++)
            File.WriteAllText(FilePath(i), $"content {i}");
        // Folders are not counted as files
        for (var i = 0; i < 100; i++)
            Directory.CreateDirectory(Path.Combine(DATAFOLDER, $"folder{i}"));
    }

    private Dictionary<string, string?> GetOptions(string? threshold)
    {
        var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true", ["keep-missing-sources"] = "true" };
        if (threshold != null)
            options["changed-files-warning-threshold"] = threshold;
        return options;
    }

    private async Task<string[]> BackupAsync(string? threshold, params string[] sources)
    {
        // Two versions cannot have the same time
        await Task.Delay(TimeSpan.FromSeconds(1.1)).ConfigureAwait(false);
        using var c = new Controller("file://" + TARGETFOLDER, GetOptions(threshold), null);
        var result = await c.BackupAsync(sources.Length == 0 ? [DATAFOLDER] : sources).ConfigureAwait(false);
        Assert.AreEqual(0, result.Errors.Count(), string.Join("\n", result.Errors));
        return result.Warnings.ToArray();
    }

    private static void AssertWarned(string[] warnings, string expected)
    {
        Assert.AreEqual(1, warnings.Length, string.Join("\n", warnings));
        Assert.IsTrue(warnings[0].Contains(WarningId), warnings[0]);
        Assert.IsTrue(warnings[0].Contains(expected), warnings[0]);
    }

    [Test]
    [Category("Backup")]
    public async Task ChangedDeletedAndRenamedFilesAreCountedAsync()
    {
        CreateFiles();
        Assert.IsEmpty(await BackupAsync("30"), "The first version has nothing to compare with");

        // 25 changed, 20 deleted and 20 renamed of 200
        for (var i = 0; i < 25; i++)
            File.WriteAllText(FilePath(i), $"encrypted {i}");
        for (var i = 25; i < 45; i++)
            File.Delete(FilePath(i));
        for (var i = 45; i < 65; i++)
            File.Move(FilePath(i), FilePath(i) + ".locked");

        AssertWarned(await BackupAsync("30"), "Of the 200 files in the previous complete version, 25 have new content and 40 are gone");
        Assert.IsEmpty(await BackupAsync("30"), "Nothing has changed since the last version");
    }

#if DEBUG
    [Test]
    [Category("Backup")]
    public async Task ChangesInAStoppedBackupAreCountedByTheNextOneAsync()
    {
        CreateFiles();
        Assert.IsEmpty(await BackupAsync("30"));

        for (var i = 0; i < FileCount; i++)
            File.WriteAllText(FilePath(i), $"encrypted {i}");

        await Task.Delay(TimeSpan.FromSeconds(1.1)).ConfigureAwait(false);
        using (var c = new Controller("file://" + TARGETFOLDER, GetOptions("30"), null))
        {
            var files = 0;
            c.OnOperationStarted = r =>
                ((ITaskControlProvider)r).TaskControl.TestMethodCallback = path =>
                {
                    if (path.EndsWith(".txt") && ++files == 160)
                        c.StopAsync().GetAwaiter().GetResult();
                };
            var stopped = await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false);
            Assert.IsTrue(stopped.PartialBackup, "The backup was not stopped");
            Assert.Greater(stopped.ModifiedFiles, 100, "The stopped backup must have most of the changes");
            Assert.IsFalse(stopped.Warnings.Any(x => x.Contains(WarningId)), string.Join("\n", stopped.Warnings));
        }

        AssertWarned(await BackupAsync("30"), "Of the 200 files in the previous complete version, 200 have new content and 0 are gone");
        Assert.IsEmpty(await BackupAsync("30"), "Nothing has changed since the last complete version");
    }
#endif

    [Test]
    [Category("Backup")]
    public async Task NoWarningUnlessAskedForAsync([Values(null, "0", "40")] string? threshold)
    {
        CreateFiles();
        Assert.IsEmpty(await BackupAsync(threshold));

        for (var i = 0; i < 80; i++)
            File.WriteAllText(FilePath(i), $"encrypted {i}");

        // 80 of 200 is 40%, which is not more than the threshold
        Assert.IsEmpty(await BackupAsync(threshold));
    }

    [Test]
    [Category("Backup")]
    public async Task NewFilesAndMetadataAreNotCountedAsync()
    {
        CreateFiles();
        Assert.IsEmpty(await BackupAsync("10"));

        for (var i = 0; i < FileCount; i++)
        {
            File.SetLastWriteTimeUtc(FilePath(i), DateTime.UtcNow.AddDays(-i - 1));
            File.WriteAllText(FilePath(i + FileCount), $"new {i}");
        }
        for (var i = 0; i < 100; i++)
            Directory.Delete(Path.Combine(DATAFOLDER, $"folder{i}"));

        Assert.IsEmpty(await BackupAsync("10"));
    }

    [Test]
    [Category("Backup")]
    public async Task FilesOfAMissingSourceAreNotCountedAsync()
    {
        var kept = Path.Combine(DATAFOLDER, "kept");
        var missing = Path.Combine(DATAFOLDER, "missing");
        foreach (var folder in new[] { kept, missing })
        {
            Directory.CreateDirectory(folder);
            for (var i = 0; i < 100; i++)
                File.WriteAllText(Path.Combine(folder, $"{i}.txt"), folder + i);
        }
        Assert.IsEmpty(await BackupAsync("10", kept, missing));

        // Its files are copied from the previous version
        Directory.Delete(missing, true);
        File.WriteAllText(Path.Combine(kept, "0.txt"), "changed");
        var warnings = await BackupAsync("10", kept, missing);
        Assert.IsFalse(warnings.Any(x => x.Contains(WarningId)), string.Join("\n", warnings));
    }

    [Test]
    [Category("Backup")]
    public void ValuesThatAreNotAPercentageAreRefused([Values("-1", "101")] string threshold)
    {
        File.WriteAllText(FilePath(0), "content");
        var ex = Assert.ThrowsAsync<UserInformationException>(async () =>
        {
            using var c = new Controller("file://" + TARGETFOLDER, GetOptions(threshold), null);
            await c.BackupAsync([DATAFOLDER]);
        });
        Assert.AreEqual("InvalidChangedFilesWarningThreshold", ex!.HelpID);
    }

    [Test]
    [TestCase(1000, 50, 5, ExpectedResult = false)]
    [TestCase(1000, 51, 5, ExpectedResult = true)]
    [TestCase(60, 49, 5, ExpectedResult = false)]
    [TestCase(60, 50, 5, ExpectedResult = true)]
    [TestCase(100, 100, 100, ExpectedResult = false)]
    [TestCase(0, 0, 5, ExpectedResult = false)]
    public bool TheWarningNeedsEnoughFiles(long previous, long changed, int threshold)
        => BackupHandler.IsUnusualChange(previous, changed, threshold);
}
