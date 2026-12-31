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
using CoCoL;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation.Backup;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A source can list a name twice, as a folder that changes while it is read can. A symbolic
/// link that is stored is not passed on like the other entries, so it was not checked, and
/// the second one stopped the backup when it was added to the database again.
/// </summary>
public class DuplicateListedPathTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "duplicate-listed") + Path.DirectorySeparatorChar;

    private sealed class Entry(string path, bool isFolder, bool isRoot, string? symlinkTarget, params ISourceProviderEntry[] children) : ISourceProviderEntry
    {
        public bool IsFolder => isFolder;
        public bool IsMetaEntry => false;
        public bool IsRootEntry => isRoot;
        public DateTime CreatedUtc => new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public DateTime LastModificationUtc => new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public string Path => path;
        public long Size => isFolder ? 0 : 1;
        public bool IsSymlink => symlinkTarget != null;
        public string? SymlinkTarget => symlinkTarget;
        public FileAttributes Attributes => isFolder ? FileAttributes.Directory : FileAttributes.Normal;
        public bool IsSpecialFile => false;
        public bool IsCharacterDevice => false;
        public bool IsAlternateStream => false;
        public string? HardlinkTargetId => null;

        public Task<Stream> OpenRead(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream([1]));

        public Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
            => Task.FromResult(new Dictionary<string, string?>());

        public Task<bool> FileExists(string filename, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var c in children)
                yield return c;
        }
    }

    private sealed class Provider(params ISourceProviderEntry[] children) : ISourceProvider
    {
        public string MountedPath => Root;
        public bool NeedsStoredMetadata => false;
        public bool NeedsCaseSensitiveFilters => false;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task TestAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new Entry(Root, true, true, null, children);
        }

        public Task<ISourceProviderEntry?> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken)
            => Task.FromResult<ISourceProviderEntry?>(null);

        public void Dispose() { }
    }

    private sealed class LogSink : ILogDestination
    {
        public List<LogEntry> Entries { get; } = [];
        public void WriteMessage(LogEntry entry) => Entries.Add(entry);
    }

    private static ISourceProviderEntry File(string name) => new Entry(Root + name, false, false, null);
    private static ISourceProviderEntry Link(string name) => new Entry(Root + name, false, false, "target");

    /// <summary>
    /// Lists the source and returns the paths that are passed on to the backup
    /// </summary>
    private static async Task<List<string>> ListAsync(Options.SymlinkStrategy symlinkPolicy, params ISourceProviderEntry[] children)
    {
        using var provider = new Provider(children);
        var channels = new Channels();
        using var taskControl = new Library.Main.Operation.Common.TaskControl();

        var listing = FileEnumerationProcess.RunAsync(
            channels, provider, null, default, new Library.Utility.FilterExpression(),
            symlinkPolicy, Options.HardlinkStrategy.All, false, false, null, null, null,
            new HashSet<string>(), null, null, taskControl, null, CancellationToken.None);

        var paths = new List<string>();
        var output = channels.SourcePaths.AsRead();
        try
        {
            while (true)
                paths.AddRange((await output.ReadAsync()).Select(x => x.Path));
        }
        catch (RetiredException)
        {
            // The output is retired when the listing ends
        }

        await listing;
        return paths;
    }

    [Test]
    [Category("Targeted")]
    public async Task AStoredSymlinkThatIsListedTwiceIsPassedOnOnceAsync()
    {
        var paths = await ListAsync(Options.SymlinkStrategy.Store, Link("link"), File("a"), Link("link"), Link("other"));

        Assert.That(paths.Count(x => x == Root + "link"), Is.EqualTo(1));
        Assert.That(paths, Is.EquivalentTo(new[] { Root, Root + "link", Root + "a", Root + "other" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileThatIsListedTwiceIsPassedOnOnceAsync()
    {
        var paths = await ListAsync(Options.SymlinkStrategy.Store, File("a"), File("a"), File("b"));

        Assert.That(paths, Is.EquivalentTo(new[] { Root, Root + "a", Root + "b" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFollowedSymlinkThatIsListedTwiceIsPassedOnOnceAsync()
    {
        var paths = await ListAsync(Options.SymlinkStrategy.Follow, Link("link"), Link("link"));

        Assert.That(paths, Is.EquivalentTo(new[] { Root, Root + "link" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task NamesThatAreNotValidUtf8AndListedWithTheSamePathAreNotDuplicatesAsync()
    {
        // Two names that differ only in their bad bytes are listed with the same path,
        // so each is reported as a name that cannot be backed up, not as a duplicate
        var sink = new LogSink();
        using var isolatingScope = Log.StartIsolatingScope(true);
        using var scope = Log.StartScope(sink, LogMessageType.Warning);

        var path = Root + "caf\uFFFD";
        var paths = await ListAsync(Options.SymlinkStrategy.Store,
            new Library.Snapshots.UndecodableNameEntry(path, false),
            new Library.Snapshots.UndecodableNameEntry(path, false),
            File("a"));

        Assert.That(paths, Is.EquivalentTo(new[] { Root, Root + "a" }));
        Assert.That(sink.Entries.Select(x => x.Id), Is.EqualTo(new[] { "UndecodableName", "UndecodableName" }),
            string.Join("; ", sink.Entries.Select(x => $"{x.Id}: {x.Message}")));
    }
}
