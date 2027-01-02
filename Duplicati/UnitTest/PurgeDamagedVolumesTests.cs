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
/// purge-broken-files with --purge-damaged-volumes treats a block volume that fails the size or
/// hash check as missing, so a damaged backup is fixed in one run (issue #6376)
/// </summary>
[TestFixture]
public class PurgeDamagedVolumesTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private Dictionary<string, string?> Options(bool purgeDamaged)
    {
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["dblock-size"] = "1mb",
            ["number-of-retries"] = "0",
            ["no-backend-verification"] = "true"
        };
        if (purgeDamaged)
            options["purge-damaged-volumes"] = "true";
        return options;
    }

    private string[] Remote(string type)
        => Directory.GetFiles(TARGETFOLDER, $"*.{type}.*").OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private async Task MakeBackupAsync()
    {
        var random = new Random(42);
        for (var i = 0; i < 12; i++)
        {
            var data = new byte[300_000 + i];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"file-{i}.bin"), data);
        }

        using var c = new Controller(Target, Options(false), null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(Remote("dblock"), Has.Length.GreaterThan(2));
    }

    private static void Damage(string path, string how)
    {
        var data = File.ReadAllBytes(path);
        File.WriteAllBytes(path, how switch
        {
            // Same size, so only the hash shows it
            "garbage" => Enumerable.Range(0, data.Length).Select(x => (byte)(x * 7)).ToArray(),
            "truncated" => data[..100],
            _ => throw new ArgumentException(how)
        });
    }

    private async Task<string[]> RestoreAllAsync()
    {
        if (Directory.Exists(RESTOREFOLDER))
            Directory.Delete(RESTOREFOLDER, true);
        Directory.CreateDirectory(RESTOREFOLDER);

        var options = Options(false);
        options["restore-path"] = RESTOREFOLDER;
        // Restore from the destination only, not from the source files
        options["restore-with-local-blocks"] = "false";
        using var c = new Controller(Target, options, null);
        // Which files a damaged volume holds depends on the timing of the backup, and it can be all of them
        TestUtils.AssertResults(await c.RestoreAsync(null), "NoFilesOrFoldersRestored");
        return Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories);
    }

    [TestCase("garbage")]
    [TestCase("truncated")]
    public async Task ADamagedBlockVolumeIsPurgedAndTheBackupWorksAgain(string how)
    {
        await MakeBackupAsync();
        var damaged = Remote("dblock")[1];
        Damage(damaged, how);

        // Without the option, a damaged volume is not missing, so there is nothing to purge
        using (var c = new Controller(Target, Options(false), null))
            await c.PurgeBrokenFilesAsync(null);
        Assert.That(File.Exists(damaged), Is.True);

        // A dry run reports the volume, and changes nothing
        var dryrun = Options(true);
        dryrun["dry-run"] = "true";
        using (var c = new Controller(Target, dryrun, null))
            await c.PurgeBrokenFilesAsync(null);

        using (var c = new Controller(Target, Options(true), null))
        {
            var results = await c.PurgeBrokenFilesAsync(null);
            Assert.That(results.Warnings.Count(x => x.Contains("is damaged and will be purged")), Is.EqualTo(1), string.Join("\n", results.Warnings));
            Assert.That(results.PurgeResults?.RemovedFileCount ?? 0, Is.GreaterThan(0), "The files that used the damaged volume should be purged");
        }

        // The files left restore, and none of them is damaged
        var restored = await RestoreAllAsync();
        Assert.That(restored, Has.Length.LessThan(12));
        foreach (var file in restored)
            Assert.That(File.ReadAllBytes(file), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, Path.GetFileName(file)))));

        // The next backup deletes the damaged volume and stores the purged files again
        using (var c = new Controller(Target, Options(false), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(File.Exists(damaged), Is.False, "The damaged volume should be deleted from the destination");
        Assert.That(await RestoreAllAsync(), Has.Length.EqualTo(12));
    }

    /// <summary>
    /// A volume that cannot be read for another reason is not taken as damaged: the command stops
    /// and nothing is purged
    /// </summary>
    [Test]
    [Platform("Win")]
    public async Task AVolumeThatCannotBeReadIsNotPurged()
    {
        await MakeBackupAsync();
        var locked = Remote("dblock")[1];

        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var c = new Controller(Target, Options(true), null))
            Assert.That(async () => await c.PurgeBrokenFilesAsync(null), Throws.Exception);

        Assert.That(File.Exists(locked), Is.True);
        Assert.That(await RestoreAllAsync(), Has.Length.EqualTo(12));
    }
}
