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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup that is stopped before its first upload leaves a version in the local database that was
/// never uploaded. The purge removes it when it checks the remote files, which is after it has
/// selected the versions.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PurgeAfterAbortedBackupTests : BasicSetupHelper
{
    private string Url => "file://" + TARGETFOLDER;

    private Dictionary<string, string?> With(params (string Name, string Value)[] extra)
    {
        var options = TestOptions;
        foreach (var (name, value) in extra)
            options[name] = value;
        return options;
    }

    /// <summary>
    /// A source that never finishes listing its files, until the backup is aborted
    /// </summary>
    private sealed class EndlessSourceProvider : ISourceProviderModule
    {
        public static TaskCompletionSource Listing = new();

        public EndlessSourceProvider()
        {
            MountedPath = string.Empty;
        }

        public EndlessSourceProvider(string url, string mountPoint, Dictionary<string, string?> options)
        {
            MountedPath = mountPoint;
        }

        public string Key => "test-endless-listing";
        public string DisplayName => "Test endless listing provider";
        public string Description => "Test provider that never finishes listing";
        public IList<ICommandLineArgument> SupportedCommands => [];
        public string MountedPath { get; }
        public bool NeedsStoredMetadata => false;
        public bool NeedsCaseSensitiveFilters => false;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Listing.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public Task<ISourceProviderEntry?> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken)
            => Task.FromResult<ISourceProviderEntry?>(null);

        public void Dispose() { }
    }

    [SetUp]
    public async Task MakeAFinishedAndAnAbortedBackupAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(DATAFOLDER, "purge.txt"), "purge");
        using (var c = new Controller(Url, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.WriteAllText(Path.Combine(DATAFOLDER, "new.txt"), "new");
        Library.DynamicLoader.SourceProviderLoader.AddSourceProvider(new EndlessSourceProvider());
        EndlessSourceProvider.Listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var c = new Controller(Url, TestOptions, null))
        {
            var backup = Task.Run(async () => await c.BackupAsync([DATAFOLDER, "@/endless|test-endless-listing://source"]));
            await Task.WhenAny(EndlessSourceProvider.Listing.Task, backup).WaitAsync(TimeSpan.FromMinutes(1));
            await c.AbortAsync();
            Assert.CatchAsync(async () => await backup.WaitAsync(TimeSpan.FromMinutes(1)));
        }

        using (var c = new Controller(Url, TestOptions, null))
            Assert.That((await c.ListAsync()).Filesets.Count(), Is.EqualTo(2), "The aborted backup should have left a version in the database");
    }

    private async Task<string[]> FilesInLatestVersionAsync()
    {
        using var c = new Controller(Url, With(("version", "0")), null);
        return (await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path)).Where(x => x.Length > 0).ToArray();
    }

    [Test]
    [Category("Purge")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ThePurgeSkipsTheVersionThatWasNotFinished(bool dryrun)
    {
        using (var c = new Controller(Url, With(("dry-run", dryrun.ToString())), null))
        {
            var results = await c.PurgeFilesAsync([Path.Combine(DATAFOLDER, "purge.txt")], new FilterExpression());
            TestUtils.AssertResults(results);
            Assert.That(results.RemovedFileCount, Is.EqualTo(1));
            Assert.That(results.RewrittenFileLists, Is.EqualTo(1));
        }

        if (dryrun)
            return;

        Assert.That(await FilesInLatestVersionAsync(), Is.EquivalentTo(new[] { "keep.txt" }));

        // The next backup must go on as normal
        using (var c = new Controller(Url, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(await FilesInLatestVersionAsync(), Is.EquivalentTo(new[] { "keep.txt", "purge.txt", "new.txt" }));
    }

    [Test]
    [Category("Purge")]
    public async Task APurgeWithoutMatchingFilesChangesNothing()
    {
        using var c = new Controller(Url, TestOptions, null);
        var results = await c.PurgeFilesAsync([Path.Combine(DATAFOLDER, "missing.txt")], new FilterExpression());
        TestUtils.AssertResults(results);
        Assert.That(results.RewrittenFileLists, Is.EqualTo(0));
    }

    [Test]
    [Category("Purge")]
    public void SelectingOnlyTheVersionThatWasNotFinishedIsExplained()
    {
        using var c = new Controller(Url, With(("version", "0")), null);
        var ex = Assert.ThrowsAsync<UserInformationException>(async () => await c.PurgeFilesAsync([Path.Combine(DATAFOLDER, "purge.txt")], new FilterExpression()));
        Assert.That(ex!.HelpID, Is.EqualTo("NoFilesetFoundForTimeOrVersion"));
    }

    [Test]
    [Category("Purge")]
    public async Task TheVersionNumbersAreThoseOfTheList()
    {
        using var c = new Controller(Url, With(("version", "1")), null);
        var results = await c.PurgeFilesAsync([Path.Combine(DATAFOLDER, "purge.txt")], new FilterExpression());
        TestUtils.AssertResults(results);
        Assert.That(results.RemovedFileCount, Is.EqualTo(1));
    }
}
