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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A file destination on a network share that stops answering must fail within the configured
/// timeouts, so a verification does not hang. Before, the folder check, the reading of the folder
/// and the opening of a file were outside the timeouts. Issue #1442.
/// </summary>
[TestFixture]
[Category("Backend")]
[NonParallelizable]
public class FileBackendStalledShareTests
{
    /// <summary>
    /// How long a test waits before it calls the operation hung
    /// </summary>
    private static readonly TimeSpan HangLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Released when a test ends, so the calls that were left waiting can finish
    /// </summary>
    private static readonly ManualResetEventSlim Release = new(false);

    /// <summary>
    /// The file system of the operating system, except that the named calls wait as on a share
    /// that stops answering
    /// </summary>
    public class StalledIO : DispatchProxy
    {
        public HashSet<string> Stalled = new();

        public static ISystemIO Create(params string[] stalled)
        {
            var proxy = Create<ISystemIO, StalledIO>();
            ((StalledIO)(object)proxy).Stalled = new HashSet<string>(stalled);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (Stalled.Contains(name))
                Release.Wait();

            var result = targetMethod.Invoke(SystemIO.IO_OS, args);

            // The folder is read while it is enumerated, so the wait goes there
            if (name == nameof(ISystemIO.EnumerateFileEntries) && Stalled.Contains("ReadingTheFolder"))
                return StallWhileReading((IEnumerable<IFileEntry>)result!);

            // The share answers for the first entries and then stops
            if (name == nameof(ISystemIO.EnumerateFileEntries) && Stalled.Contains("ReadingTheFolderLater"))
                return StallAfter((IEnumerable<IFileEntry>)result!, Library.Backend.File.LIST_CHUNK_SIZE + 1);

            return result;
        }

        private static IEnumerable<IFileEntry> StallWhileReading(IEnumerable<IFileEntry> entries)
        {
            Release.Wait();
            foreach (var entry in entries)
                yield return entry;
        }

        private static IEnumerable<IFileEntry> StallAfter(IEnumerable<IFileEntry> entries, int count)
        {
            foreach (var entry in entries)
            {
                if (count-- == 0)
                    Release.Wait();
                yield return entry;
            }
        }
    }

    private string m_folder = "";

    [SetUp]
    public void SetUp()
    {
        Release.Reset();
        m_folder = Path.Combine(Path.GetTempPath(), "dup-stalled-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(m_folder, "sub"));
        System.IO.File.WriteAllText(Path.Combine(m_folder, "a.zip"), "contents");
        System.IO.File.WriteAllText(Path.Combine(m_folder, "sub", "b.zip"), "contents");
    }

    [TearDown]
    public void TearDown()
    {
        Release.Set();
        try { Directory.Delete(m_folder, true); } catch { }
    }

    private Library.Backend.File CreateBackend(ISystemIO io)
        => new("file://" + m_folder, new Dictionary<string, string?>
        {
            ["list-timeout"] = "1s",
            ["read-write-timeout"] = "1s",
        }, io);

    private static async Task<Exception?> RunAsync(Func<Task> operation)
    {
        var run = Task.Run(operation);
        var finished = await Task.WhenAny(run, Task.Delay(HangLimit)).ConfigureAwait(false);
        Assert.That(finished, Is.SameAs(run), "The operation hung instead of timing out");
        try
        {
            await run.ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Test]
    [TestCase(nameof(ISystemIO.DirectoryExists))]
    [TestCase("ReadingTheFolder")]
    public async Task AListOfAShareThatStopsAnsweringTimesOut(string stalled)
    {
        using var backend = CreateBackend(StalledIO.Create(stalled));

        var ex = await RunAsync(async () => await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false)).ConfigureAwait(false);

        Assert.That(ex, Is.InstanceOf<TimeoutException>());
    }

    [Test]
    [TestCase(nameof(ISystemIO.DirectoryExists))]
    [TestCase("ReadingTheFolder")]
    public async Task AListOfASubfolderOfAShareThatStopsAnsweringTimesOut(string stalled)
    {
        using var backend = CreateBackend(StalledIO.Create(stalled));

        var ex = await RunAsync(async () => await backend.ListAsync("sub", CancellationToken.None).ToListAsync().ConfigureAwait(false)).ConfigureAwait(false);

        Assert.That(ex, Is.InstanceOf<TimeoutException>());
    }

    [Test]
    [TestCase(nameof(ISystemIO.DirectoryExists))]
    [TestCase(nameof(ISystemIO.FileOpenRead))]
    public async Task ADownloadFromAShareThatStopsAnsweringTimesOut(string stalled)
    {
        using var backend = CreateBackend(StalledIO.Create(stalled));
        using var target = new MemoryStream();

        var ex = await RunAsync(() => backend.GetAsync("a.zip", target, CancellationToken.None)).ConfigureAwait(false);

        Assert.That(ex, Is.InstanceOf<TimeoutException>());
    }

    [Test]
    public async Task AShareThatAnswersIsListedAndRead()
    {
        using var backend = CreateBackend(StalledIO.Create());
        using var target = new MemoryStream();

        var root = await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
        var sub = await backend.ListAsync("sub", CancellationToken.None).ToListAsync().ConfigureAwait(false);
        await backend.GetAsync("a.zip", target, CancellationToken.None).ConfigureAwait(false);

        Assert.That(root.Select(x => x.Name), Is.EquivalentTo(new[] { "a.zip", "sub" }));
        Assert.That(sub.Select(x => x.Name), Is.EqualTo(new[] { "b.zip" }));
        Assert.That(System.Text.Encoding.UTF8.GetString(target.ToArray()), Is.EqualTo("contents"));
    }

    private void CreateManyFiles(int count)
    {
        for (var i = 0; i < count; i++)
            System.IO.File.WriteAllText(Path.Combine(m_folder, $"many-{i}.zip"), "");
    }

    [Test]
    public async Task AFolderLargerThanAChunkIsListedCompletely()
    {
        var count = Library.Backend.File.LIST_CHUNK_SIZE * 2 + 5;
        CreateManyFiles(count);
        using var backend = CreateBackend(StalledIO.Create());

        var names = await backend.ListAsync(CancellationToken.None).Select(x => x.Name).ToListAsync().ConfigureAwait(false);

        // The two entries from the setup are listed as well
        Assert.That(names, Has.Count.EqualTo(count + 2));
        Assert.That(names, Is.Unique);
    }

    [Test]
    public async Task EntriesAreReturnedBeforeTheWholeFolderIsRead()
    {
        CreateManyFiles(Library.Backend.File.LIST_CHUNK_SIZE * 2);
        using var backend = CreateBackend(StalledIO.Create("ReadingTheFolderLater"));

        var received = 0;
        var ex = await RunAsync(async () =>
        {
            await foreach (var _ in backend.ListAsync(CancellationToken.None).ConfigureAwait(false))
                received++;
        }).ConfigureAwait(false);

        // The share stops in the second chunk, so the first one has been handed out by then
        Assert.That(ex, Is.InstanceOf<TimeoutException>());
        Assert.That(received, Is.EqualTo(Library.Backend.File.LIST_CHUNK_SIZE));
    }

    [Test]
    public void TheBackendStillLoadsByItsUrl()
    {
        // The loader creates backends with (url, options); the added constructor must not get in the way
        using var backend = Library.DynamicLoader.BackendLoader.GetBackend("file://" + m_folder, new Dictionary<string, string?>());

        Assert.That(backend, Is.InstanceOf<Library.Backend.File>());
    }
}
