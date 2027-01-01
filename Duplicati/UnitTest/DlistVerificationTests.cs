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
using Duplicati.Library.Interface;
using IFileEntry = Duplicati.Library.Main.Volumes.IFileEntry;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Volumes;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Testing a dlist file compares its entries with the fileset in the local database and
/// reports the paths that are missing, extra or modified (issue #8293 changed how).
/// </summary>
[TestFixture]
public class DlistVerificationTests : BasicSetupHelper
{
    /// <summary>
    /// Backs up a few files and folders, and returns the entries of the dlist file it made
    /// </summary>
    private async Task<(string Name, List<IFileEntry> Entries)> BackupAsync()
    {
        Directory.CreateDirectory(Path.Combine(DATAFOLDER, "sub"));
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "second");
        File.WriteAllText(Path.Combine(DATAFOLDER, "sub", "c.txt"), "third");
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "sub", "empty.bin"), []);

        var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var dlist = Directory.GetFiles(TARGETFOLDER, "*.dlist.zip").Single();
        using var rd = new FilesetVolumeReader("zip", dlist, new Options(options!));
        return (Path.GetFileName(dlist), rd.Files.ToList());
    }

    /// <summary>
    /// Compares the entries with the fileset of the dlist file in the local database
    /// </summary>
    private async Task<KeyValuePair<TestEntryStatus, string>[]> CompareAsync(string name, IEnumerable<IFileEntry> entries, Func<IFileEntry, string?>? hash = null)
    {
        await using var db = await LocalTestDatabase.CreateAsync(DBFILE, null, CancellationToken.None);
        await using var fl = await db.CreateFilelistAsync(name, CancellationToken.None);
        foreach (var f in entries)
            await fl.AddAsync(f.Path, f.Size, hash == null ? f.Hash : hash(f)!, f.Metasize, f.Metahash, f.BlocklistHashes, f.Type, f.Time, CancellationToken.None);

        var result = new List<KeyValuePair<TestEntryStatus, string>>();
        await foreach (var r in fl.CompareAsync(CancellationToken.None))
            result.Add(r);
        return result.OrderBy(x => x.Key).ThenBy(x => x.Value, StringComparer.Ordinal).ToArray();
    }

    private static KeyValuePair<TestEntryStatus, string> Entry(TestEntryStatus status, string path)
        => new(status, path);

    [Test]
    [Category("Database")]
    public async Task BackupVerifiesTheDlistWithTemporaryTablesOnDiskAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["backup-temp-tables-on-disk"] = "true",
            ["backup-test-samples"] = "1",
            ["full-remote-verification"] = "true",
            ["no-encryption"] = "true"
        };

        using var controller = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await controller.BackupAsync([DATAFOLDER]);
        TestUtils.AssertResults(result);
        var verifications = ((BackupResults)result).TestResults!.Verifications;
        Assert.That(verifications.Any(x => x.Key.EndsWith(".dlist.zip", StringComparison.Ordinal)), Is.True);
    }

    [TestCase(false, 2)]
    [TestCase(true, 1)]
    [Category("Database")]
    public async Task PostBackupVerificationUsesTheBackupTempStoreAsync(bool onDisk, long expected)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        if (onDisk)
            options["backup-temp-tables-on-disk"] = "true";

        await using var backup = await LocalBackupDatabase.CreateAsync(DBFILE, new Options(options!), CancellationToken.None);
        await using var verification = await LocalTestDatabase.CreateAsync(backup, null, CancellationToken.None);
        await using var cmd = verification.Connection.CreateCommand();
        cmd.Transaction = verification.Transaction.Transaction;
        cmd.CommandText = "PRAGMA temp_store";
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Database")]
    public async Task AMatchingDlistHasNoDifferencesAsync()
    {
        var (name, entries) = await BackupAsync();
        Assert.That(entries.Count, Is.GreaterThanOrEqualTo(6), "The backup has the folders and the files");
        Assert.That(await CompareAsync(name, entries), Is.Empty);
    }

    [Test]
    [Category("Database")]
    public async Task AnEntryNotInTheDlistIsMissingAsync()
    {
        var (name, entries) = await BackupAsync();
        var dropped = entries.Single(x => x.Path.EndsWith("c.txt", StringComparison.Ordinal));
        Assert.That(await CompareAsync(name, entries.Where(x => x != dropped)), Is.EqualTo(new[] { Entry(TestEntryStatus.Missing, dropped.Path) }));
    }

    [Test]
    [Category("Database")]
    public async Task AnEntryOnlyInTheDlistIsExtraAsync()
    {
        var (name, entries) = await BackupAsync();
        var file = entries.Single(x => x.Path.EndsWith("a.txt", StringComparison.Ordinal));
        var extra = new FakeEntry(file, file.Path + ".extra");
        Assert.That(await CompareAsync(name, entries.Append(extra)), Is.EqualTo(new[] { Entry(TestEntryStatus.Extra, extra.Path) }));
    }

    [Test]
    [Category("Database")]
    public async Task AnEntryWithAnotherHashIsModifiedAsync()
    {
        var (name, entries) = await BackupAsync();
        var changed = entries.Single(x => x.Path.EndsWith("b.txt", StringComparison.Ordinal));
        var other = entries.Single(x => x.Path.EndsWith("a.txt", StringComparison.Ordinal)).Hash;
        Assert.That(await CompareAsync(name, entries, f => f == changed ? other : f.Hash), Is.EqualTo(new[] { Entry(TestEntryStatus.Modified, changed.Path) }));
    }

    [Test]
    [Category("Database")]
    public async Task MissingExtraAndModifiedAreAllReportedAsync()
    {
        var (name, entries) = await BackupAsync();
        var dropped = entries.Single(x => x.Path.EndsWith("c.txt", StringComparison.Ordinal));
        var changed = entries.Single(x => x.Path.EndsWith("b.txt", StringComparison.Ordinal));
        var file = entries.Single(x => x.Path.EndsWith("a.txt", StringComparison.Ordinal));
        var extra = new FakeEntry(file, file.Path + ".extra");

        var result = await CompareAsync(name, entries.Where(x => x != dropped).Append(extra), f => f == changed ? file.Hash : f.Hash);
        Assert.That(result, Is.EqualTo(new[] {
            Entry(TestEntryStatus.Missing, dropped.Path),
            Entry(TestEntryStatus.Modified, changed.Path),
            Entry(TestEntryStatus.Extra, extra.Path),
        }.OrderBy(x => x.Key).ToArray()));
    }

    // A path the dlist lists twice is matched by the database each time, as before the change
    [Test]
    [Category("Database")]
    public async Task APathListedTwiceIsNotExtraAsync()
    {
        var (name, entries) = await BackupAsync();
        var file = entries.Single(x => x.Path.EndsWith("a.txt", StringComparison.Ordinal));
        Assert.That(await CompareAsync(name, entries.Append(file)), Is.Empty);
    }

    /// <summary>
    /// A copy of a dlist entry under another path
    /// </summary>
    private sealed class FakeEntry(IFileEntry source, string path) : IFileEntry
    {
        public FilelistEntryType Type => source.Type;
        public string TypeString => source.TypeString;
        public string Path => path;
        public string? Hash => source.Hash;
        public long Size => source.Size;
        public DateTime Time => source.Time;
        public string? Metahash => source.Metahash;
        public string? Metablockhash => source.Metablockhash;
        public long Metasize => source.Metasize;
        public string? Blockhash => source.Blockhash;
        public long Blocksize => source.Blocksize;
        public IEnumerable<string>? BlocklistHashes => source.BlocklistHashes;
        public IEnumerable<string>? MetaBlocklistHashes => source.MetaBlocklistHashes;
    }
}
