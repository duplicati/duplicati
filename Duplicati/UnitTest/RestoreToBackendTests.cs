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
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

#nullable enable

/// <summary>
/// Restores to a storage destination, given as --restore-path=@url (#7206)
/// </summary>
[TestFixture]
[Category("Targeted")]
public class RestoreToBackendTests : BasicSetupHelper
{
    /// <summary>
    /// A backend that stores in a folder on this machine, and records and fails calls
    /// </summary>
    public sealed class RecordingBackend : IFolderEnabledBackend, IStreamingBackend
    {
        public const string Scheme = "restorerecorder";

        /// <summary>
        /// The calls that change the destination or read a file from it
        /// </summary>
        public static ConcurrentQueue<string> Calls { get; } = new();

        /// <summary>
        /// The number of uploads to fail, by the name of the file
        /// </summary>
        public static ConcurrentDictionary<string, int> UploadFailures { get; } = new();

        /// <summary>
        /// Whether a folder that does not exist is reported as an empty one, as an object store does
        /// </summary>
        public static bool IsObjectStore { get; set; }

        private readonly Library.Backend.File m_inner = null!;
        private readonly string m_root = "";

        /// <summary>
        /// Constructor used by the dynamic loader for module metadata
        /// </summary>
        public RecordingBackend() { }

        /// <summary>
        /// Constructor used when making a backend for an operation
        /// </summary>
        public RecordingBackend(string url, Dictionary<string, string?> options)
        {
            m_inner = new Library.Backend.File("file" + url.Substring(Scheme.Length), options);
            m_root = url.Substring(Scheme.Length + "://".Length);
        }

        public string DisplayName => "Restore recorder";
        public string ProtocolKey => Scheme;
        public string Description => "Records the calls of a restore";
        public IList<ICommandLineArgument> SupportedCommands => [];
        public bool HasCaseSensitivePaths => false;
        public bool SupportsStreaming => true;

        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken) => m_inner.ListAsync(cancellationToken);
        public IAsyncEnumerable<IFileEntry> ListAsync(string? path, CancellationToken cancellationToken) => m_inner.ListAsync(path, cancellationToken);

        // The same as the SFTP backend, which cannot answer this
        public Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken) => Task.FromResult<IFileEntry?>(null);

        public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            Calls.Enqueue("put " + remotename);
            var name = remotename.Substring(remotename.LastIndexOf('/') + 1);
            if (UploadFailures.TryGetValue(name, out var left) && left > 0)
            {
                UploadFailures[name] = left - 1;
                throw new IOException("Test failure of the upload");
            }

            if (IsObjectStore)
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(m_root, remotename))!);
            await m_inner.PutAsync(remotename, stream, cancelToken);
        }

        public Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            Calls.Enqueue("get " + remotename);
            return m_inner.GetAsync(remotename, stream, cancelToken);
        }

        public Task DeleteAsync(string remotename, CancellationToken cancellationToken) => m_inner.DeleteAsync(remotename, cancellationToken);
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(Array.Empty<string>());
        public Task TestAsync(bool alsoWrite, CancellationToken cancellationToken)
            => IsObjectStore ? Task.CompletedTask : m_inner.TestAsync(alsoWrite, cancellationToken);

        public Task CreateFolderAsync(CancellationToken cancellationToken)
        {
            Calls.Enqueue("mkdir");
            return m_inner.CreateFolderAsync(cancellationToken);
        }

        public void Dispose() => m_inner?.Dispose();
    }

    private static readonly DateTime ModifiedAt = new(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    [SetUp]
    public void SetUpBackend()
    {
        BackendLoader.AddBackend(new RecordingBackend());
        RecordingBackend.Calls.Clear();
        RecordingBackend.UploadFailures.Clear();
        RecordingBackend.IsObjectStore = false;
    }

    private Dictionary<string, string> Options(string? restorePath = null, params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string>(TestOptions)
        {
            ["blocksize"] = "10kb",
            ["restore-with-local-blocks"] = "false",
            ["retry-delay"] = "0s",
        };
        if (restorePath != null)
            options["restore-path"] = restorePath;
        foreach (var (key, value) in extra)
            options[key] = value;
        return options;
    }

    private void WriteSource(string relativePath, int size, int seed)
    {
        var path = Path.Combine(DATAFOLDER, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, ModifiedAt);
    }

    private async Task BackUpAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options(), null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task<IRestoreResults> RestoreAsync(string restorePath, params (string Key, string Value)[] extra)
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options(restorePath, extra), null);
        return await c.RestoreAsync(["*"]);
    }

    private static string[] FilesBelow(string folder)
        => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(folder, x).Replace('\\', '/')).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static int PutCount(string name)
        => RecordingBackend.Calls.Count(x => x == "put " + name);

    private string RecorderUrl(string subfolder = "")
        => $"@{RecordingBackend.Scheme}://{Path.Combine(RESTOREFOLDER, subfolder)}";

    [Test]
    public async Task RestoresFilesFoldersAndModificationTimesAsync()
    {
        WriteSource("large.bin", 250_000, 1);
        WriteSource("empty.txt", 0, 2);
        WriteSource("a b/日本 #1+%20.txt", 15_000, 3);
        WriteSource("a b/deeper/c.txt", 10, 4);
        Directory.CreateDirectory(Path.Combine(DATAFOLDER, "no files"));
        await BackUpAsync();

        var target = Path.Combine(RESTOREFOLDER, "new", "folder");
        var results = await RestoreAsync("@file://" + target);
        TestUtils.AssertResults(results);

        Assert.That(results.RestoredFiles, Is.EqualTo(4));
        Assert.That(FilesBelow(target), Is.EqualTo(FilesBelow(DATAFOLDER)));
        Assert.That(Directory.Exists(Path.Combine(target, "no files")));
        foreach (var name in FilesBelow(DATAFOLDER))
        {
            Assert.That(File.ReadAllBytes(Path.Combine(target, name)), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, name))), name);
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(target, name)), Is.EqualTo(ModifiedAt).Within(TimeSpan.FromSeconds(2)), name);
        }
    }

    [Test]
    public async Task FilesThatAreThereAlreadyAreNotUploadedAsync()
    {
        WriteSource("a.bin", 50_000, 1);
        WriteSource("sub/empty.txt", 0, 2);
        await BackUpAsync();

        TestUtils.AssertResults(await RestoreAsync(RecorderUrl()));
        Assert.That(PutCount("a.bin"), Is.EqualTo(1));

        RecordingBackend.Calls.Clear();
        TestUtils.AssertResults(await RestoreAsync(RecorderUrl()));
        Assert.That(PutCount("a.bin"), Is.EqualTo(0));
        Assert.That(FilesBelow(RESTOREFOLDER), Is.EqualTo(new[] { "a.bin", "sub/empty.txt" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ADifferentFileIsKeptUnlessOverwriteIsSetAsync(bool overwrite)
    {
        WriteSource("a.bin", 50_000, 1);
        WriteSource("longer.bin", 20_000, 2);
        await BackUpAsync();

        var restored = File.ReadAllBytes(Path.Combine(DATAFOLDER, "a.bin"));
        var existing = restored.ToArray();
        existing[25_000] ^= 0xff;
        File.WriteAllBytes(Path.Combine(RESTOREFOLDER, "a.bin"), existing);
        var restoredLonger = File.ReadAllBytes(Path.Combine(DATAFOLDER, "longer.bin"));
        var existingLonger = restoredLonger.Concat(new byte[] { 1, 2, 3 }).ToArray();
        File.WriteAllBytes(Path.Combine(RESTOREFOLDER, "longer.bin"), existingLonger);

        TestUtils.AssertResults(await RestoreAsync(RecorderUrl(), ("overwrite", overwrite.ToString()), ("restore-with-local-blocks", "true")));

        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "a.bin")), Is.EqualTo(overwrite ? restored : existing));
        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "longer.bin")), Is.EqualTo(overwrite ? restoredLonger : existingLonger));
        var others = FilesBelow(RESTOREFOLDER).Except(["a.bin", "longer.bin"]).ToArray();
        Assert.That(others, Has.Length.EqualTo(overwrite ? 0 : 2));
        if (!overwrite)
        {
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, others.Single(x => x.StartsWith("a.")))), Is.EqualTo(restored));
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, others.Single(x => x.StartsWith("longer.")))), Is.EqualTo(restoredLonger));
        }

        // The other name is found again, so a second restore does not make one more
        TestUtils.AssertResults(await RestoreAsync(RecorderUrl()));
        Assert.That(FilesBelow(RESTOREFOLDER), Has.Length.EqualTo(overwrite ? 2 : 4));
    }

    [Test]
    public async Task AFailedUploadIsTriedAgainAsync()
    {
        WriteSource("a.bin", 50_000, 1);
        await BackUpAsync();

        RecordingBackend.UploadFailures["a.bin"] = 2;
        TestUtils.AssertResults(await RestoreAsync(RecorderUrl(), ("number-of-retries", "2")));

        Assert.That(PutCount("a.bin"), Is.EqualTo(3));
        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "a.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "a.bin"))));
    }

    [Test]
    public async Task AFileThatCannotBeUploadedDoesNotStopTheOthersAsync()
    {
        foreach (var i in Enumerable.Range(1, 6))
            WriteSource($"{i}.bin", 30_000, i);
        WriteSource("fails.bin", 30_000, 7);
        await BackUpAsync();

        RecordingBackend.UploadFailures["fails.bin"] = int.MaxValue;
        var results = await RestoreAsync(RecorderUrl(), ("number-of-retries", "1"));

        Assert.That(results.Errors.Count(x => x.Contains("FailedToCommitRestoredFile") && x.Contains("fails.bin")), Is.EqualTo(1));
        Assert.That(((Library.Main.RestoreResults)results).BrokenLocalFiles.Single(), Does.EndWith("fails.bin"));
        Assert.That(PutCount("fails.bin"), Is.EqualTo(2));
        Assert.That(FilesBelow(RESTOREFOLDER), Is.EqualTo(Enumerable.Range(1, 6).Select(x => $"{x}.bin")));
    }

    [Test]
    public async Task ADryRunChangesNothingAsync()
    {
        WriteSource("sub/a.bin", 50_000, 1);
        await BackUpAsync();

        await RestoreAsync(RecorderUrl("missing"), ("dry-run", "true"));
        Assert.That(RecordingBackend.Calls, Is.Empty);
        Assert.That(Directory.GetFileSystemEntries(RESTOREFOLDER), Is.Empty);
    }

    [Test]
    public async Task AFolderIsNotCreatedInAnObjectStoreAsync()
    {
        WriteSource("sub/a.bin", 10, 1);
        await BackUpAsync();

        RecordingBackend.IsObjectStore = true;
        TestUtils.AssertResults(await RestoreAsync(RecorderUrl()));
        Assert.That(RecordingBackend.Calls, Is.EqualTo(new[] { "put sub/a.bin" }));
    }

    [Test]
    public async Task TheFolderOfTheBackupIsRefusedAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        var before = FilesBelow(TARGETFOLDER);
        var ex = Assert.ThrowsAsync<UserInformationException>(() => RestoreAsync("@file://" + TARGETFOLDER + "/"));
        Assert.That(ex!.HelpID, Is.EqualTo("RestoreDestinationIsBackupDestination"));
        Assert.That(FilesBelow(TARGETFOLDER), Is.EqualTo(before));
    }

    [Test]
    public async Task TheLegacyRestoreIsRefusedAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        var ex = Assert.ThrowsAsync<UserInformationException>(() => RestoreAsync(RecorderUrl(), ("restore-legacy", "true")));
        Assert.That(ex!.HelpID, Is.EqualTo("RestoreLegacyNotSupportedByDestination"));
    }

    [TestCase("webdav://host/a", "webdav://HOST/A/", ExpectedResult = true)]
    [TestCase("webdav://host/a", "webdav://host/a/", ExpectedResult = true)]
    [TestCase("webdav://host/a%20b", "webdav://host/a b?auth-username=x", ExpectedResult = true)]
    [TestCase("webdav://host/a", "webdav://host/a/b", ExpectedResult = false)]
    [TestCase("webdav://host/a", "webdav://host:81/a", ExpectedResult = false)]
    [TestCase("webdav://host/a", "ssh://host/a", ExpectedResult = false)]
    [TestCase("s3://bucket/a?s3-server-name=x", "s3://bucket/a?s3-server-name=y", ExpectedResult = false)]
    [TestCase("s3://bucket/a?s3-server-name=x", "s3://bucket/a?s3-server-name=x", ExpectedResult = true)]
    public bool ComparesTheLocationOfUrls(string url, string otherUrl)
        => BackendRestoreDestinationProvider.IsSameLocation(url, otherUrl);

    [Test]
    public async Task APathOutsideTheTargetIsRefusedAsync()
    {
        using var destination = await RestoreDestinationProviderLoader.GetRestoreDestinationProvider("file://" + RESTOREFOLDER, [], CancellationToken.None);
        var root = destination!.TargetDestination;
        var sep = Path.DirectorySeparatorChar;

        foreach (var path in new[] { root + sep + ".." + sep + "a", root + sep + "a" + sep + ".." + sep + "b", root + "x" + sep + "a", root + sep + @"a\..\b", DATAFOLDER })
        {
            var ex = Assert.ThrowsAsync<UserInformationException>(() => destination.OpenWrite(path, CancellationToken.None), path);
            Assert.That(ex!.HelpID, Is.EqualTo("RestorePathTraversal"));
            Assert.DoesNotThrow(() => ((IRestoreFileCommitter)destination).DiscardFile(path));
        }
    }

    [Test]
    public async Task SymbolicLinksAreReportedAndNotRestoredAsync()
    {
        using var destination = await RestoreDestinationProviderLoader.GetRestoreDestinationProvider("file://" + RESTOREFOLDER, [], CancellationToken.None);
        var path = Path.Combine(destination!.TargetDestination, "link");
        Assert.That(await destination.WriteMetadata(path, new() { ["CoreSymlinkTarget"] = "target" }, true, false, false, CancellationToken.None), Is.False);
        await ((IRestoreFileCommitter)destination).CommitFile(path, CancellationToken.None);

        var messages = new List<string>();
        using (Library.Logging.Log.StartScope(x => messages.Add(x.Id + ": " + x.FormattedMessage), x => x.Level == Library.Logging.LogMessageType.Warning))
            await destination.Finalize(null, true, CancellationToken.None);

        Assert.That(messages.Single(), Does.StartWith("NotRestoredToBackend").And.Contain("1 symbolic link(s)"));
        Assert.That(Directory.GetFileSystemEntries(RESTOREFOLDER), Is.Empty);
    }

    [Test]
    public void TheServerListsTheStorageDestinations()
        => Assert.That(Server.Serializable.ServerSettings.RestoreDestinationProviderModules.Select(x => x.Key), Has.Member("webdav").And.Member("file").And.Member("ssh"));
}
