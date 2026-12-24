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
    private Dictionary<string, string> RaidOptions(Dictionary<string, string> options, int count = 3)
    {
        var result = new Dictionary<string, string>(options);
        for (var i = 0; i < count; i++)
            result[Raid5Backend.DESTINATION_OPTION_PREFIX + (i + 1)] = "file://" + Folder(i);
        return result;
    }

    /// <summary>Creates the backend through the loader, as an operation does</summary>
    private IBackend CreateBackend(int count = 3, params string[] flags)
    {
        var options = RaidOptions(flags.ToDictionary(x => x, x => "true"), count);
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

        using (var backend = CreateBackend(3, "raid5-rebuild", "dry-run"))
            Assert.That(await ListAsync(backend), Has.Count.EqualTo(4));
        Assert.That(Directory.Exists(Folder(1)), Is.False, "A dry run changes nothing");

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

        // This instance does not know of the first upload, so it leaves the parts
        using (var other = CreateBackend())
            await other.PutAsync("a", WriteSource(RandomData(600)), CancellationToken.None);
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
        var options = RaidOptions(new Dictionary<string, string> { ["remote-filename-suffix"] = ".bin" });
        using var backend = BackendLoader.GetBackend("raid5://", options.ToDictionary(x => x.Key, x => (string?)x.Value))!;
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("x", WriteSource([1]), CancellationToken.None);

        Assert.That(Raid5PartName.Parse(Path.GetFileName(Directory.GetFiles(Folder(0)).Single()))!.Value.Name, Is.EqualTo("x.bin"));
        Assert.That(await ListAsync(backend), Is.EquivalentTo(new Dictionary<string, long> { ["x"] = 1 }));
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
}
