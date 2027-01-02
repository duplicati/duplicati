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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// When the filelist of a backup was not uploaded and no synthetic filelist takes its place, the files
/// that only this backup listed were left in the database. The next backup worked, but a purge stopped
/// with "Unable to start the purge process as there are 1 orphan file(s)", see issue #5078.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PurgeAfterInterruptedBackupTests : BasicSetupHelper
{
    private string m_target = null!;

    [SetUp]
    public void UseTheErrorBackend()
    {
        // Other tests can leave theirs behind
        DeterministicErrorBackend.ErrorGenerator = null;
        Library.DynamicLoader.BackendLoader.AddBackend(new DeterministicErrorBackend());
        m_target = new DeterministicErrorBackend().ProtocolKey + "://" + TARGETFOLDER;
    }

    [TearDown]
    public void StopFailing()
        => DeterministicErrorBackend.ErrorGenerator = null;

    private Controller CreateController()
        => new(m_target, TestOptions.Expand(new { disable_synthetic_filelist = true, number_of_retries = 0 }), null);

    private Controller CreateDryRunController()
        => new(m_target, TestOptions.Expand(new { disable_synthetic_filelist = true, number_of_retries = 0, dry_run = true }), null);

    private void WriteFile(string name, string contents)
        => File.WriteAllText(Path.Combine(DATAFOLDER, name), contents);

    private async Task BackupAsync()
    {
        using var c = CreateController();
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task<long> ExecuteAsync(string sql)
    {
        using var db = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private Task<long> CountOrphansAsync()
        => ExecuteAsync(@"SELECT COUNT(*) FROM ""FileLookup"" WHERE ""ID"" NOT IN (SELECT ""FileID"" FROM ""FilesetEntry"")");

    /// <summary>
    /// Adds what earlier versions left behind: a file that no fileset lists
    /// </summary>
    private async Task AddLeftBehindFileAsync()
    {
        await ExecuteAsync(@"
            INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
            SELECT ""PrefixID"", 'left-behind.txt', ""BlocksetID"", ""MetadataID"" FROM ""FileLookup"" WHERE ""Path"" = 'changed.txt'");
        Assert.That(await CountOrphansAsync(), Is.EqualTo(1));
    }

    private async Task PurgeAsync()
    {
        using (var c = CreateController())
        {
            var res = await c.PurgeFilesAsync(null, new FilterExpression("*purged.txt"));
            TestUtils.AssertResults(res);
            Assert.That(res.RemovedFileCount, Is.GreaterThan(0));
        }

        using (var c = CreateController())
        {
            var names = (await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)).ToArray();
            Assert.That(names, Has.No.Member("purged.txt").And.Member("changed.txt"));
        }
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeRunsAfterTheFilelistOfABackupWasNotUploaded()
    {
        WriteFile("purged.txt", "purged");
        WriteFile("changed.txt", "1");
        await BackupAsync();

        // Only the interrupted backup has this version of the file
        WriteFile("changed.txt", "22");
        DeterministicErrorBackend.ErrorGenerator = (action, name) => action.IsPutOperation && name.Contains(".dlist.");
        using (var c = CreateController())
            Assert.CatchAsync(() => c.BackupAsync([DATAFOLDER]));
        DeterministicErrorBackend.ErrorGenerator = null;

        WriteFile("changed.txt", "333");
        await BackupAsync();
        Assert.That(await CountOrphansAsync(), Is.Zero);

        await PurgeAsync();
        await BackupAsync();
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeRunsWhenAnEarlierVersionLeftFilesInTheDatabase()
    {
        WriteFile("purged.txt", "purged");
        WriteFile("changed.txt", "1");
        await BackupAsync();

        await AddLeftBehindFileAsync();

        await PurgeAsync();
        Assert.That(await CountOrphansAsync(), Is.Zero);
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeRemovesLeftBehindFilesWhenTheOldestVersionIsNotChanged()
    {
        WriteFile("changed.txt", "1");
        await BackupAsync();
        WriteFile("purged.txt", "purged");
        await BackupAsync();
        await AddLeftBehindFileAsync();

        // The purge rolls back what it did for a version that it does not change, and the oldest is first
        await PurgeAsync();
        Assert.That(await CountOrphansAsync(), Is.Zero);
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeRemovesLeftBehindFilesWhenNoVersionIsChanged()
    {
        WriteFile("changed.txt", "1");
        await BackupAsync();
        await AddLeftBehindFileAsync();

        using (var c = CreateController())
        {
            var res = await c.PurgeFilesAsync(null, new FilterExpression("*no-such-file.txt"));
            TestUtils.AssertResults(res);
            Assert.That(res.RemovedFileCount, Is.Zero);
        }

        Assert.That(await CountOrphansAsync(), Is.Zero);
    }

    [Test]
    [Category("Purge")]
    public async Task ADryRunPurgeKeepsTheLeftBehindFiles()
    {
        WriteFile("purged.txt", "purged");
        WriteFile("changed.txt", "1");
        await BackupAsync();
        await AddLeftBehindFileAsync();

        // One run that would change the version, and one that would not
        foreach (var filter in new[] { "*purged.txt", "*no-such-file.txt" })
        {
            using (var c = CreateDryRunController())
                await c.PurgeFilesAsync(null, new FilterExpression(filter));

            Assert.That(await CountOrphansAsync(), Is.EqualTo(1), $"after a dry-run purge of {filter}");
        }

        using (var c = CreateController())
        {
            var names = (await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)).ToArray();
            Assert.That(names, Has.Member("purged.txt"));
        }
    }
}
