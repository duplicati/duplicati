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
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that a recreate of the local database that was interrupted continues where it stopped (#6152)
/// </summary>
[TestFixture]
public class RecreateContinueTests : BasicSetupHelper
{
    private static readonly string TARGET = new DeterministicErrorBackend().ProtocolKey + "://";

    /// <summary>
    /// The remote files that were downloaded
    /// </summary>
    private readonly ConcurrentQueue<string> m_downloaded = new();

    private TimeSpan m_commitInterval;

    [SetUp]
    public void SetUpBackend()
    {
        BackendLoader.AddBackend(new DeterministicErrorBackend());
        // Other tests can leave this set
        DeterministicErrorBackend.ErrorGenerator = null;
        m_commitInterval = LocalRecreateProgress.CommitInterval;
        // Every file is kept, so that the tests can tell exactly which are read again
        LocalRecreateProgress.CommitInterval = TimeSpan.Zero;
    }

    [TearDown]
    public void TearDownBackend()
    {
        LocalRecreateProgress.CommitInterval = m_commitInterval;
        DeterministicErrorBackend.ErrorGenerator = null;
    }

    private string WorkFile => LocalRecreateProgress.GetPath(DBFILE);

    private Dictionary<string, string?> Options
    {
        get
        {
            var options = TestOptions;
            options["number-of-retries"] = "0";
            options["dblock-size"] = "200kb";
            // A file of more than 320 bytes / 32 bytes = 10 blocks has more than one blocklist
            options["blocksize"] = "1kb";
            return options;
        }
    }

    /// <summary>
    /// Makes three versions with files that need blocklists, and deletes the local database
    /// </summary>
    /// <returns>The contents of a database that was recreated without an interruption</returns>
    private async Task<string> MakeBackupsAsync(bool removeIndexFiles = false, Dictionary<string, string?>? options = null)
    {
        var rnd = new Random(42);
        for (var version = 0; version < 3; version++)
        {
            // Remote file names have a resolution of one second
            if (version > 0)
                await Task.Delay(1500);

            for (var i = 0; i < 3; i++)
            {
                var data = new byte[150_000 + version * 1000];
                rnd.NextBytes(data);
                File.WriteAllBytes(Path.Combine(DATAFOLDER, $"large-{version}-{i}"), data);
                File.WriteAllText(Path.Combine(DATAFOLDER, $"small-{version}-{i}"), $"small {version} {i}");
            }
            // The blocks of this one are no longer used after the next version
            File.WriteAllText(Path.Combine(DATAFOLDER, "changes"), new string((char)('a' + version), 5000));

            using var c = new Controller(TARGET + TARGETFOLDER, options ?? Options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }

        using (var c = new Controller(TARGET + TARGETFOLDER, new Dictionary<string, string?>(options ?? Options) { ["version"] = "0", ["version-name"] = "kept" }, null))
            await c.SetVersionLabelAsync();

        if (removeIndexFiles)
            foreach (var file in Directory.GetFiles(TARGETFOLDER, "*.dindex.*"))
                File.Delete(file);

        File.Delete(DBFILE);
        await RepairAsync(options);
        var expected = await DumpAsync();
        File.Delete(DBFILE);
        return expected;
    }

    /// <summary>
    /// Runs the repair, and records what it downloads
    /// </summary>
    /// <param name="failAfter">The number of files to download before the destination fails</param>
    private async Task RepairAsync(Dictionary<string, string?>? options = null, int failAfter = int.MaxValue)
    {
        m_downloaded.Clear();
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (action != DeterministicErrorBackend.BackendAction.GetBefore)
                return false;
            if (m_downloaded.Count >= failAfter)
                return true;
            m_downloaded.Enqueue(name);
            return false;
        };

        try
        {
            using var c = new Controller(TARGET + TARGETFOLDER, options ?? Options, null);
            await c.RepairAsync();
        }
        finally
        {
            DeterministicErrorBackend.ErrorGenerator = null;
        }
    }

    /// <summary>
    /// Gets the contents of the local database, without the IDs, which depend on the order the files are read in
    /// </summary>
    private async Task<string> DumpAsync()
    {
        await using var connection = await SQLiteLoader.LoadConnectionAsync(DBFILE);
        await using var cmd = connection.CreateCommand();
        var result = new List<string>();
        foreach (var query in new[]
        {
            @"SELECT ""name"" FROM ""sqlite_master"" WHERE ""type"" = 'table'",
            @"SELECT ""Name"", ""Type"", ""Size"", ""Hash"", ""State"" FROM ""Remotevolume""",
            @"SELECT ""V"".""Name"", ""F"".""Timestamp"", ""F"".""IsFullBackup"", ""F"".""Label"" FROM ""Fileset"" ""F"" INNER JOIN ""Remotevolume"" ""V"" ON ""V"".""ID"" = ""F"".""VolumeID""",
            @"SELECT ""S"".""Timestamp"", ""F"".""Path"", ""E"".""Lastmodified"", ""B"".""FullHash"", ""B"".""Length"", ""M"".""FullHash"" FROM ""FilesetEntry"" ""E"" INNER JOIN ""Fileset"" ""S"" ON ""S"".""ID"" = ""E"".""FilesetID"" INNER JOIN ""File"" ""F"" ON ""F"".""ID"" = ""E"".""FileID"" LEFT JOIN ""Blockset"" ""B"" ON ""B"".""ID"" = ""F"".""BlocksetID"" LEFT JOIN ""Metadataset"" ""D"" ON ""D"".""ID"" = ""F"".""MetadataID"" LEFT JOIN ""Blockset"" ""M"" ON ""M"".""ID"" = ""D"".""BlocksetID""",
            @"SELECT ""B"".""Hash"", ""B"".""Size"", ""V"".""Name"" FROM ""Block"" ""B"" LEFT JOIN ""Remotevolume"" ""V"" ON ""V"".""ID"" = ""B"".""VolumeID""",
            @"SELECT ""S"".""FullHash"", ""E"".""Index"", ""B"".""Hash"" FROM ""BlocksetEntry"" ""E"" INNER JOIN ""Blockset"" ""S"" ON ""S"".""ID"" = ""E"".""BlocksetID"" INNER JOIN ""Block"" ""B"" ON ""B"".""ID"" = ""E"".""BlockID""",
            @"SELECT ""S"".""FullHash"", ""L"".""Index"", ""L"".""Hash"" FROM ""BlocklistHash"" ""L"" INNER JOIN ""Blockset"" ""S"" ON ""S"".""ID"" = ""L"".""BlocksetID""",
            @"SELECT ""D"".""Hash"", ""D"".""Size"", ""V"".""Name"" FROM ""DeletedBlock"" ""D"" LEFT JOIN ""Remotevolume"" ""V"" ON ""V"".""ID"" = ""D"".""VolumeID""",
            @"SELECT ""B"".""Hash"", ""V"".""Name"" FROM ""DuplicateBlock"" ""D"" INNER JOIN ""Block"" ""B"" ON ""B"".""ID"" = ""D"".""BlockID"" INNER JOIN ""Remotevolume"" ""V"" ON ""V"".""ID"" = ""D"".""VolumeID""",
            @"SELECT ""I"".""Name"", ""V"".""Name"" FROM ""IndexBlockLink"" ""L"" INNER JOIN ""Remotevolume"" ""I"" ON ""I"".""ID"" = ""L"".""IndexVolumeID"" INNER JOIN ""Remotevolume"" ""V"" ON ""V"".""ID"" = ""L"".""BlockVolumeID""",
            @"SELECT ""Key"" FROM ""Configuration""",
        })
        {
            var rows = new List<string>();
            cmd.CommandText = query;
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                rows.Add(string.Join("|", Enumerable.Range(0, rd.FieldCount).Select(x => rd.IsDBNull(x) ? "NULL" : rd.GetValue(x).ToString())));
            result.Add($"-- {query}");
            result.AddRange(rows.Order(StringComparer.Ordinal));
        }

        return string.Join("\n", result);
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateContinuesWhereTheDestinationFailedAsync([Values] bool removeIndexFiles)
    {
        var expected = await MakeBackupsAsync(removeIndexFiles);
        var all = m_downloaded.ToArray();
        Assert.That(all.Any(x => x.Contains(".dblock.")), Is.EqualTo(removeIndexFiles));

        // The destination fails after each number of files in turn, so in every phase of the recreate
        var read = new List<string>();
        var runs = 0;
        while (true)
        {
            Assert.That(++runs, Is.LessThan(all.Length + 2), "The recreate does not get any further");
            Exception? error = null;
            try
            {
                await RepairAsync(failAfter: 2);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            read.AddRange(m_downloaded);
            if (error == null)
                break;

            Assert.That(File.Exists(DBFILE), Is.False, "An incomplete database was put in place");
            Assert.That(File.Exists(WorkFile), Is.True, "The progress was not kept");
        }

        Assert.That(File.Exists(WorkFile), Is.False);
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
        Assert.That(runs, Is.GreaterThan(3));
        Assert.That(read.Distinct(), Is.EquivalentTo(all));
        // At most the file that was read ahead when the destination failed is read twice
        Assert.That(read, Has.Count.LessThanOrEqualTo(all.Length + runs));

        // The database can be used
        File.WriteAllText(Path.Combine(DATAFOLDER, "new"), "new");
        using (var c = new Controller(TARGET + TARGETFOLDER, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        using (var c = new Controller(TARGET + TARGETFOLDER, new Dictionary<string, string?>(Options) { ["restore-path"] = RESTOREFOLDER }, null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore after the recreate");
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateContinuesWhereItWasStoppedAsync([Values("filelist", "indexlist", "blocklist")] string phase)
    {
        var expected = await MakeBackupsAsync(removeIndexFiles: phase == "blocklist");
        var all = m_downloaded.ToArray();

        m_downloaded.Clear();
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (action == DeterministicErrorBackend.BackendAction.GetBefore)
                m_downloaded.Enqueue(name);
            return false;
        };
        using (var c = new Controller(TARGET + TARGETFOLDER, Options, null))
        {
            var stopped = 0;
            using (Library.Logging.Log.StartScope(e =>
            {
                var message = e.FormattedMessage;
                if ((message.Contains($"Processing {phase} volume 2 of") || message.Contains($"processing {phase} volume 2 of")) && Interlocked.Exchange(ref stopped, 1) == 0)
                    c.StopAsync().GetAwaiter().GetResult();
            }))
            {
                var ex = Assert.ThrowsAsync<UserInformationException>(() => c.RepairAsync());
                Assert.That(ex!.HelpID, Is.EqualTo("RecreateStopped"));
                Assert.That(ex.Message, Does.Contain("continue"));
            }
        }
        Assert.That(File.Exists(DBFILE), Is.False);
        var first = m_downloaded.ToArray();

        // The block size is not in the options, so it has to come from what was kept
        var options = Options;
        options.Remove("blocksize");
        options.Remove("dblock-size");
        await RepairAsync(options);
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
        Assert.That(m_downloaded.Intersect(first).Count(), Is.LessThanOrEqualTo(2), "Files that were processed are read again");
        Assert.That(m_downloaded.Union(first), Is.EquivalentTo(all));
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateStartsOverWhenTheDestinationHasChangedAsync()
    {
        await MakeBackupsAsync();
        Assert.CatchAsync(() => RepairAsync(failAfter: 2));
        Assert.That(File.Exists(WorkFile), Is.True);

        var removed = Directory.GetFiles(TARGETFOLDER, "*.dlist.*").Order().First();
        File.Delete(removed);
        await RepairAsync();

        Assert.That(m_downloaded.Count(x => x.Contains(".dlist.")), Is.EqualTo(2), "The filelists should be read again");
        Assert.That(File.Exists(WorkFile), Is.False);
        using var c = new Controller(TARGET + TARGETFOLDER, Options, null);
        Assert.That((await c.ListAsync()).Filesets.Count(), Is.EqualTo(2));
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateStartsOverWhenTheDatabaseIsDeletedOrTheProgressIsDamagedAsync([Values] bool damaged)
    {
        var expected = await MakeBackupsAsync();
        var all = m_downloaded.Count;
        Assert.CatchAsync(() => RepairAsync(failAfter: 3));
        Assert.That(File.Exists(WorkFile), Is.True);

        if (damaged)
            File.WriteAllText(WorkFile, new string('x', 10000));
        else
        {
            await LocalJobLog.DeleteDatabaseKeepingLogAsync(DBFILE, CancellationToken.None);
            Assert.That(File.Exists(WorkFile), Is.False);
        }

        await RepairAsync();
        Assert.That(m_downloaded, Has.Count.EqualTo(all));
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task ABackupDoesNotStartWithAnEmptyDatabaseAsync()
    {
        var expected = await MakeBackupsAsync();
        var remote = Directory.GetFiles(TARGETFOLDER);
        Assert.CatchAsync(() => RepairAsync(failAfter: 4));
        var first = m_downloaded.ToArray();

        // Without the check of the destination, nothing else would stop it
        var options = Options;
        options["no-backend-verification"] = "true";
        using (var c = new Controller(TARGET + TARGETFOLDER, options, null))
        {
            var ex = Assert.ThrowsAsync<UserInformationException>(() => c.BackupAsync([DATAFOLDER]));
            Assert.That(ex!.HelpID, Is.EqualTo("DatabaseRepairInProgress"));
        }
        Assert.That(Directory.GetFiles(TARGETFOLDER), Is.EquivalentTo(remote));
        Assert.That(File.Exists(DBFILE), Is.False);

        await RepairAsync();
        Assert.That(m_downloaded.Intersect(first).Count(), Is.LessThanOrEqualTo(1), "The progress was lost");
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task AWrongPassphraseLeavesNothingBehindAsync()
    {
        var expected = await MakeBackupsAsync();
        var wrong = Options;
        wrong["passphrase"] = "wrong";

        Assert.CatchAsync(() => RepairAsync(wrong));
        Assert.That(File.Exists(DBFILE), Is.False);
        Assert.That(File.Exists(WorkFile), Is.False);

        // A wrong passphrase when continuing does not lose the progress
        Assert.CatchAsync(() => RepairAsync(failAfter: 3));
        Assert.CatchAsync(() => RepairAsync(wrong));
        Assert.That(File.Exists(WorkFile), Is.True);

        await RepairAsync();
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task ADamagedIndexFileIsTriedAgainAsync()
    {
        await MakeBackupsAsync();
        // The first index file cannot be decrypted, which does not end the recreate
        var damaged = Directory.GetFiles(TARGETFOLDER, "*.dindex.*").Order().First();
        var bytes = File.ReadAllBytes(damaged);
        bytes[bytes.Length / 2] ^= 0xff;
        File.WriteAllBytes(damaged, bytes);
        var options = Options;
        options.Remove("unittest-mode");

        await RepairAsync(options);
        var expected = await DumpAsync();
        File.Delete(DBFILE);

        for (var i = 0; ; i++)
        {
            Assert.That(i, Is.LessThan(50));
            try
            {
                await RepairAsync(options, failAfter: 4);
                break;
            }
            catch (Exception)
            {
                Assert.That(File.Exists(WorkFile), Is.True);
            }
        }

        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task ADatabaseWithMissingBlocksIsPutInPlaceAsync()
    {
        await MakeBackupsAsync(removeIndexFiles: true);
        File.Delete(Directory.GetFiles(TARGETFOLDER, "*.dblock.*").Order().First());

        var ex = Assert.CatchAsync(() => RepairAsync());
        Assert.That(ex, Is.InstanceOf<UserInformationException>());
        Assert.That(((UserInformationException)ex!).HelpID, Is.EqualTo("DatabaseIsBrokenConsiderPurge"));

        // It is needed to list and purge the broken files
        Assert.That(File.Exists(DBFILE), Is.True);
        Assert.That(File.Exists(WorkFile), Is.False);
        using var c = new Controller(TARGET + TARGETFOLDER, Options, null);
        Assert.That((await c.ListBrokenFilesAsync(null)).BrokenFiles, Is.Not.Empty);
    }

    [Test]
    [Category("Targeted")]
    public async Task AnEmptyDestinationRemovesTheProgressAsync()
    {
        await MakeBackupsAsync();
        Assert.CatchAsync(() => RepairAsync(failAfter: 2));
        Assert.That(File.Exists(WorkFile), Is.True);

        // The backup is started from the beginning, with a destination that was emptied
        foreach (var file in Directory.GetFiles(TARGETFOLDER))
            File.Delete(file);

        var ex = Assert.CatchAsync(() => RepairAsync());
        Assert.That(ex, Is.InstanceOf<UserInformationException>());
        Assert.That(((UserInformationException)ex!).HelpID, Is.EqualTo("EmptyRemoteLocation"));
        Assert.That(File.Exists(WorkFile), Is.False, "The progress would stop the backup from starting");

        using var c = new Controller(TARGET + TARGETFOLDER, Options, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateStartsOverWithAnotherVersionOfTheProgramAsync()
    {
        var expected = await MakeBackupsAsync();
        var all = m_downloaded.Count;
        Assert.CatchAsync(() => RepairAsync(failAfter: 3));
        Assert.That(File.Exists(WorkFile), Is.True);

        await using (var connection = await SQLiteLoader.LoadConnectionAsync(WorkFile))
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = @"UPDATE ""RecreateProgress-State"" SET ""Value"" = '0.0.0.1' WHERE ""Name"" = 'program-version'";
            Assert.That(await cmd.ExecuteNonQueryAsync(), Is.EqualTo(1));
        }

        await RepairAsync();
        Assert.That(m_downloaded, Has.Count.EqualTo(all), "Every file should be read again");
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFailureWhileTheMetadataIsReadContinuesAsync()
    {
        var options = Options;
        options["store-metadata-content-in-database"] = "true";
        var expected = await MakeBackupsAsync(options: options);
        var all = m_downloaded.ToArray();
        var blocks = Array.FindIndex(all, x => x.Contains(".dblock."));
        Assert.That(blocks, Is.GreaterThan(0), "The metadata is in the data files");

        for (var i = 0; ; i++)
        {
            Assert.That(i, Is.LessThan(all.Length));
            try
            {
                await RepairAsync(options, failAfter: i == 0 ? blocks : i);
                break;
            }
            catch (Exception)
            {
                Assert.That(File.Exists(DBFILE), Is.False);
            }
        }

        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    /// <summary>
    /// Copies the database that is being recreated, as it would be found after a crash
    /// </summary>
    /// <param name="folder">The folder to copy it to</param>
    private void CopyWorkFiles(string folder)
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(WorkFile)!, Path.GetFileName(WorkFile) + "*").Where(x => !x.EndsWith("-shm")))
        {
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = File.Create(Path.Combine(folder, Path.GetFileName(file)));
            source.CopyTo(target);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ACrashBetweenTwoFilelistsDoesNotDuplicateAVersionAsync()
    {
        LocalRecreateProgress.CommitInterval = TimeSpan.FromHours(1);
        var expected = await MakeBackupsAsync();

        // Take a copy when the last filelist is requested, which is after the first one was stored
        var crashed = Path.Combine(BASEFOLDER, "crashed-recreate");
        Directory.CreateDirectory(crashed);
        try
        {
            var filelists = 0;
            DeterministicErrorBackend.ErrorGenerator = (action, name) =>
            {
                if (action == DeterministicErrorBackend.BackendAction.GetBefore && name.Contains(".dlist.") && Interlocked.Increment(ref filelists) == 3)
                    CopyWorkFiles(crashed);
                return false;
            };
            using (var c = new Controller(TARGET + TARGETFOLDER, Options, null))
                await c.RepairAsync();
            Assert.That(Directory.GetFiles(crashed), Is.Not.Empty);

            File.Delete(DBFILE);
            foreach (var file in Directory.GetFiles(crashed))
                File.Move(file, Path.Combine(Path.GetDirectoryName(WorkFile)!, Path.GetFileName(file)));
        }
        finally
        {
            Directory.Delete(crashed, true);
        }

        await RepairAsync();
        Assert.That(await DumpAsync(), Is.EqualTo(expected));
    }

    [Test]
    [Category("Targeted")]
    public async Task ARecreateWithoutProgressCommitsEachFilelistAsync()
    {
        await MakeBackupsAsync();

        // Another connection sees what is committed. The last filelist is requested after the first one was stored.
        var filelists = 0;
        var committed = -1L;
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (action == DeterministicErrorBackend.BackendAction.GetBefore && name.Contains(".dlist.") && Interlocked.Increment(ref filelists) == 3)
            {
                using var connection = SQLiteLoader.LoadConnectionAsync(DBFILE).GetAwaiter().GetResult();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = @"SELECT COUNT(*) FROM ""Fileset""";
                committed = (long)cmd.ExecuteScalar()!;
            }
            return false;
        };

        // A recreate with a filter cannot be continued, so it keeps no progress
        using (var c = new Controller(TARGET + TARGETFOLDER, Options, null))
            await c.RepairAsync(new Library.Utility.FilterExpression("*", true));

        Assert.That(File.Exists(WorkFile), Is.False);
        Assert.That(committed, Is.GreaterThanOrEqualTo(1), "All the filelists were in one transaction");
    }
}
