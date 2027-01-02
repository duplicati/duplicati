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
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A purge marked the filelist of a version for deletion before the new filelist was uploaded,
/// so the version was lost when the upload failed or the purge was stopped (#5995)
/// </summary>
[Category("Purge")]
public class PurgeInterruptedTests : BasicSetupHelper
{
    private static readonly string[] FirstVersion = ["keep.txt", "old.txt", "secret.txt"];
    private static readonly string[] SecondVersion = ["keep.txt", "new.txt", "secret.txt"];

    private Dictionary<string, string?> Options => TestOptions.Expand(new
    {
        no_encryption = true,
        number_of_retries = 1,
        retry_delay = "0s"
    });

    [TearDown]
    public void ResetBackend()
        => DeterministicErrorBackend.ErrorGenerator = null;

    private Controller CreateController(params (string Key, string Value)[] extra)
    {
        BackendLoader.AddBackend(new DeterministicErrorBackend());
        var options = Options;
        foreach (var (key, value) in extra)
            options[key] = value;
        return new Controller(new DeterministicErrorBackend().ProtocolKey + "://" + TARGETFOLDER, options, null);
    }

    private async Task BackupAsync(params (string Key, string Value)[] extra)
    {
        using var c = CreateController(extra);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task RepairAsync()
    {
        using var c = CreateController();
        TestUtils.AssertResults(await c.RepairAsync());
    }

    private async Task PurgeAsync()
    {
        using var c = CreateController();
        TestUtils.AssertResults(await c.PurgeFilesAsync(null, new FilterExpression("*secret.txt")));
    }

    private async Task MakeTwoVersionsAsync()
    {
        foreach (var name in FirstVersion)
            File.WriteAllText(Path.Combine(DATAFOLDER, name), name);
        await BackupAsync();

        File.Delete(Path.Combine(DATAFOLDER, "old.txt"));
        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new.txt");
        await Task.Delay(TimeSpan.FromSeconds(3));
        await BackupAsync();
    }

    /// <summary>
    /// Runs a purge where the upload of the filelists fails
    /// </summary>
    /// <param name="onUpload">Called at the first upload</param>
    /// <param name="uploadsBeforeFailure">The number of filelists that are uploaded before the first failure</param>
    private async Task PurgeWithFailingUploadAsync(Action? onUpload = null, int uploadsBeforeFailure = 0)
    {
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (action != DeterministicErrorBackend.BackendAction.PutBefore || !name.Contains("dlist") || uploadsBeforeFailure-- > 0)
                return false;
            onUpload?.Invoke();
            onUpload = null;
            return true;
        };
        using (var c = CreateController())
            Assert.That(Assert.CatchAsync<Exception>(() => c.PurgeFilesAsync(null, new FilterExpression("*secret.txt")))!.Message, Is.EqualTo("Backend error"));
        DeterministicErrorBackend.ErrorGenerator = null;
    }

    /// <summary>
    /// Gets the names of the files in each version, with the oldest version first
    /// </summary>
    private async Task<List<string[]>> VersionsAsync()
    {
        using var c = CreateController(("all-versions", "true"));
        var filesets = (await c.ListAsync()).Filesets.OrderByDescending(x => x.Version).ToList();
        var versions = new List<string[]>();
        foreach (var fileset in filesets)
        {
            using var l = CreateController(("version", fileset.Version.ToString()));
            versions.Add([.. (await l.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)).Where(x => x.Length > 0).Order()]);
        }
        return versions;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AFailedPurgeKeepsTheVersionsAsync(bool recreate)
    {
        await MakeTwoVersionsAsync();
        await PurgeWithFailingUploadAsync();

        await RepairAsync();
        if (recreate)
        {
            File.Delete(DBFILE);
            await RepairAsync();
        }

        Assert.That(await VersionsAsync(), Is.EqualTo(new[] { FirstVersion, SecondVersion }));
    }

    [Test]
    public async Task APurgeThatFailsAtTheSecondVersionKeepsBothVersionsAsync()
    {
        await MakeTwoVersionsAsync();
        await PurgeWithFailingUploadAsync(uploadsBeforeFailure: 1);

        await RepairAsync();

        Assert.That(await VersionsAsync(), Is.EqualTo(new[] { ["keep.txt", "old.txt"], SecondVersion }));
    }

    [TestCase("false")]
    [TestCase("true")]
    public async Task ABackupAfterAFailedPurgeKeepsTheVersionsAsync(string disableSyntheticFilelist)
    {
        await MakeTwoVersionsAsync();
        await PurgeWithFailingUploadAsync();
        File.WriteAllText(Path.Combine(DATAFOLDER, "third.txt"), "third.txt");

        await BackupAsync(("disable-synthetic-filelist", disableSyntheticFilelist));

        Assert.That(await VersionsAsync(), Is.EqualTo(new[] { FirstVersion, SecondVersion, [.. SecondVersion, "third.txt"] }));
    }

    [Test]
    public async Task APurgeCanBeRunAgainAfterItFailedAsync()
    {
        await MakeTwoVersionsAsync();
        await PurgeWithFailingUploadAsync();

        await PurgeAsync();

        Assert.That(await VersionsAsync(), Is.EqualTo(new[] { new[] { "keep.txt", "old.txt" }, ["keep.txt", "new.txt"] }));
    }

    /// <summary>
    /// Runs a purge and leaves the database as it is when the process is killed during the upload
    /// </summary>
    private async Task PurgeAndKillAsync()
    {
        // The database as it is on disk during the upload is what is left when the process is killed.
        // The last changes are in the write-ahead log.
        string[] suffixes = ["", "-wal"];
        var copy = Path.Combine(BASEFOLDER, "killed.sqlite");
        await PurgeWithFailingUploadAsync(() =>
        {
            foreach (var suffix in suffixes)
            {
                using var source = new FileStream(DBFILE + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var target = File.Create(copy + suffix);
                source.CopyTo(target);
            }
        });
        File.Delete(DBFILE + "-shm");
        foreach (var suffix in suffixes)
            File.Move(copy + suffix, DBFILE + suffix, true);
    }

    [TestCase("false")]
    [TestCase("true")]
    public async Task ABackupAfterAKilledPurgeKeepsTheVersionsAsync(string disableSyntheticFilelist)
    {
        await MakeTwoVersionsAsync();
        await PurgeAndKillAsync();
        File.WriteAllText(Path.Combine(DATAFOLDER, "third.txt"), "third.txt");

        await BackupAsync(("disable-synthetic-filelist", disableSyntheticFilelist));

        // The synthetic filelist completes the replacement as a version of its own. It must not get
        // files that are only in the later version.
        string[][] extra = disableSyntheticFilelist == "true" ? [] : [FirstVersion];
        Assert.That(await VersionsAsync(), Is.EqualTo((string[][])[FirstVersion, .. extra, SecondVersion, [.. SecondVersion, "third.txt"]]));
    }

    /// <summary>
    /// The synthetic filelist completes the replacement as a version next to the one it was made
    /// from, which still has the name
    /// </summary>
    [Test]
    public async Task ABackupAfterAKilledPurgeDoesNotRepeatTheVersionNameAsync()
    {
        foreach (var name in FirstVersion)
            File.WriteAllText(Path.Combine(DATAFOLDER, name), name);
        await BackupAsync(("version-name", "before the upgrade"));
        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new.txt");
        await Task.Delay(TimeSpan.FromSeconds(3));
        await BackupAsync();

        await PurgeAndKillAsync();
        File.WriteAllText(Path.Combine(DATAFOLDER, "third.txt"), "third.txt");
        await BackupAsync();

        using var c = CreateController(("all-versions", "true"));
        var labels = (await c.ListAsync()).Filesets.OrderByDescending(x => x.Version).Select(x => x.Label).ToArray();
        Assert.That(labels, Is.EqualTo(new[] { "before the upgrade", null, null, null }));
    }
}
