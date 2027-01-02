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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The unfreeze command asks the destination to bring back the volumes a restore reads, when they
/// are in archive storage (#6228).
/// </summary>
[NonParallelizable]
public class UnfreezeTests : BasicSetupHelper
{
    /// <summary>
    /// A local folder that pretends some of its files are in archive storage
    /// </summary>
    public sealed class ArchiveFolderBackend : Library.Backend.File, IArchiveRestoreEnabledBackend, IBackend, IStreamingBackend
    {
        public static readonly ConcurrentDictionary<string, ArchiveRestoreState> States = new();
        public static readonly ConcurrentQueue<string> Requests = new();
        /// <summary>
        /// How many times a volume that is being brought back is checked before it is back; -1 for never
        /// </summary>
        public static int ChecksBeforeAvailable = -1;
        /// <summary>
        /// Called before the state of a volume is read
        /// </summary>
        public static Action<string>? BeforeStateCheck;
        private static readonly ConcurrentDictionary<string, int> Checks = new();

        public static void Reset()
        {
            States.Clear();
            Requests.Clear();
            Checks.Clear();
            ChecksBeforeAvailable = -1;
            BeforeStateCheck = null;
        }

        public ArchiveFolderBackend()
        {
        }

        public ArchiveFolderBackend(string url, Dictionary<string, string?> options)
            : base("file://" + url.Substring(url.IndexOf("://", StringComparison.Ordinal) + 3), options)
        {
        }

        public override string ProtocolKey => "archivefolder";

        public Task<ArchiveRestoreState> GetArchiveRestoreStateAsync(string remotename, CancellationToken cancellationToken)
        {
            BeforeStateCheck?.Invoke(remotename);
            var state = States.GetValueOrDefault(remotename, ArchiveRestoreState.Available);
            if (state == ArchiveRestoreState.RestoreInProgress && ChecksBeforeAvailable >= 0
                && Checks.AddOrUpdate(remotename, 1, (_, n) => n + 1) > ChecksBeforeAvailable)
            {
                States[remotename] = state = ArchiveRestoreState.Available;
            }
            return Task.FromResult(state);
        }

        // A file in archive storage cannot be read, as with S3 Glacier
        private static void ThrowIfArchived(string remotename)
        {
            if (States.GetValueOrDefault(remotename, ArchiveRestoreState.Available) != ArchiveRestoreState.Available)
                throw new InvalidOperationException($"{remotename} is in archive storage and cannot be read");
        }

        public new Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            ThrowIfArchived(remotename);
            return base.GetAsync(remotename, stream, cancelToken);
        }

        public new Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            ThrowIfArchived(remotename);
            return base.GetAsync(remotename, filename, cancelToken);
        }

        public Task RequestArchiveRestoreAsync(string remotename, CancellationToken cancellationToken)
        {
            Requests.Enqueue(remotename);
            States[remotename] = ArchiveRestoreState.RestoreInProgress;
            return Task.CompletedTask;
        }
    }

    private Dictionary<string, string?> Options => new(TestOptions)
    {
        ["no-encryption"] = "true",
        ["dblock-size"] = "100kb",
        ["blocksize"] = "10kb",
    };

    private string ArchiveTarget => "archivefolder://" + TARGETFOLDER;

    private string FirstFolder => Path.Combine(DATAFOLDER, "first") + Path.DirectorySeparatorChar + "*";

    [SetUp]
    public void RegisterBackend()
    {
        Library.DynamicLoader.BackendLoader.AddBackend(new ArchiveFolderBackend());
        ArchiveFolderBackend.Reset();
    }

    private void CreateSourceData(string folder, int seed)
    {
        var random = new Random(seed);
        Directory.CreateDirectory(Path.Combine(DATAFOLDER, folder));
        for (var i = 0; i < 3; i++)
        {
            var data = new byte[200 * 1024];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, folder, $"file{i}.bin"), data);
        }
    }

    /// <summary>
    /// Two backups, so the second folder is only in the volumes of the second one
    /// </summary>
    private async Task<List<string>> BackupAndArchiveEverythingAsync()
    {
        CreateSourceData("first", 1);
        using (var c = new Controller("file://" + TARGETFOLDER, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        CreateSourceData("second", 2);
        using (var c = new Controller("file://" + TARGETFOLDER, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // A lifecycle rule has moved every file to archive storage
        foreach (var name in Directory.EnumerateFiles(TARGETFOLDER).Select(x => Path.GetFileName(x)!))
            ArchiveFolderBackend.States[name] = ArchiveRestoreState.Archived;

        using var list = new Controller("file://" + TARGETFOLDER, Options, null);
        return (await list.ListRestoreVolumesAsync([FirstFolder])).Volumes.Select(x => x.Name).ToList();
    }

    [Test]
    [Category("Targeted")]
    public async Task OnlyTheVolumesTheRestoreReadsAreAskedForAsync()
    {
        var needed = await BackupAndArchiveEverythingAsync();
        Assert.That(needed, Is.Not.Empty);
        Assert.That(needed.Count, Is.LessThan(Directory.EnumerateFiles(TARGETFOLDER, "*.dblock.*").Count()), "The first folder should not need every volume");

        using (var c = new Controller(ArchiveTarget, Options, null))
        {
            var res = await c.UnfreezeAsync([FirstFolder]);
            Assert.That(ArchiveFolderBackend.Requests, Is.EquivalentTo(needed), "Exactly the volumes the restore reads are asked for");
            Assert.That(res.Volumes.Select(x => x.Name), Is.EquivalentTo(needed));
            Assert.That(res.Volumes.All(x => x.Requested && x.State == ArchiveRestoreState.RestoreInProgress), Is.True);
            Assert.That(res.Warnings.Any(x => x.Contains("VolumesNotAvailable")), Is.True, "The volumes cannot be read yet, which is a warning");
        }

        // Asking again while the volumes are brought back makes no new requests
        using (var c = new Controller(ArchiveTarget, Options, null))
        {
            var res = await c.UnfreezeAsync([FirstFolder]);
            Assert.That(ArchiveFolderBackend.Requests.Count, Is.EqualTo(needed.Count));
            Assert.That(res.Volumes.All(x => !x.Requested && x.State == ArchiveRestoreState.RestoreInProgress), Is.True);
        }

        // Once they are back, the restore can run
        foreach (var name in needed)
            ArchiveFolderBackend.States[name] = ArchiveRestoreState.Available;
        using (var c = new Controller(ArchiveTarget, Options, null))
        {
            var res = await c.UnfreezeAsync([FirstFolder]);
            Assert.That(res.Volumes.All(x => x.State == ArchiveRestoreState.Available), Is.True);
            Assert.That(res.Warnings, Is.Empty);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ADryRunAsksForNothingAsync()
    {
        var needed = await BackupAndArchiveEverythingAsync();

        using var c = new Controller(ArchiveTarget, new Dictionary<string, string?>(Options) { ["dry-run"] = "true" }, null);
        var res = await c.UnfreezeAsync([FirstFolder]);
        Assert.That(ArchiveFolderBackend.Requests, Is.Empty);
        Assert.That(res.Volumes.Select(x => x.Name), Is.EquivalentTo(needed));
        Assert.That(res.Volumes.All(x => !x.Requested && x.State == ArchiveRestoreState.Archived), Is.True);
    }

    /// <summary>
    /// With remote-filename-suffix the backend is wrapped, and the volumes are asked for under their names on the remote
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AVolumeIsAskedForWithTheRemoteFilenameSuffixAsync()
    {
        const string suffix = ".bin";
        var options = new Dictionary<string, string?>(Options) { ["remote-filename-suffix"] = suffix };
        CreateSourceData("first", 1);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        foreach (var name in Directory.EnumerateFiles(TARGETFOLDER).Select(x => Path.GetFileName(x)!))
        {
            Assert.That(name, Does.EndWith(suffix));
            ArchiveFolderBackend.States[name] = ArchiveRestoreState.Archived;
        }

        using var archive = new Controller(ArchiveTarget, options, null);
        var res = await archive.UnfreezeAsync([FirstFolder]);
        Assert.That(res.Volumes, Is.Not.Empty);
        Assert.That(ArchiveFolderBackend.Requests, Is.EquivalentTo(res.Volumes.Select(x => x.Name + suffix)));
        Assert.That(res.Volumes.All(x => x.Requested && x.State == ArchiveRestoreState.RestoreInProgress), Is.True);
    }

    [Test]
    [Category("Targeted")]
    public async Task ADestinationWithoutArchiveStorageIsReportedAsync()
    {
        await BackupAndArchiveEverythingAsync();

        using var c = new Controller("file://" + TARGETFOLDER, Options, null);
        var ex = Assert.ThrowsAsync<UserInformationException>(() => c.UnfreezeAsync([FirstFolder]));
        Assert.That(ex!.HelpID, Is.EqualTo("ArchiveRestoreNotSupported"));
    }

    private Dictionary<string, string?> RestoreOptions(bool unfreeze) => new(Options)
    {
        ["restore-path"] = RESTOREFOLDER,
        ["unfreeze"] = unfreeze ? "true" : "false",
        ["unfreeze-check-interval"] = "1s",
    };

    private void AssertFirstFolderRestored()
    {
        foreach (var source in Directory.EnumerateFiles(Path.Combine(DATAFOLDER, "first")))
        {
            var restored = Directory.EnumerateFiles(RESTOREFOLDER, Path.GetFileName(source), SearchOption.AllDirectories).Single();
            Assert.That(File.ReadAllBytes(restored), Is.EqualTo(File.ReadAllBytes(source)), restored);
        }
    }

    /// <summary>
    /// The archived volumes cannot be read, so a restore without --unfreeze fails
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task ARestoreOfArchivedVolumesFailsWithoutUnfreezeAsync()
    {
        await BackupAndArchiveEverythingAsync();

        using var c = new Controller(ArchiveTarget, new Dictionary<string, string?>(RestoreOptions(false)) { ["number-of-retries"] = "0" }, null);
        try
        {
            var res = await c.RestoreAsync([FirstFolder]);
            Assert.That(res.Errors.Concat(res.Warnings), Is.Not.Empty);
        }
        catch (Exception ex) when (ex is not AssertionException)
        {
            // Failing with an exception is also failing
        }
        Assert.That(ArchiveFolderBackend.Requests, Is.Empty);
        // The files may be created, but their contents cannot be read from the destination
        Assert.That(Directory.EnumerateFiles(Path.Combine(DATAFOLDER, "first")).All(source =>
        {
            var restored = Path.Combine(RESTOREFOLDER, Path.GetFileName(source));
            return !File.Exists(restored) || !File.ReadAllBytes(restored).SequenceEqual(File.ReadAllBytes(source));
        }), Is.True);
    }

    /// <summary>
    /// With --unfreeze, the restore asks for the volumes it reads, waits until they are back, then restores
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task ARestoreWithUnfreezeWaitsForTheVolumesAsync()
    {
        var needed = await BackupAndArchiveEverythingAsync();
        ArchiveFolderBackend.ChecksBeforeAvailable = 2;

        using (var c = new Controller(ArchiveTarget, RestoreOptions(true), null))
            TestUtils.AssertResults(await c.RestoreAsync([FirstFolder]));

        Assert.That(ArchiveFolderBackend.Requests, Is.EquivalentTo(needed), "Exactly the volumes the restore reads are asked for, once");
        Assert.That(needed.All(x => ArchiveFolderBackend.States[x] == ArchiveRestoreState.Available), Is.True);
        AssertFirstFolderRestored();
    }

    /// <summary>
    /// A volume that is in archive storage again while the restore waits is asked for again
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AVolumeArchivedAgainIsAskedForAgainAsync()
    {
        var needed = await BackupAndArchiveEverythingAsync();
        ArchiveFolderBackend.ChecksBeforeAvailable = 1;
        var again = needed[0];
        var archivedAgain = false;
        ArchiveFolderBackend.BeforeStateCheck = name =>
        {
            // The first check after all the requests finds the copy gone
            if (name == again && !archivedAgain && ArchiveFolderBackend.Requests.Count == needed.Count)
            {
                archivedAgain = true;
                ArchiveFolderBackend.States[name] = ArchiveRestoreState.Archived;
            }
        };

        using (var c = new Controller(ArchiveTarget, RestoreOptions(true), null))
            TestUtils.AssertResults(await c.RestoreAsync([FirstFolder]));

        Assert.That(archivedAgain, Is.True);
        Assert.That(ArchiveFolderBackend.Requests.Count(x => x == again), Is.EqualTo(2));
        AssertFirstFolderRestored();
    }

    /// <summary>
    /// Stopping the restore while it waits ends it without restoring anything
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task StoppingTheWaitRestoresNothingAsync()
    {
        var needed = await BackupAndArchiveEverythingAsync();

        using var c = new Controller(ArchiveTarget, RestoreOptions(true), null);
        var restore = c.RestoreAsync([FirstFolder]);
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (ArchiveFolderBackend.Requests.Count < needed.Count && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.That(ArchiveFolderBackend.Requests.Count, Is.EqualTo(needed.Count));
        await c.StopAsync();

        var res = await restore.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.That(res.Errors, Is.Empty);
        Assert.That(res.Warnings.Any(x => x.Contains("UnfreezeWaitStopped")), Is.True);
        Assert.That(Directory.Exists(RESTOREFOLDER) ? Directory.EnumerateFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories) : [], Is.Empty);
    }

    /// <summary>
    /// A dry run asks for nothing and does not wait
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task ADryRunRestoreWithUnfreezeAsksForNothingAsync()
    {
        await BackupAndArchiveEverythingAsync();

        using var c = new Controller(ArchiveTarget, new Dictionary<string, string?>(RestoreOptions(true)) { ["dry-run"] = "true" }, null);
        var restore = c.RestoreAsync([FirstFolder]);
        try
        {
            await restore.WaitAsync(TimeSpan.FromMinutes(1));
        }
        catch (TimeoutException)
        {
            Assert.Fail("A dry run waited for the volumes");
        }
        catch (Exception ex) when (ex is not AssertionException)
        {
            // The dry run of the restore itself cannot read the archived volumes
        }
        Assert.That(ArchiveFolderBackend.Requests, Is.Empty);
    }
}
