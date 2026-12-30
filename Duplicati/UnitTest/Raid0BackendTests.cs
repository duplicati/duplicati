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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Raid0Backend = Duplicati.Library.Backend.Raid0Backend;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Raid0")]
public class Raid0BackendTests : BasicSetupHelper
{
    private string First => Path.Combine(TARGETFOLDER, "first");
    private string Second => Path.Combine(TARGETFOLDER, "second");

    /// <summary>The options that make a RAID 0 of the two folders</summary>
    private Dictionary<string, string> RaidOptions(Dictionary<string, string> options)
        => new(options)
        {
            [Raid0Backend.DESTINATION_OPTION_PREFIX + 1] = "file://" + First,
            [Raid0Backend.DESTINATION_OPTION_PREFIX + 2] = "file://" + Second,
        };

    /// <summary>Creates the backend through the loader, as an operation does</summary>
    private IBackend CreateBackend(Dictionary<string, string>? options = null)
        => BackendLoader.GetBackend("raid0://", RaidOptions(options ?? new Dictionary<string, string>()).ToDictionary(x => x.Key, x => (string?)x.Value))!;

    private static async Task<List<string>> Names(IBackend backend)
    {
        var names = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            if (!entry.IsFolder)
                names.Add(entry.Name);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private string WriteSource(string content)
    {
        var path = Path.Combine(BASEFOLDER, "source-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, content);
        return path;
    }

    [Test]
    public async Task ABackupIsSpreadOverTheDestinationsAndCanBeRestoredAndRecreatedAsync()
    {
        var rnd = new Random(479);
        for (var i = 0; i < 20; i++)
        {
            var data = new byte[30_000];
            rnd.NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"), data);
        }

        // Small volumes, so there are enough remote files to spread
        var options = RaidOptions(TestOptions.Expand(new { dblock_size = "40kb" }));

        using (var c = new Library.Main.Controller("raid0://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var first = Directory.GetFiles(First).Select(Path.GetFileName).ToList();
        var second = Directory.GetFiles(Second).Select(Path.GetFileName).ToList();
        Assert.That(first, Is.Not.Empty, "Both destinations get files");
        Assert.That(second, Is.Not.Empty, "Both destinations get files");
        Assert.That(first.Intersect(second), Is.Empty, "Each file is on one destination");
        Assert.That(first.Concat(second).Where(x => x!.Contains(".dlist.")).Count(), Is.EqualTo(1));
        foreach (var name in first)
            Assert.That(Raid0Backend.GetPlacement(name!, 2), Is.EqualTo(0), name);
        foreach (var name in second)
            Assert.That(Raid0Backend.GetPlacement(name!, 2), Is.EqualTo(1), name);

        // The database is recreated from the files on both destinations
        File.Delete(DBFILE);
        using (var c = new Library.Main.Controller("raid0://", options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        using (var c = new Library.Main.Controller("raid0://", options.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        for (var i = 0; i < 20; i++)
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, $"f{i}.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, $"f{i}.bin"))));

        // A second backup and a test of every volume find the files where the first put them
        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new");
        using (var c = new Library.Main.Controller("raid0://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        using (var c = new Library.Main.Controller("raid0://", options.Expand(new { full_remote_verification = "true" }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
    }

    [Test]
    public async Task AFileGoesWhereItsNameIsPlacedAndIsListedGotAndDeletedFromThereAsync()
    {
        using var backend = CreateBackend();
        await backend.CreateFolderAsync(CancellationToken.None);
        Assert.That(Directory.Exists(First) && Directory.Exists(Second), Is.True, "The folder is created on each destination");

        var names = Enumerable.Range(0, 16).Select(i => $"file{i}").ToList();
        foreach (var name in names)
            await backend.PutAsync(name, WriteSource(name), CancellationToken.None);

        foreach (var name in names)
        {
            var folder = Raid0Backend.GetPlacement(name, 2) == 0 ? First : Second;
            Assert.That(File.Exists(Path.Combine(folder, name)), Is.True, name);
        }

        Assert.That(await Names(backend), Is.EqualTo(names.OrderBy(x => x, StringComparer.Ordinal)));

        var target = Path.Combine(BASEFOLDER, "got");
        await backend.GetAsync("file3", target, CancellationToken.None);
        Assert.That(File.ReadAllText(target), Is.EqualTo("file3"));

        await backend.DeleteAsync("file3", CancellationToken.None);
        Assert.That(await Names(backend), Does.Not.Contain("file3"));
        Assert.That(File.Exists(Path.Combine(First, "file3")) || File.Exists(Path.Combine(Second, "file3")), Is.False);
        Assert.ThrowsAsync<FileMissingException>(() => backend.GetAsync("file3", target, CancellationToken.None));
    }

    [Test]
    public async Task AFileOnTheOtherDestinationIsFoundAndReplacedThereAsync()
    {
        // A file that is not where its name places it, as after a destination was added
        var name = Enumerable.Range(0, 100).Select(i => $"moved{i}").First(x => Raid0Backend.GetPlacement(x, 2) == 0);
        Directory.CreateDirectory(First);
        Directory.CreateDirectory(Second);
        File.WriteAllText(Path.Combine(Second, name), "old");

        var target = Path.Combine(BASEFOLDER, "got");
        using (var backend = CreateBackend())
        {
            // A new instance has not listed, so it tries the placed destination first
            await backend.GetAsync(name, target, CancellationToken.None);
            Assert.That(File.ReadAllText(target), Is.EqualTo("old"));
        }

        using (var backend = CreateBackend())
        {
            await Names(backend);
            await backend.PutAsync(name, WriteSource("new"), CancellationToken.None);
            Assert.That(File.ReadAllText(Path.Combine(Second, name)), Is.EqualTo("new"));
            Assert.That(File.Exists(Path.Combine(First, name)), Is.False, "It is not copied to a second destination");
        }
    }

    [Test]
    [TestCase(null)]
    [TestCase(".bin")]
    public async Task AFileIsStreamedToAndFromItsDestinationAsync(string? suffix)
    {
        var options = new Dictionary<string, string>();
        if (suffix != null)
            options["remote-filename-suffix"] = suffix;
        using var backend = CreateBackend(options);
        await backend.CreateFolderAsync(CancellationToken.None);
        var streaming = await backend.GetCapabilityAsync<IStreamingBackend>(CancellationToken.None);
        Assert.That(streaming?.SupportsStreaming, Is.True, "Without this, the speed limits are ignored");

        var names = Enumerable.Range(0, 8).Select(i => $"file{i}").ToList();
        foreach (var name in names)
        {
            using var source = new MemoryStream(Encoding.UTF8.GetBytes(name));
            await streaming!.PutAsync(name, source, CancellationToken.None);
            var folder = Raid0Backend.GetPlacement(name + suffix, 2) == 0 ? First : Second;
            Assert.That(File.Exists(Path.Combine(folder, name + suffix)), Is.True, name);
        }

        // Another instance, which has not listed the files, finds one that is not where its name places it
        var moved = "file3" + suffix;
        var (from, to) = Raid0Backend.GetPlacement(moved, 2) == 0 ? (First, Second) : (Second, First);
        File.Move(Path.Combine(from, moved), Path.Combine(to, moved));
        using var other = CreateBackend(options);
        foreach (var name in names)
        {
            using var target = new MemoryStream();
            await ((IStreamingBackend)other).GetAsync(name, target, CancellationToken.None);
            Assert.That(Encoding.UTF8.GetString(target.ToArray()), Is.EqualTo(name));
        }
    }

    [Test]
    public void StreamingNeedsEveryDestinationToSupportIt()
    {
        // The file backend does not stream when it moves the files
        var streams = new Library.Backend.File("file://" + First, new Dictionary<string, string?>());
        var moves = new Library.Backend.File("file://" + Second, new Dictionary<string, string?> { ["use-move-for-put"] = "true" });
        using var backend = new Raid0Backend([streams, moves]);
        Assert.That(streams.SupportsStreaming, Is.True);
        Assert.That(moves.SupportsStreaming, Is.False);
        Assert.That(backend.SupportsStreaming, Is.False);
    }

    [Test]
    public async Task TheUploadLimitAppliesAsync()
    {
        var data = new byte[500 * 1024];
        new Random(479).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "data.bin"), data);

        // At 100 KB per second, 500 KB takes about five seconds
        var options = RaidOptions(TestOptions.Expand(new { throttle_upload = "100KB" }));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var c = new Library.Main.Controller("raid0://", options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        TestContext.Progress.WriteLine($"The backup took {watch.Elapsed}");
        Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(4)));
    }

    [Test]
    public async Task AFileOnBothDestinationsIsListedOnceAndDeletedFromBothAsync()
    {
        Directory.CreateDirectory(First);
        Directory.CreateDirectory(Second);
        File.WriteAllText(Path.Combine(First, "twice"), "a");
        File.WriteAllText(Path.Combine(Second, "twice"), "a");

        using var backend = CreateBackend();
        Assert.That(await Names(backend), Is.EqualTo(new[] { "twice" }));

        await backend.DeleteAsync("twice", CancellationToken.None);
        Assert.That(File.Exists(Path.Combine(First, "twice")) || File.Exists(Path.Combine(Second, "twice")), Is.False);
    }

    [Test]
    public void AMissingDestinationFolderFailsTheListing()
    {
        Directory.CreateDirectory(First);
        using var backend = CreateBackend();

        // The files on the missing destination would otherwise look deleted
        Assert.ThrowsAsync<FolderMissingException>(() => Names(backend));
    }

    [Test]
    public async Task TheRemoteNameSuffixIsAddedOnceAsync()
    {
        using var backend = CreateBackend(new Dictionary<string, string> { ["remote-filename-suffix"] = ".bin" });
        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.PutAsync("x", WriteSource("x"), CancellationToken.None);

        var stored = Directory.GetFiles(First).Concat(Directory.GetFiles(Second)).Select(Path.GetFileName).ToList();
        Assert.That(stored, Is.EqualTo(new[] { "x.bin" }));
        Assert.That(await Names(backend), Is.EqualTo(new[] { "x" }));
    }

    [Test]
    public async Task APathInTheUrlIsAFolderInEachDestinationAsync()
    {
        // The engine points a backend without folders at a sub-folder through the url
        IBackend Create(string url) => BackendLoader.GetBackend(url, RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value))!;

        using var one = Create("raid0://one");
        using var two = Create("raid0://one/two");
        foreach (var backend in new[] { one, two })
            await backend.CreateFolderAsync(CancellationToken.None);
        await one.PutAsync("x", WriteSource("in one"), CancellationToken.None);
        await two.PutAsync("x", WriteSource("in two"), CancellationToken.None);

        var folder = Raid0Backend.GetPlacement("x", 2) == 0 ? First : Second;
        Assert.That(Directory.GetFiles(folder), Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(folder, "one", "x")), Is.EqualTo("in one"));
        Assert.That(File.ReadAllText(Path.Combine(folder, "one", "two", "x")), Is.EqualTo("in two"));
        Assert.That(await Names(one), Is.EqualTo(new[] { "x" }));
        Assert.That(await Names(two), Is.EqualTo(new[] { "x" }));
    }

    [Test]
    public void TheDestinationsAreNumberedWithoutGaps()
    {
        var prefix = Raid0Backend.DESTINATION_OPTION_PREFIX;
        Assert.That(Raid0Backend.GetDestinationUrls(new Dictionary<string, string?> { [prefix + 1] = "file:///a", [prefix + 2] = "file:///b" }), Is.EqualTo(new[] { "file:///a", "file:///b" }));

        var tooFew = Assert.Throws<UserInformationException>(() => Raid0Backend.GetDestinationUrls(new Dictionary<string, string?> { [prefix + 1] = "file:///a" }));
        Assert.That(tooFew!.HelpID, Is.EqualTo("Raid0TooFewDestinations"));

        var gap = Assert.Throws<UserInformationException>(() => Raid0Backend.GetDestinationUrls(new Dictionary<string, string?> { [prefix + 1] = "file:///a", [prefix + 3] = "file:///c" }));
        Assert.That(gap!.HelpID, Is.EqualTo("Raid0DestinationGap"));
    }

    [Test]
    public void ARaidDestinationCannotHoldAnotherRaid()
    {
        var options = new Dictionary<string, string?>
        {
            // The inner RAID gets its own destinations from its url
            [Raid0Backend.DESTINATION_OPTION_PREFIX + 1] = "raid0://?" + Raid0Backend.DESTINATION_OPTION_PREFIX + "1=" + Uri.EscapeDataString("file://" + First)
                + "&" + Raid0Backend.DESTINATION_OPTION_PREFIX + "2=" + Uri.EscapeDataString("file://" + Path.Combine(TARGETFOLDER, "third")),
            [Raid0Backend.DESTINATION_OPTION_PREFIX + 2] = "file://" + Second,
        };

        var ex = Assert.Throws<UserInformationException>(() => BackendLoader.GetBackend("raid0://", options));
        Assert.That(ex!.HelpID, Is.EqualTo("Raid0NestedDestination"));
    }

    [Test]
    public void TheDestinationUrlsAreTreatedAsPasswords()
    {
        // The urls hold credentials, so the server encrypts them and leaves them out of exports
        for (var i = 1; i <= Raid0Backend.MAX_DESTINATIONS; i++)
            Assert.That(Connection.PasswordFieldNames, Does.Contain(Raid0Backend.DESTINATION_OPTION_PREFIX + i));
    }

    [Test]
    public async Task TheSameMarkerFileOnEachDestinationIsNoWarningAsync([Values] bool optionInUrl)
    {
        foreach (var folder in new[] { First, Second })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "disk.txt"), "");
            File.WriteAllText(Path.Combine(folder, "twice"), "a");
        }

        var options = RaidOptions([]).ToDictionary(x => x.Key, x => (string?)x.Value);
        if (optionInUrl)
            foreach (var key in options.Keys.ToList())
                options[key] += "?alternate-destination-marker=disk.txt";
        else
            options["alternate-destination-marker"] = "disk.txt";

        var warnings = new List<string>();
        using (Library.Logging.Log.StartScope(x => { lock (warnings) warnings.Add(x.FormattedMessage); }, x => x.Level == Library.Logging.LogMessageType.Warning))
        using (var backend = BackendLoader.GetBackend("raid0://", options)!)
            Assert.That(await Names(backend), Is.EqualTo(new[] { "disk.txt", "twice" }));

        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("twice"));
    }

    /// <summary>
    /// The marker of one destination says nothing about a file with that name on the others
    /// </summary>
    [Test]
    public async Task AFileWithTheNameOfAnotherMarkerIsAWarningAsync([Values(1, 2)] int ordinaryFiles)
    {
        var options = new Dictionary<string, string?>();
        for (var i = 1; i <= 3; i++)
        {
            var folder = Path.Combine(TARGETFOLDER, $"d{i}");
            Directory.CreateDirectory(folder);
            options[Raid0Backend.DESTINATION_OPTION_PREFIX + i] = "file://" + folder;
            if (i <= ordinaryFiles || i == 3)
                File.WriteAllText(Path.Combine(folder, "disk.txt"), $"content {i}");
        }
        options[Raid0Backend.DESTINATION_OPTION_PREFIX + 3] += "?alternate-destination-marker=disk.txt";

        var warnings = new List<string>();
        using (Library.Logging.Log.StartScope(x => { lock (warnings) warnings.Add(x.FormattedMessage); }, x => x.Level == Library.Logging.LogMessageType.Warning))
        using (var backend = BackendLoader.GetBackend("raid0://", options)!)
            Assert.That(await Names(backend), Is.EqualTo(new[] { "disk.txt" }));

        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("disk.txt"));
    }

    /// <summary>
    /// A destination that does not have the marker option, as every one that is not a local folder
    /// </summary>
    private sealed class BackendWithoutMarker : NonFolderBackend, IBackend
    {
        public BackendWithoutMarker() { }

        public BackendWithoutMarker(string url, Dictionary<string, string> options)
            : base(url, options.Where(x => x.Key != "alternate-destination-marker").ToDictionary()) { }

        string IBackend.ProtocolKey => "raidtestnomarker";

        IList<ICommandLineArgument> IDynamicModule.SupportedCommands => [];
    }

    /// <summary>
    /// The option can be set for all destinations, but only means something to those that have it
    /// </summary>
    [Test]
    public async Task AFileWithTheNameOfTheMarkerIsAWarningWhereTheOptionIsIgnoredAsync()
    {
        BackendLoader.AddBackend(new BackendWithoutMarker());
        var options = new Dictionary<string, string?> { ["alternate-destination-marker"] = "disk.txt" };
        for (var i = 1; i <= 3; i++)
        {
            var folder = Path.Combine(TARGETFOLDER, $"d{i}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "disk.txt"), $"content {i}");
            options[Raid0Backend.DESTINATION_OPTION_PREFIX + i] = (i == 3 ? "file://" : "raidtestnomarker://") + folder;
        }

        var warnings = new List<string>();
        using (Library.Logging.Log.StartScope(x => { lock (warnings) warnings.Add(x.FormattedMessage); }, x => x.Level == Library.Logging.LogMessageType.Warning))
        using (var backend = BackendLoader.GetBackend("raid0://", options)!)
            Assert.That(await Names(backend), Is.EqualTo(new[] { "disk.txt" }));

        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("disk.txt"));
    }
}
