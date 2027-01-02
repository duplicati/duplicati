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
using System.Net;
using System.Net.Http;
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

        /// <summary>
        /// The name of a folder that is listed as a file, as the SFTP backend does with a link to a folder
        /// </summary>
        public static string? FolderListedAsFile { get; set; }

        /// <summary>
        /// The errors to fail the next listings with
        /// </summary>
        public static ConcurrentQueue<Exception> ListFailures { get; } = new();

        /// <summary>
        /// The options the last instance was made with
        /// </summary>
        public static Dictionary<string, string?> LastOptions { get; set; } = [];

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
            m_root = url.Substring(Scheme.Length + "://".Length).Split('?')[0];
            LastOptions = options;
        }

        public string DisplayName => "Restore recorder";
        public string ProtocolKey => Scheme;
        public string Description => "Records the calls of a restore";
        public IList<ICommandLineArgument> SupportedCommands => [
            new CommandLineArgument("auth-username", CommandLineArgument.ArgumentType.String, "Test", "Test"),
            new CommandLineArgument("auth-password", CommandLineArgument.ArgumentType.Password, "Test", "Test"),
            new CommandLineArgument("use-ssl", CommandLineArgument.ArgumentType.Boolean, "Test", "Test"),
            new CommandLineArgument("s3-server-name", CommandLineArgument.ArgumentType.String, "Test", "Test")
        ];
        public bool HasCaseSensitivePaths => false;
        public bool SupportsStreaming => true;

        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken) => m_inner.ListAsync(cancellationToken);
        public IAsyncEnumerable<IFileEntry> ListAsync(string? path, CancellationToken cancellationToken)
        {
            if (ListFailures.TryDequeue(out var failure))
            {
                Calls.Enqueue("failed list");
                throw failure;
            }
            return m_inner.ListAsync(path, cancellationToken)
                .Select(x => x.IsFolder && x.Name.Trim('/', '\\') == FolderListedAsFile
                    ? new Library.Common.IO.FileEntry(FolderListedAsFile, 0, x.LastAccess, x.LastModification)
                    : x);
        }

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
        RecordingBackend.ListFailures.Clear();
        RecordingBackend.IsObjectStore = false;
        RecordingBackend.FolderListedAsFile = null;
    }

    [TearDown]
    public void TearDownBackend()
        => BackendLoader.RemoveBackend(RecordingBackend.Scheme);

    private Dictionary<string, string?> Options(string? restorePath = null, params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string?>(TestOptions)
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
    [TestCase("*", false)]
    [TestCase("*", true)]
    // Without the folder itself, so that it is not created before the files
    [TestCase("*a.txt|*c.txt", false)]
    public async Task FilesInALinkedFolderAreNotReplacedAsync(string filter, bool overwrite)
    {
        WriteSource("docs/a.txt", 100, 1);
        WriteSource("docs/sub/b.txt", 100, 2);
        WriteSource("c.txt", 100, 3);
        await BackUpAsync();

        var existing = Path.Combine(RESTOREFOLDER, "docs", "a.txt");
        Directory.CreateDirectory(Path.Combine(RESTOREFOLDER, "docs", "sub"));
        File.WriteAllText(existing, "mine");
        RecordingBackend.FolderListedAsFile = "docs";

        using (var c = new Controller("file://" + TARGETFOLDER, Options(RecorderUrl(), ("overwrite", overwrite.ToString())), null))
            TestUtils.AssertResults(await c.RestoreAsync(filter.Split('|')));

        if (overwrite)
            Assert.That(File.ReadAllBytes(existing), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "docs", "a.txt"))));
        else
            Assert.That(File.ReadAllText(existing), Is.EqualTo("mine"));
        Assert.That(File.Exists(Path.Combine(RESTOREFOLDER, "docs", "sub", "b.txt")), Is.EqualTo(filter == "*"));
        Assert.That(RecordingBackend.Calls, Does.Not.Contain("mkdir"));
    }

    [Test]
    public async Task AFileInThePlaceOfAFolderIsKeptAsync()
    {
        WriteSource("docs/a.txt", 100, 1);
        WriteSource("c.txt", 100, 2);
        await BackUpAsync();
        var existing = Path.Combine(RESTOREFOLDER, "docs");
        File.WriteAllText(existing, "mine");

        try
        {
            var results = await RestoreAsync(RecorderUrl());
            Assert.That(results.Errors.Concat(results.Warnings), Is.Not.Empty);
        }
        catch (Exception ex) when (ex is not AssertionException)
        {
            // The folder cannot be created, which the restore reports
        }

        Assert.That(File.ReadAllText(existing), Is.EqualTo("mine"));
    }

    [Test]
    public async Task TheOptionsOfTheBackupAreNotUsedForTheDestinationAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        TestUtils.AssertResults(await RestoreAsync(RecorderUrl() + "?use-ssl=true&auth-username=other",
            ("auth-username", "backup"), ("auth-password", "secret"), ("accept-any-ssl-certificate", "true"), ("s3-server-name", "backup.example.com"),
            ("read-write-timeout", "77s"), ("number-of-retries", "3")));

        Assert.That(RecordingBackend.LastOptions, Is.EquivalentTo(new Dictionary<string, string?>
        {
            ["use-ssl"] = "true",
            ["auth-username"] = "other",
            ["read-write-timeout"] = "77s",
            ["number-of-retries"] = "3",
            ["retry-delay"] = "0s"
        }));
    }

    [Test]
    public async Task AFileOfAnotherLengthIsNotDownloadedToOverwriteItAsync()
    {
        WriteSource("same.bin", 20_000, 1);
        WriteSource("longer.bin", 20_000, 2);
        WriteSource("shorter.bin", 20_000, 3);
        WriteSource("empty.bin", 0, 4);
        await BackUpAsync();
        foreach (var (name, length) in new[] { ("same.bin", 20_000), ("longer.bin", 25_000), ("shorter.bin", 5), ("empty.bin", 5) })
            File.WriteAllBytes(Path.Combine(RESTOREFOLDER, name), new byte[length]);

        TestUtils.AssertResults(await RestoreAsync(RecorderUrl(), ("overwrite", "true")));

        Assert.That(RecordingBackend.Calls.Where(x => x.StartsWith("get ")), Is.EqualTo(new[] { "get same.bin" }));
        Assert.That(FilesBelow(RESTOREFOLDER), Is.EqualTo(FilesBelow(DATAFOLDER)));
        foreach (var name in FilesBelow(DATAFOLDER))
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, name)), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, name))), name);
    }

    [Test]
    public async Task ARefusedLoginIsNotTriedAgainAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        foreach (var _ in Enumerable.Range(0, 3))
            RecordingBackend.ListFailures.Enqueue(new HttpRequestException("Wrong password", null, HttpStatusCode.Unauthorized));
        var ex = Assert.CatchAsync<HttpRequestException>(() => RestoreAsync(RecorderUrl(), ("number-of-retries", "2")));
        Assert.That(ex!.Message, Is.EqualTo("Wrong password"));
        Assert.That(RecordingBackend.Calls, Is.EqualTo(new[] { "failed list" }));
    }

    [Test]
    public async Task ARefusedFolderIsNotTriedAgainAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        foreach (var _ in Enumerable.Range(0, 3))
            RecordingBackend.ListFailures.Enqueue(new FolderAccessDeniedException("The folder is refused", new Exception("Permission denied")));
        var ex = Assert.CatchAsync<FolderAccessDeniedException>(() => RestoreAsync(RecorderUrl(), ("number-of-retries", "2")));
        Assert.That(ex!.Message, Is.EqualTo("The folder is refused"));
        Assert.That(RecordingBackend.Calls, Is.EqualTo(new[] { "failed list" }));
    }

    [Test]
    public async Task AFailedConnectionIsTriedAgainAsync()
    {
        WriteSource("a.bin", 10, 1);
        await BackUpAsync();

        RecordingBackend.ListFailures.Enqueue(new HttpRequestException("Unavailable", null, HttpStatusCode.ServiceUnavailable));
        RecordingBackend.ListFailures.Enqueue(new IOException("The connection was closed"));
        TestUtils.AssertResults(await RestoreAsync(RecorderUrl(), ("number-of-retries", "2")));
        Assert.That(RecordingBackend.Calls.Count(x => x == "failed list"), Is.EqualTo(2));
        Assert.That(FilesBelow(RESTOREFOLDER), Is.EqualTo(new[] { "a.bin" }));
    }

    private static readonly object[] ConnectionErrors =
    [
        new object[] { new Renci.SshNet.Common.SshAuthenticationException("Permission denied (password)."), true },
        new object[] { new Amazon.S3.AmazonS3Exception("Wrong key") { ErrorCode = "InvalidAccessKeyId" }, true },
        new object[] { new Amazon.S3.AmazonS3Exception("Busy") { ErrorCode = "SlowDown" }, false },
        new object[] { new UserInformationException("Wrong password", "SMBLoginFailed"), true },
        new object[] { new UserInformationException("Cannot connect", "ConnectionError"), false },
        new object[] { new FolderAccessDeniedException("The folder is refused", new Exception("Permission denied")), true },
        new object[] { new FolderMissingException("The folder is missing"), false },
        new object[] { new Exception("Outer", new HttpRequestException("Wrong password", null, HttpStatusCode.Unauthorized)), true },
        new object[] { new HttpRequestException("Gateway", null, HttpStatusCode.BadGateway), false },
        new object[] { new TimeoutException(), false },
    ];

    [TestCaseSource(nameof(ConnectionErrors))]
    public void TellsARefusedConnectionFromOtherErrors(Exception error, bool isRefusal)
        => Assert.That(Library.Backends.BackendErrors.IsConnectionRefusal(error), Is.EqualTo(isRefusal));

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

    /// <summary>
    /// A server that keeps its files in memory. As with SFTP, the backend does not know if the
    /// server tells names apart by their casing.
    /// </summary>
    private sealed class MemoryServer(bool isCaseSensitive)
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = new(isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, bool> Folders { get; } = new(isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        public ConcurrentQueue<string> Downloads { get; } = new();

        public BackendRestoreDestinationProvider CreateProvider(string url)
            => new(CreateBackend(url), url, new Dictionary<string, string?> { ["number-of-retries"] = "0" }, CreateBackend, _ => false);

        // The url is read the way the SSH, WebDAV and SMB backends do
        private MemoryBackend CreateBackend(string url)
            => new(this, Uri.UnescapeDataString(new Uri(url).AbsolutePath));

        public string[] Contents => Files.Select(x => x.Key + "=" + System.Text.Encoding.UTF8.GetString(x.Value)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private sealed class MemoryBackend(MemoryServer server, string folder) : IFolderEnabledBackend, IStreamingBackend
    {
        private string FullPath(string path) => (folder.Trim('/') + "/" + path).Trim('/');
        private static string Parent(string path) => path.LastIndexOf('/') is var ix and >= 0 ? path.Substring(0, ix) : "";
        private void CheckFolder(string path)
        {
            if (path != "" && !server.Folders.ContainsKey(path))
                throw new FolderMissingException();
        }

        public string DisplayName => "Memory";
        public string ProtocolKey => "memory";
        public string Description => "Memory";
        public IList<ICommandLineArgument> SupportedCommands => [];
        public bool HasCaseSensitivePaths => false;
        public bool SupportsStreaming => true;

        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancellationToken) => ListAsync("", cancellationToken);
        public IAsyncEnumerable<IFileEntry> ListAsync(string? path, CancellationToken cancellationToken)
        {
            var full = FullPath(path ?? "");
            CheckFolder(full);
            bool IsIn(string x) => string.Equals(Parent(x), full, StringComparison.Ordinal);
            return server.Folders.Keys.Where(IsIn).Select(x => (IFileEntry)new Library.Common.IO.FileEntry(x.Substring(x.LastIndexOf('/') + 1), -1) { IsFolder = true })
                .Concat(server.Files.Where(x => IsIn(x.Key)).Select(x => new Library.Common.IO.FileEntry(x.Key.Substring(x.Key.LastIndexOf('/') + 1), x.Value.Length)))
                .ToArray().ToAsyncEnumerable();
        }
        public Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken) => Task.FromResult<IFileEntry?>(null);
        public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            CheckFolder(Parent(FullPath(remotename)));
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancelToken);
            server.Files[FullPath(remotename)] = ms.ToArray();
        }
        public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            server.Downloads.Enqueue(remotename);
            if (!server.Files.TryGetValue(FullPath(remotename), out var data))
                throw new FileMissingException();
            await stream.WriteAsync(data, cancelToken);
        }
        public Task DeleteAsync(string remotename, CancellationToken cancellationToken)
            => server.Files.TryRemove(FullPath(remotename), out _) ? Task.CompletedTask : throw new FileMissingException();
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(Array.Empty<string>());
        public Task TestAsync(bool alsoWrite, CancellationToken cancellationToken)
        {
            CheckFolder(FullPath(""));
            return Task.CompletedTask;
        }
        public Task CreateFolderAsync(CancellationToken cancellationToken)
        {
            server.Folders[FullPath("")] = true;
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private static async Task WriteAsync(BackendRestoreDestinationProvider provider, string name, string content)
    {
        var path = Path.Combine(provider.TargetDestination, name.Replace('/', Path.DirectorySeparatorChar));
        await using (var stream = await provider.OpenWrite(path, CancellationToken.None))
        {
            stream.SetLength(0);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content));
        }
        await provider.CommitFile(path, CancellationToken.None);
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AFileInAnotherCasingIsOnlyTheSameFileIfTheServerSaysSoAsync(bool isCaseSensitive)
    {
        var server = new MemoryServer(isCaseSensitive);
        server.Files["Same.txt"] = "old"u8.ToArray();
        server.Files["Other.txt"] = "old"u8.ToArray();
        using var provider = server.CreateProvider("memory://server");
        await provider.Initialize(CancellationToken.None);

        var path = Path.Combine(provider.TargetDestination, "same.txt");
        Assert.That(await provider.FileExists(path, CancellationToken.None), Is.EqualTo(!isCaseSensitive));
        Assert.That(await provider.FileExists(Path.Combine(provider.TargetDestination, "other.txt"), CancellationToken.None), Is.EqualTo(!isCaseSensitive));
        Assert.That(server.Downloads, Has.Count.EqualTo(1), "the server is only asked once");

        // An overwrite deletes the file that is there, which must not be another one
        await provider.DeleteFile(path, CancellationToken.None);
        await WriteAsync(provider, "same.txt", "new");
        Assert.That(server.Contents, Is.EqualTo(isCaseSensitive
            ? new[] { "Other.txt=old", "Same.txt=old", "same.txt=new" }
            : new[] { "Other.txt=old", "same.txt=new" }));
    }

    [TestCase("memory://server/a+b", "a+b")]
    [TestCase("memory://server/a+b/?x=1+2", "a+b")]
    [TestCase("memory://user:p%2B+w@server/a%20b%2Bc", "a b+c")]
    public async Task FoldersAreCreatedBelowTheFolderOfTheUrlAsync(string url, string folder)
    {
        var server = new MemoryServer(true);
        using var provider = server.CreateProvider(url);
        await provider.Initialize(CancellationToken.None);

        await WriteAsync(provider, "c+d e/f?%20/x.txt", "1");

        Assert.That(server.Folders.Keys, Is.EquivalentTo(new[] { folder, folder + "/c+d e", folder + "/c+d e/f?%20" }));
        Assert.That(server.Contents, Is.EqualTo(new[] { folder + "/c+d e/f?%20/x.txt=1" }));
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task FoldersInAnotherCasingAreKeptApartIfTheServerDoesSoAsync(bool isCaseSensitive)
    {
        var server = new MemoryServer(isCaseSensitive);
        using var provider = server.CreateProvider("memory://server");
        await provider.Initialize(CancellationToken.None);

        await WriteAsync(provider, "Docs/upper.txt", "1");
        await WriteAsync(provider, "docs/lower.txt", "2");
        await WriteAsync(provider, "docs/Sub/x.txt", "3");

        Assert.That(server.Folders.Keys, Is.EquivalentTo(isCaseSensitive ? new[] { "Docs", "docs", "docs/Sub" } : new[] { "Docs", "docs/Sub" }));
        Assert.That(server.Contents, Is.EqualTo(new[] { "Docs/upper.txt=1", "docs/Sub/x.txt=3", "docs/lower.txt=2" }));
        // Both names lead to what is in the folder
        Assert.That(await provider.FileExists(Path.Combine(provider.TargetDestination, "docs", "upper.txt"), CancellationToken.None), Is.EqualTo(!isCaseSensitive));
    }
}
