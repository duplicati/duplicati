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
using System.Threading;
using System.Threading.Tasks;
using Raid0Backend = Duplicati.Library.Backend.Raid0Backend;
using Raid5Backend = Duplicati.Library.Backend.Raid5Backend;
using Raid5PartName = Duplicati.Library.Backend.Raid5PartName;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Raid5")]
public class Raid5BackendTests : BasicSetupHelper
{
    /// <summary>The folder of a destination, numbered from zero</summary>
    private string Folder(int destination) => Path.Combine(TARGETFOLDER, "disk" + destination);

    /// <summary>The options that make a RAID 5 of the folders</summary>
    private Dictionary<string, string?> RaidOptions(Dictionary<string, string?> options, int count = 3)
    {
        var result = new Dictionary<string, string?>(options);
        for (var i = 0; i < count; i++)
            result[Raid5Backend.DESTINATION_OPTION_PREFIX + (i + 1)] = "file://" + Folder(i);
        return result;
    }

    /// <summary>Creates the backend through the loader, as an operation does</summary>
    private IBackend CreateBackend(int count = 3, params string[] flags)
    {
        var options = RaidOptions(flags.ToDictionary(x => x, x => (string?)"true"), count);
        return BackendLoader.GetBackend("raid5://", options.ToDictionary(x => x.Key, x => (string?)x.Value))!;
    }

    private static async Task<Dictionary<string, long>> ListAsync(IBackend backend)
    {
        var files = new Dictionary<string, long>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            files.Add(entry.Name, entry.Size);
        return files;
    }

    private string WriteSource(byte[] content)
    {
        var path = Path.Combine(BASEFOLDER, "source-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] RandomData(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    private async Task<byte[]> GetAsync(IBackend backend, string name)
    {
        var path = Path.Combine(BASEFOLDER, "got-" + Guid.NewGuid().ToString("N"));
        await backend.GetAsync(name, path, CancellationToken.None);
        return File.ReadAllBytes(path);
    }

    /// <summary>Runs the action and returns what it throws</summary>
    private static async Task<Exception?> CatchAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>The path of one part of a file; there must be one upload only</summary>
    private string PartPath(string name, int index)
        => Directory.GetDirectories(TARGETFOLDER).SelectMany(Directory.GetFiles)
            .Single(x => Raid5PartName.Parse(Path.GetFileName(x)) is { } part && part.Name == name && part.Index == index);

    private void MoveAway(int destination) => Directory.Move(Folder(destination), Folder(destination) + "-away");
    private void MoveBack(int destination) => Directory.Move(Folder(destination) + "-away", Folder(destination));

    [Test]
    public async Task ABackupCanBeRecreatedAndRestoredWithAnyDestinationLostAsync()
    {
        for (var i = 0; i < 10; i++)
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"), RandomData(30_000 + i));

        var options = RaidOptions(TestOptions.Expand(new { dblock_size = "60kb" }));
        using (var c = new Library.Main.Controller("raid5://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { full_remote_verification = "true" }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));

        var counts = Enumerable.Range(0, 3).Select(x => Directory.GetFiles(Folder(x)).Length).ToList();
        Assert.That(counts[0], Is.GreaterThan(3));
        Assert.That(counts, Is.All.EqualTo(counts[0]), "Each file has one part on each destination");

        for (var lost = 0; lost < 3; lost++)
        {
            MoveAway(lost);
            File.Delete(DBFILE);
            using (var c = new Library.Main.Controller("raid5://", options, null))
                Assert.That((await c.RepairAsync()).Errors, Is.Empty);

            var target = Path.Combine(RESTOREFOLDER, "lost" + lost);
            using (var c = new Library.Main.Controller("raid5://", options.Expand(new { restore_path = target, no_local_blocks = "true" }), null))
                Assert.That((await c.RestoreAsync(["*"])).Errors, Is.Empty);
            for (var i = 0; i < 10; i++)
                Assert.That(File.ReadAllBytes(Path.Combine(target, $"f{i}.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"))));
            MoveBack(lost);
        }

        // A disk that is replaced with an empty one is filled by a repair
        Directory.Delete(Folder(1), true);
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { raid5_rebuild = "true" }), null))
            Assert.That((await c.RepairAsync()).Errors, Is.Empty);
        Assert.That(Directory.GetFiles(Folder(1)), Has.Length.EqualTo(counts[0]));

        // Everything is complete again, so the next backup and its deletes work without a warning
        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new");
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { keep_versions = "1" }), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    [Test]
    public async Task ABackupDoesNotStoreFilesWithoutRedundancyAsync()
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), RandomData(1000));
        var options = RaidOptions(TestOptions);
        using (var c = new Library.Main.Controller("raid5://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // A disk that is not connected, so its folder cannot be created either
        MoveAway(1);
        File.WriteAllText(Folder(1), "");
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "b"), RandomData(1001));
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { number_of_retries = "0" }), null))
            Assert.That(await CatchAsync(async () => await c.BackupAsync([DATAFOLDER])), Is.Not.Null);

        // It goes on when the disk is back
        File.Delete(Folder(1));
        MoveBack(1);
        using (var c = new Library.Main.Controller("raid5://", options, null))
            Assert.That((await c.BackupAsync([DATAFOLDER])).Errors, Is.Empty);
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { full_remote_verification = "true" }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
        using var backend = CreateBackend();
        foreach (var (name, size) in await ListAsync(backend))
            Assert.That((await GetAsync(backend, name)).Length, Is.EqualTo(size), name);
    }

    [Test]
    public async Task FilesOfAnyLengthAreReadWithAnyPartMissingAsync([Values(3, 4, 7)] int count)
    {
        using var backend = CreateBackend(count);
        await backend.CreateFolderAsync(CancellationToken.None);
        const int chunk = 64 * 1024;
        var lengths = new[] { 0, 1, count, chunk * (count - 1), chunk * (count - 1) + 1 };
        foreach (var length in lengths)
            await backend.PutAsync("f" + length, WriteSource(RandomData(length)), CancellationToken.None);

        Assert.That(await ListAsync(backend), Is.EquivalentTo(lengths.ToDictionary(x => "f" + x, x => (long)x)));
        foreach (var length in lengths)
            for (var index = 0; index < count; index++)
            {
                var path = PartPath("f" + length, index);
                File.Move(path, Path.Combine(BASEFOLDER, "hidden"), true);

                // One instance does not know that the part is gone, the other one does
                Assert.That(await GetAsync(backend, "f" + length), Is.EqualTo(RandomData(length)), $"{length} without {index}");
                using (var fresh = CreateBackend(count))
                    Assert.That(await GetAsync(fresh, "f" + length), Is.EqualTo(RandomData(length)), $"{length} without {index}");
                File.Move(Path.Combine(BASEFOLDER, "hidden"), path);
            }
    }

    [Test]
    public async Task ADamagedPartIsReplacedByTheParityAsync()
    {
        using var backend = CreateBackend();
        await backend.CreateFolderAsync(CancellationToken.None);
        var data = RandomData(100_000);
        await backend.PutAsync("a", WriteSource(data), CancellationToken.None);

        void Damage(int index)
        {
            var path = PartPath("a", index);
            var bytes = File.ReadAllBytes(path);
            bytes[1234] ^= 1;
            File.WriteAllBytes(path, bytes);
        }

        Damage(1);
        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(data));

        // With two damaged parts it fails, and does not return wrong data
        Damage(2);
        Assert.That((await CatchAsync(() => GetAsync(backend, "a")) as UserInformationException)?.HelpID, Is.EqualTo("Raid5PartDamaged"));
    }

    [Test]
    public async Task ADamagedPartIsUploadedAgainWithTheRebuildOptionAsync()
    {
        var data = RandomData(100_000);
        using (var backend = CreateBackend())
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            await backend.PutAsync("a", WriteSource(data), CancellationToken.None);
        }

        for (var index = 0; index < 2; index++)
        {
            var path = PartPath("a", index);
            var good = File.ReadAllBytes(path);
            var bad = (byte[])good.Clone();
            bad[1234] ^= 1;
            File.WriteAllBytes(path, bad);

            foreach (var flags in new[] { [], new[] { "raid5-rebuild", "dry-run" } })
            {
                using var backend = CreateBackend(3, flags);
                Assert.That(await GetAsync(backend, "a"), Is.EqualTo(data));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bad), "Nothing is uploaded without the option or in a dry run");
            }

            using (var backend = CreateBackend(3, "raid5-rebuild"))
                Assert.That(await GetAsync(backend, "a"), Is.EqualTo(data));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(good), $"Part {index} is the same as before");
        }

        Assert.That(AllParts(), Has.Length.EqualTo(3));

        // Any destination can be lost again
        for (var lost = 0; lost < 3; lost++)
        {
            MoveAway(lost);
            using (var backend = CreateBackend())
                Assert.That(await GetAsync(backend, "a"), Is.EqualTo(data));
            MoveBack(lost);
        }
    }

    [Test]
    public async Task AFileIsReadWhenItsDamagedPartCannotBeReplacedAsync()
    {
        var destinations = CreateFaultyDestinations();
        using var backend = new Raid5Backend(destinations, true);
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("a", WriteSource(RandomData(100_000)), CancellationToken.None);
        var path = PartPath("a", 0);
        var bytes = File.ReadAllBytes(path);
        bytes[1234] ^= 1;
        File.WriteAllBytes(path, bytes);

        foreach (var destination in destinations)
            destination.FailAfterPut = true;

        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(RandomData(100_000)));
    }

    [Test]
    public async Task AReplacedDestinationIsFilledAgainAsync()
    {
        var lengths = new[] { 0, 1, 50_000, 70_001 };
        using (var backend = CreateBackend())
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            foreach (var length in lengths)
                await backend.PutAsync("f" + length, WriteSource(RandomData(length)), CancellationToken.None);
        }

        var before = Directory.GetFiles(Folder(1)).ToDictionary(x => Path.GetFileName(x)!, File.ReadAllBytes);
        Directory.Delete(Folder(1), true);

        foreach (var dryRun in new[] { "dry-run", "dryrun" })
        {
            using (var backend = CreateBackend(3, "raid5-rebuild", dryRun))
                Assert.That(await ListAsync(backend), Has.Count.EqualTo(4));
            Assert.That(Directory.Exists(Folder(1)), Is.False, "A dry run changes nothing");
        }

        using (var backend = CreateBackend())
        {
            Assert.That(await ListAsync(backend), Has.Count.EqualTo(4));
            Assert.That(Directory.Exists(Folder(1)), Is.False, "Nothing is uploaded without the option");
        }

        using (var backend = CreateBackend(3, "raid5-rebuild"))
            Assert.That(await ListAsync(backend), Is.EquivalentTo(lengths.ToDictionary(x => "f" + x, x => (long)x)));
        Assert.That(Directory.GetFiles(Folder(1)).ToDictionary(x => Path.GetFileName(x)!, File.ReadAllBytes), Is.EquivalentTo(before), "The parts are the same as the lost ones");

        // Another destination can be lost now
        MoveAway(0);
        using (var backend = CreateBackend())
            foreach (var length in lengths)
                Assert.That(await GetAsync(backend, "f" + length), Is.EqualTo(RandomData(length)));
    }

    [Test]
    public async Task AnInterruptedUploadIsNotListedWithTheFullSizeAsync()
    {
        using (var backend = CreateBackend())
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            foreach (var length in new[] { 0, 1, 1000 })
                await backend.PutAsync("f" + length, WriteSource(RandomData(length)), CancellationToken.None);
        }

        // One part was uploaded, and only a piece of the second one
        foreach (var name in new[] { "f0", "f1", "f1000" })
        {
            File.Delete(PartPath(name, 0));
            using var part = File.OpenWrite(PartPath(name, 1));
            part.SetLength(10);
        }

        using (var backend = CreateBackend())
        {
            var files = await ListAsync(backend);
            Assert.That(files.Keys, Is.EquivalentTo(new[] { "f0", "f1", "f1000" }));
            Assert.That(files["f0"], Is.Not.EqualTo(0));
            Assert.That(files["f1"], Is.LessThan(1));
            Assert.That(files["f1000"], Is.LessThan(1000));
            Assert.That(await CatchAsync(() => GetAsync(backend, "f1000")), Is.InstanceOf<FileMissingException>());

            foreach (var name in files.Keys)
                await backend.DeleteAsync(name, CancellationToken.None);
        }

        Assert.That(Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public async Task AFileIsReplacedByTheNewestUploadAsync()
    {
        using var backend = CreateBackend();
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None);

        // This instance has not listed, and still removes the parts of the first upload
        var first = Directory.GetDirectories(TARGETFOLDER).SelectMany(Directory.GetFiles).ToDictionary(x => x, File.ReadAllBytes);
        using (var other = CreateBackend())
            await other.PutAsync("a", WriteSource(RandomData(600)), CancellationToken.None);
        for (var i = 0; i < 3; i++)
            Assert.That(Directory.GetFiles(Folder(i)), Has.Length.EqualTo(1));

        // The first instance still knows the parts that are gone, and lists again
        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(RandomData(600)));

        // With the parts of both uploads there, the newest one is used
        foreach (var (path, content) in first)
            File.WriteAllBytes(path, content);
        Assert.That(Directory.GetFiles(Folder(0)), Has.Length.EqualTo(2));
        Assert.That(await ListAsync(backend), Is.EquivalentTo(new Dictionary<string, long> { ["a"] = 600 }));
        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(RandomData(600)));

        // This one knows both
        await backend.PutAsync("a", WriteSource(RandomData(700)), CancellationToken.None);
        for (var i = 0; i < 3; i++)
            Assert.That(Directory.GetFiles(Folder(i)), Has.Length.EqualTo(1));
        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(RandomData(700)));

        // An upload that did not finish does not hide the one before
        var stale = Path.GetFileName(PartPath("a", 0));
        File.WriteAllBytes(Path.Combine(Folder(2), (Raid5PartName.Parse(stale)!.Value with { Size = 9, Generation = long.MaxValue }).ToString()), new byte[37]);
        using var fresh = CreateBackend();
        Assert.That(await ListAsync(fresh), Is.EquivalentTo(new Dictionary<string, long> { ["a"] = 700 }));
        await fresh.DeleteAsync("a", CancellationToken.None);
        Assert.That(Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories), Is.Empty);
    }

    /// <summary>A destination in a folder, which fails when the test says so</summary>
    private sealed class FaultyDestination(IBackend inner) : IBackend
    {
        /// <summary>An upload stores the part and then reports a failure</summary>
        public bool FailAfterPut { get; set; }
        /// <summary>An upload stores nothing and waits until it is cancelled</summary>
        public bool BlockPut { get; set; }
        /// <summary>Completes when an upload waits to be cancelled</summary>
        public TaskCompletionSource PutBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>A delete fails</summary>
        public bool FailDelete { get; set; }

        public string DisplayName => inner.DisplayName;
        public string ProtocolKey => inner.ProtocolKey;
        public string Description => inner.Description;
        public IList<ICommandLineArgument> SupportedCommands => inner.SupportedCommands;
        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);
        public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken) => inner.GetAsync(remotename, filename, cancellationToken);
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => inner.GetDNSNamesAsync(cancelToken);
        public Task TestAsync(bool alsoWrite, CancellationToken cancellationToken) => inner.TestAsync(alsoWrite, cancellationToken);
        public Task CreateFolderAsync(CancellationToken cancellationToken) => inner.CreateFolderAsync(cancellationToken);
        public void Dispose() => inner.Dispose();

        public async Task PutAsync(string remotename, string filename, CancellationToken cancellationToken)
        {
            if (BlockPut)
            {
                PutBlocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await inner.PutAsync(remotename, filename, cancellationToken);
            if (FailAfterPut)
                throw new IOException("The connection was lost");
        }

        public Task DeleteAsync(string remotename, CancellationToken cancellationToken)
            => FailDelete ? throw new IOException("The destination is away") : inner.DeleteAsync(remotename, cancellationToken);
    }

    /// <summary>Creates three folders that can be made to fail</summary>
    private FaultyDestination[] CreateFaultyDestinations()
        => Enumerable.Range(0, 3)
            .Select(x => new FaultyDestination(BackendLoader.GetBackend("file://" + Folder(x), new Dictionary<string, string?>())!))
            .ToArray();

    /// <summary>Creates the backend on three folders that can be made to fail</summary>
    private (Raid5Backend Backend, FaultyDestination[] Destinations) CreateFaultyBackend()
    {
        var destinations = CreateFaultyDestinations();
        return (new Raid5Backend(destinations, false), destinations);
    }

    private string[] AllParts() => Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories);

    [Test]
    public async Task AFailedUploadLeavesNoPartAsync()
    {
        var (backend, destinations) = CreateFaultyBackend();
        using var _ = backend;
        await backend.CreateFolderAsync(CancellationToken.None);

        // The part is stored, but the destination reports a failure
        destinations[1].FailAfterPut = true;
        Assert.That(await CatchAsync(() => backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None)), Is.InstanceOf<IOException>());
        Assert.That(AllParts(), Is.Empty);
        destinations[1].FailAfterPut = false;

        // The upload is cancelled when two of the three parts are stored. With the two parts
        // left, the file would be listed as a complete one that has no redundancy.
        destinations[1].BlockPut = true;
        using var cancel = new CancellationTokenSource();
        var upload = backend.PutAsync("a", WriteSource(RandomData(500)), cancel.Token);
        await destinations[1].PutBlocked.Task;
        while (AllParts().Length < 2)
            await Task.Delay(10);
        cancel.Cancel();
        Assert.That(await CatchAsync(() => upload), Is.InstanceOf<OperationCanceledException>());
        Assert.That(AllParts(), Is.Empty);
        Assert.That(await ListAsync(backend), Is.Empty);
    }

    [Test]
    public async Task ADeleteThatFailsOnOneDestinationRemovesTheOtherPartsAsync()
    {
        var (backend, destinations) = CreateFaultyBackend();
        using var _ = backend;
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None);

        // What is left does not depend on which delete finished before the failure
        destinations[2].FailDelete = true;
        Assert.That(await CatchAsync(() => backend.DeleteAsync("a", CancellationToken.None)), Is.InstanceOf<IOException>());
        Assert.That(AllParts().Select(Path.GetDirectoryName), Is.EqualTo(new[] { Folder(2) }));

        // The caller tries again, which removes the rest
        destinations[2].FailDelete = false;
        await backend.DeleteAsync("a", CancellationToken.None);
        Assert.That(AllParts(), Is.Empty);
    }

    [Test]
    public async Task AnUploadIsNewerThanTheKnownOnesWhateverTheClockSaysAsync()
    {
        using (var backend = CreateBackend())
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            await backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None);
        }

        // The first upload was made by a machine with the clock a day ahead
        var ahead = DateTime.UtcNow.AddDays(1).Ticks;
        foreach (var path in AllParts())
            File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, (Raid5PartName.Parse(Path.GetFileName(path))!.Value with { Generation = ahead }).ToString()));

        using (var backend = CreateBackend())
        {
            await backend.PutAsync("a", WriteSource(RandomData(600)), CancellationToken.None);
            Assert.That(AllParts().Select(x => Raid5PartName.Parse(Path.GetFileName(x))!.Value.Generation), Is.All.GreaterThan(ahead));
        }

        using var fresh = CreateBackend();
        Assert.That(await GetAsync(fresh, "a"), Is.EqualTo(RandomData(600)));
    }

    [Test]
    public async Task APathInTheUrlIsAFolderInEachDestinationAsync()
    {
        // The engine points a backend without folders at a sub-folder through the url
        IBackend Create(string url) => BackendLoader.GetBackend(url, RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value))!;

        using var one = Create("raid5://one");
        using var two = Create("raid5://one/two");
        foreach (var backend in new[] { one, two })
            await backend.CreateFolderAsync(CancellationToken.None);
        await one.PutAsync("x", WriteSource(RandomData(500)), CancellationToken.None);
        await two.PutAsync("x", WriteSource(RandomData(600)), CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            Assert.That(Directory.GetFiles(Folder(i)), Is.Empty);
            Assert.That(Directory.GetFiles(Path.Combine(Folder(i), "one")), Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(Path.Combine(Folder(i), "one", "two")), Has.Length.EqualTo(1));
        }

        Assert.That(await ListAsync(one), Is.EquivalentTo(new Dictionary<string, long> { ["x"] = 500 }));
        Assert.That(await GetAsync(one, "x"), Is.EqualTo(RandomData(500)));
        Assert.That(await GetAsync(two, "x"), Is.EqualTo(RandomData(600)));
    }

    [Test]
    public async Task ADeleteNeedsEveryDestinationAsync()
    {
        using var backend = CreateBackend();
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None);

        MoveAway(2);
        await ListAsync(backend);
        Assert.That((await CatchAsync(() => backend.DeleteAsync("a", CancellationToken.None)) as UserInformationException)?.HelpID, Is.EqualTo("Raid5DeleteNeedsAllDestinations"));
        Assert.That(await GetAsync(backend, "a"), Is.EqualTo(RandomData(500)), "No part was deleted");

        MoveBack(2);
        await backend.DeleteAsync("a", CancellationToken.None);
        Assert.That(Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories), Is.Empty);
        Assert.That(await CatchAsync(() => GetAsync(backend, "a")), Is.InstanceOf<FileMissingException>());
    }

    [Test]
    public async Task TwoMissingDestinationsFailTheListingAsync()
    {
        using var backend = CreateBackend();
        Assert.That(await CatchAsync(() => ListAsync(backend)), Is.InstanceOf<FolderMissingException>(), "A new backup creates the folders on this error");
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("a", WriteSource(RandomData(500)), CancellationToken.None);
        Assert.That(await ListAsync(backend), Has.Count.EqualTo(1));

        // The files would otherwise look deleted or damaged
        MoveAway(0);
        MoveAway(1);
        Assert.That(await CatchAsync(() => ListAsync(backend)), Is.InstanceOf<FolderMissingException>());
    }

    [Test]
    public async Task MoreDestinationsCanBeAddedAsync()
    {
        using (var backend = CreateBackend(3))
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            await backend.PutAsync("old", WriteSource(RandomData(500)), CancellationToken.None);
        }

        using (var backend = CreateBackend(4))
        {
            await backend.CreateFolderAsync(CancellationToken.None);
            await backend.PutAsync("new", WriteSource(RandomData(600)), CancellationToken.None);
        }

        for (var lost = 0; lost < 4; lost++)
        {
            MoveAway(lost);
            using (var backend = CreateBackend(4))
            {
                Assert.That(await GetAsync(backend, "old"), Is.EqualTo(RandomData(500)));
                Assert.That(await GetAsync(backend, "new"), Is.EqualTo(RandomData(600)));
            }
            MoveBack(lost);
        }
    }

    [Test]
    public async Task TheRemoteNameSuffixIsAddedOnceAsync()
    {
        var options = RaidOptions(new Dictionary<string, string?> { ["remote-filename-suffix"] = ".bin" });
        using var backend = BackendLoader.GetBackend("raid5://", options.ToDictionary(x => x.Key, x => (string?)x.Value))!;
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("x", WriteSource([1]), CancellationToken.None);

        Assert.That(Raid5PartName.Parse(Path.GetFileName(Directory.GetFiles(Folder(0)).Single()))!.Value.Name, Is.EqualTo("x.bin"));
        Assert.That(await ListAsync(backend), Is.EquivalentTo(new Dictionary<string, long> { ["x"] = 1 }));
    }

    /// <summary>Records how far the transfers of the data volumes are, as the user sees it</summary>
    private sealed class ProgressSink : IMessageSink
    {
        private readonly CancellationTokenSource m_stop = new();
        private Task m_poll = Task.CompletedTask;
        public List<(long Size, long Progress)> Seen { get; } = [];

        public void SetBackendProgress(IBackendProgress progress)
            => m_poll = Task.Run(async () =>
            {
                while (!m_stop.IsCancellationRequested)
                {
                    Seen.AddRange(progress.GetActiveTransfers().Where(x => x.Path.Contains(".dblock.")).Select(x => (x.Size, x.Progress)));
                    await Task.Delay(50);
                }
            });

        public async Task StopAsync()
        {
            m_stop.Cancel();
            await m_poll;
        }

        public void SetOperationProgress(IOperationProgress progress) { }
        public void BackendEvent(BackendActionType action, BackendEventType type, string? path, long size) { }
        public void WriteMessage(Library.Logging.LogEntry entry) { }
    }

    [Test]
    [TestCase(null)]
    [TestCase(".bin")]
    public async Task TheSpeedLimitsAndTheProgressApplyToThePartsAsync(string? suffix)
    {
        var data = RandomData(500 * 1024);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "data.bin"), data);
        var options = RaidOptions(TestOptions);
        if (suffix != null)
            options["remote-filename-suffix"] = suffix;

        // 500 KB is stored as 750 KB with the parity, which takes more than three seconds at
        // 200 KB per second. Without the parity it would be 2.5, and with a limit for each part 1.25.
        var sink = new ProgressSink();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { throttle_upload = "200KB" }), sink))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        TestContext.Progress.WriteLine($"The backup took {watch.Elapsed}");
        Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(3)));
        await sink.StopAsync();
        Assert.That(sink.Seen.Select(x => x.Progress).Distinct().Count(), Is.GreaterThan(5), "The progress moves");
        Assert.That(sink.Seen.All(x => x.Progress <= x.Size), Is.True, "The progress never passes the size");

        // The parity is not downloaded, so this is 500 KB
        watch.Restart();
        using (var c = new Library.Main.Controller("raid5://", options.Expand(new { throttle_download = "200KB", restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        TestContext.Progress.WriteLine($"The restore took {watch.Elapsed}");
        Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2)));
        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "data.bin")), Is.EqualTo(data));
    }

    [Test]
    public async Task ADestinationWithoutStreamsIsReportedWithALimitAsync()
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), RandomData(1000));

        // The file backend does not stream when it moves the files
        var options = RaidOptions(TestOptions.Expand(new { throttle_upload = "10MB" }));
        options[Raid5Backend.DESTINATION_OPTION_PREFIX + 3] += "?use-move-for-put=true";
        using var c = new Library.Main.Controller("raid5://", options, null);
        var results = await c.BackupAsync([DATAFOLDER]);
        Assert.That(results.Warnings.Single(), Does.Contain("ThrottleNotSupported"));
        Assert.That(results.Errors, Is.Empty);
    }

    [Test]
    public async Task TheStreamsOfThePartsAreClosedAsync()
    {
        var destinations = Enumerable.Range(0, 3).Select(x => new Library.Backend.File("file://" + Folder(x), new Dictionary<string, string?>())).ToList();
        using var backend = new Raid5Backend(destinations);
        await backend.CreateFolderAsync(CancellationToken.None);
        Assert.That(backend.SupportsStreamWrapping, Is.True);

        var streams = new System.Collections.Concurrent.ConcurrentBag<Stream>();
        Stream Wrap(Stream stream)
        {
            streams.Add(stream);
            return stream;
        }

        var data = RandomData(100_000);
        await backend.PutAsync("a", WriteSource(data), Wrap, CancellationToken.None);
        Assert.That(streams, Has.Count.EqualTo(3));

        // Keep the output in a folder cleaned by BasicSetupHelper to avoid colliding with SyncHandlerTests.
        var target = Path.Combine(RESTOREFOLDER, "target");
        await backend.GetAsync("a", target, Wrap, CancellationToken.None);
        Assert.That(streams, Has.Count.EqualTo(5), "The parity is not downloaded");
        Assert.That(File.ReadAllBytes(target), Is.EqualTo(data));
        Assert.That(streams.Any(x => x.CanRead || x.CanWrite), Is.False);
    }

    [Test]
    public void ThreeDestinationsAreNeededAndNoneCanBeARaid()
    {
        var ex = Assert.Throws<UserInformationException>(() => CreateBackend(2));
        Assert.That(ex!.HelpID, Is.EqualTo("Raid5TooFewDestinations"));

        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        options[Raid5Backend.DESTINATION_OPTION_PREFIX + 3] = "raid0://?" + Raid0Backend.DESTINATION_OPTION_PREFIX + "1=" + Uri.EscapeDataString("file://" + Folder(3))
            + "&" + Raid0Backend.DESTINATION_OPTION_PREFIX + "2=" + Uri.EscapeDataString("file://" + Folder(4));
        ex = Assert.Throws<UserInformationException>(() => BackendLoader.GetBackend("raid5://", options));
        Assert.That(ex!.HelpID, Is.EqualTo("Raid5NestedDestination"));
    }

    [Test]
    public void OnlyNamesOfPartsAreRead()
    {
        var part = new Raid5PartName("duplicati-b1.dblock.zip", 2, 3, 0x1234, 77);
        Assert.That(Raid5PartName.Parse(part.ToString()), Is.EqualTo(part));
        foreach (var name in new[] { "duplicati-b1.dblock.zip", "a.raid5-3-3-1-000000000000004d", "a.raid5-0-2-1-000000000000004d", "a.raid5-0-3-1-4d", part + ".tmp" })
            Assert.That(Raid5PartName.Parse(name), Is.Null, name);
    }

    [Test]
    public void TheDestinationUrlsAreTreatedAsPasswords()
    {
        // The urls hold credentials, so the server encrypts them and leaves them out of exports
        for (var i = 1; i <= Raid5Backend.MAX_DESTINATIONS; i++)
            Assert.That(Connection.PasswordFieldNames, Does.Contain(Raid5Backend.DESTINATION_OPTION_PREFIX + i));
    }

    [Test]
    public async Task ADestinationWithoutItsMarkerFileIsReadFromTheOthersAsync()
    {
        // The file backend fails when it is created, before anything is listed
        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        for (var i = 0; i < 3; i++)
        {
            Directory.CreateDirectory(Folder(i));
            File.WriteAllText(Path.Combine(Folder(i), "disk.txt"), "");
            options[Raid5Backend.DESTINATION_OPTION_PREFIX + (i + 1)] += "?alternate-destination-marker=disk.txt";
        }

        var data = RandomData(1000);
        using (var backend = BackendLoader.GetBackend("raid5://", options)!)
            await backend.PutAsync("a", WriteSource(data), CancellationToken.None);

        for (var lost = 0; lost < 3; lost++)
        {
            MoveAway(lost);
            using (var backend = BackendLoader.GetBackend("raid5://", options)!)
            {
                Assert.That(await ListAsync(backend), Is.EqualTo(new Dictionary<string, long> { ["a"] = data.Length }));
                Assert.That(await GetAsync(backend, "a"), Is.EqualTo(data));

                // The error of the destination is the one that is reported
                foreach (var action in new Func<Task>[]
                {
                    () => backend.PutAsync("b", WriteSource(data), CancellationToken.None),
                    () => backend.TestAsync(false, CancellationToken.None),
                    () => backend.CreateFolderAsync(CancellationToken.None),
                })
                    Assert.That((await CatchAsync(action) as UserInformationException)?.HelpID, Is.EqualTo("NoDestinationWithMarker"));
                Assert.That((await CatchAsync(() => backend.DeleteAsync("a", CancellationToken.None)) as UserInformationException)?.HelpID, Is.EqualTo("Raid5DeleteNeedsAllDestinations"));
                Assert.That(await ListAsync(backend), Has.Count.EqualTo(1), "The failed upload left nothing");
            }
            MoveBack(lost);
        }

        // Two missing destinations are one too many. The engine would create the folder of the first one
        // if it only got the error for a missing folder.
        MoveAway(0);
        MoveAway(1);
        options[Raid5Backend.DESTINATION_OPTION_PREFIX + 1] = "file://" + Folder(0);
        using (var backend = BackendLoader.GetBackend("raid5://", options)!)
            Assert.That((await CatchAsync(() => ListAsync(backend)) as UserInformationException)?.HelpID, Is.EqualTo("NoDestinationWithMarker"));
    }

    [Test]
    public void ADestinationWithAnUnknownSchemeIsAnError()
    {
        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        options[Raid5Backend.DESTINATION_OPTION_PREFIX + 2] = "nosuchbackend://folder";
        var ex = Assert.Throws<UserInformationException>(() => BackendLoader.GetBackend("raid5://", options));
        Assert.That(ex!.HelpID, Is.EqualTo("Raid5UnsupportedDestination"));
    }

    [Test]
    public async Task ADestinationThatComesBackIsUsedFromTheNextListingAsync()
    {
        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        for (var i = 0; i < 3; i++)
        {
            Directory.CreateDirectory(Folder(i));
            File.WriteAllText(Path.Combine(Folder(i), "disk.txt"), "");
            options[Raid5Backend.DESTINATION_OPTION_PREFIX + (i + 1)] += "?alternate-destination-marker=disk.txt";
        }

        var data = RandomData(1000);
        using (var backend = BackendLoader.GetBackend("raid5://", options)!)
            await backend.PutAsync("a", WriteSource(data), CancellationToken.None);

        for (var lost = 0; lost < 3; lost++)
        {
            // The same instance is used for a whole operation, so it has to find the destination again
            MoveAway(lost);
            using var backend = BackendLoader.GetBackend("raid5://", options)!;
            Assert.That(await ListAsync(backend), Has.Count.EqualTo(1));
            Assert.That((await CatchAsync(() => backend.PutAsync("b", WriteSource(data), CancellationToken.None)) as UserInformationException)?.HelpID, Is.EqualTo("NoDestinationWithMarker"));

            MoveBack(lost);
            await backend.PutAsync("b", WriteSource(data), CancellationToken.None);
            await backend.TestAsync(false, CancellationToken.None);
            Assert.That(await ListAsync(backend), Has.Count.EqualTo(2));
            Assert.That(Directory.GetFiles(Folder(lost)), Has.Length.EqualTo(3), "The marker and a part of each file");
            Assert.That(await GetAsync(backend, "b"), Is.EqualTo(data));
            await backend.DeleteAsync("b", CancellationToken.None);
            Assert.That(Directory.GetFiles(Folder(lost)), Has.Length.EqualTo(2));
        }
    }

    [Test]
    public void ADestinationWithAMistakeInItsSetupIsAnError()
    {
        // Only a destination that may be away is left out, so the mistake is reported at once
        BackendLoader.AddBackend(new SetupErrorBackend());
        try
        {
            var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
            options[Raid5Backend.DESTINATION_OPTION_PREFIX + 2] = SetupErrorBackend.PROTOCOL_KEY + "://folder";
            Assert.Throws<ArgumentException>(() => BackendLoader.GetBackend("raid5://", options));
        }
        finally
        {
            BackendLoader.RemoveBackend(SetupErrorBackend.PROTOCOL_KEY);
        }
    }

    [Test]
    public void ARaidThatCannotBeCreatedIsNotLeftOut()
    {
        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        options[Raid5Backend.DESTINATION_OPTION_PREFIX + 3] = "raid0://";
        var ex = Assert.Throws<UserInformationException>(() => BackendLoader.GetBackend("raid5://", options));
        Assert.That(ex!.HelpID, Is.EqualTo("Raid0TooFewDestinations"));
    }

    /// <summary>A backend that cannot be created, with an error that is not from a destination that is away</summary>
    private sealed class SetupErrorBackend : IBackend
    {
        public const string PROTOCOL_KEY = "raid5setuperror";

        public SetupErrorBackend()
        {
        }

        public SetupErrorBackend(string url, Dictionary<string, string?> options)
            => throw new ArgumentException("The setup is wrong");

        public string DisplayName => PROTOCOL_KEY;
        public string ProtocolKey => PROTOCOL_KEY;
        public string Description => PROTOCOL_KEY;
        public IList<ICommandLineArgument> SupportedCommands => [];
        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(string remotename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task TestAsync(bool alsoWrite, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CreateFolderAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
