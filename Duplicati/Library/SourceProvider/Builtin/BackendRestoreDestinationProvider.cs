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
using System.Collections.Generic;

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.SourceProvider;

/// <summary>
/// A restore destination that wraps a backend. A backend stores whole files, so each file is put
/// together in a temporary file and uploaded when it is committed. The temporary folder needs room
/// for the files that are restored at the same time.
/// The calls do not go through the backend manager, which is for the volumes of the backup, so
/// the throttle options, the transfer progress and the backend statistics do not cover them.
/// </summary>
public sealed class BackendRestoreDestinationProvider : IRestoreDestinationProviderModule, IRestoreFileCommitter
{
    /// <summary>
    /// The log tag for this class
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<BackendRestoreDestinationProvider>();

    /// <summary>
    /// The number of retries when the option is not set, the same as for a backup
    /// </summary>
    private const int DEFAULT_NUMBER_OF_RETRIES = 5;

    /// <summary>
    /// The delay between retries when the option is not set, the same as for a backup
    /// </summary>
    private const string DEFAULT_RETRY_DELAY = "10s";

    /// <summary>
    /// A file or folder at the destination
    /// </summary>
    /// <param name="Name">The name as the destination has it, which can differ in casing from the one asked for</param>
    /// <param name="IsFolder">Whether it is a folder</param>
    /// <param name="Size">The size, or a negative number when it is not known</param>
    private sealed record RemoteEntry(string Name, bool IsFolder, long Size);

    /// <summary>
    /// What a folder at the destination holds
    /// </summary>
    /// <param name="path">The path below the destination folder, with the casing the destination has</param>
    private sealed class RemoteFolder(string path)
    {
        /// <summary>
        /// The entries by their exact name
        /// </summary>
        private readonly ConcurrentDictionary<string, RemoteEntry> m_entries = new(StringComparer.Ordinal);
        /// <summary>
        /// One entry for each name, without regard to casing
        /// </summary>
        private readonly ConcurrentDictionary<string, RemoteEntry> m_byAnyCasing = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The path below the destination folder, with the casing the destination has
        /// </summary>
        public string Path => path;

        /// <summary>
        /// Finds the entry with exactly this name
        /// </summary>
        public RemoteEntry? Find(string name) => m_entries.GetValueOrDefault(name);

        /// <summary>
        /// Finds an entry with this name in any casing
        /// </summary>
        public RemoteEntry? FindAnyCasing(string name) => m_byAnyCasing.GetValueOrDefault(name);

        /// <summary>
        /// Adds an entry, or replaces the one with exactly this name
        /// </summary>
        public void Set(RemoteEntry entry)
        {
            m_entries[entry.Name] = entry;
            m_byAnyCasing[entry.Name] = entry;
        }

        /// <summary>
        /// Removes the entry with exactly this name
        /// </summary>
        public void Remove(string name)
        {
            if (m_entries.TryRemove(name, out var entry))
                m_byAnyCasing.TryRemove(new KeyValuePair<string, RemoteEntry>(name, entry));
        }
    }

    /// <summary>
    /// A stream that stops a download at the first byte, for finding out whether a file exists
    /// </summary>
    private sealed class ProbeStream : MemoryStream
    {
        /// <summary>
        /// Whether the backend has sent content
        /// </summary>
        public bool HasContent { get; private set; }

        /// <summary>
        /// Notes that there is content, and stops the download
        /// </summary>
        private Exception Stop()
        {
            HasContent = true;
            return new IOException("The file exists, so the rest of it is not needed");
        }

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count) => throw Stop();
        /// <inheritdoc/>
        public override void Write(ReadOnlySpan<byte> buffer) => throw Stop();
        /// <inheritdoc/>
        public override void WriteByte(byte value) => throw Stop();
        /// <inheritdoc/>
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException(Stop());
        /// <inheritdoc/>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException(Stop());
    }

    /// <summary>
    /// Whether the destination tells names apart by their casing
    /// </summary>
    private enum CaseSensitivity
    {
        /// <summary>Not found out yet</summary>
        Unknown,
        /// <summary>Two names can differ only by casing</summary>
        Sensitive,
        /// <summary>A name is found in any casing</summary>
        Insensitive
    }

    /// <summary>
    /// The copy of a file that is kept on this machine
    /// </summary>
    private sealed class StagedFile(TempFile file) : IDisposable
    {
        /// <summary>
        /// The file with the content
        /// </summary>
        public TempFile File => file;
        /// <summary>
        /// Whether the file was opened for writing, so it differs from the one at the destination
        /// </summary>
        public bool IsWritten { get; set; }
        /// <summary>
        /// The modification time to give the file, if known
        /// </summary>
        public DateTime? LastModified { get; set; }
        /// <inheritdoc/>
        public void Dispose() => file.Dispose();
    }

    /// <summary>
    /// The url of the destination folder
    /// </summary>
    private readonly string m_url;
    /// <summary>
    /// Makes a backend for a url
    /// </summary>
    private readonly Func<string, IBackend?> m_createBackend;
    /// <summary>
    /// Tells if the destination refuses the connection, so trying again does not help
    /// </summary>
    private readonly Func<Exception, bool> m_isConnectionRefusal;
    /// <summary>
    /// Whether a call has succeeded, so the settings for the connection are known to work
    /// </summary>
    private volatile bool m_hasConnected;
    /// <summary>
    /// The backend that describes the destination
    /// </summary>
    private readonly IFolderEnabledBackend m_backend;
    /// <summary>
    /// The backends that are not in use. A backend may not support concurrent calls, and files are
    /// restored concurrently, so each call has one to itself.
    /// </summary>
    private readonly ConcurrentBag<IBackend> m_idleBackends = [];
    /// <summary>
    /// The files that are kept on this machine, by their path below the destination folder
    /// </summary>
    private readonly ConcurrentDictionary<string, StagedFile> m_staged = new(StringComparer.Ordinal);
    /// <summary>
    /// What the folders hold, by their path below the destination folder. Each folder is listed
    /// once, as asking for each file would take a request for every restored file, and not every
    /// backend can answer that. The destination folder is <c>null</c> if it does not exist.
    /// </summary>
    private readonly ConcurrentDictionary<string, RemoteFolder?> m_folders = new(StringComparer.Ordinal);
    /// <summary>
    /// Whether the destination tells names apart by their casing. Most backends do not know, as it
    /// depends on the server, so it is found out the first time it makes a difference.
    /// </summary>
    private volatile CaseSensitivity m_caseSensitivity;
    /// <summary>
    /// Held while the case-sensitivity is found out
    /// </summary>
    private readonly SemaphoreSlim m_caseSensitivityLock = new(1, 1);
    /// <summary>
    /// Held while a folder is listed or created
    /// </summary>
    private readonly SemaphoreSlim m_foldersLock = new(1, 1);
    /// <summary>
    /// The number of times a failed call is tried again
    /// </summary>
    private readonly int m_retries;
    /// <summary>
    /// The delay before a failed call is tried again
    /// </summary>
    private readonly TimeSpan m_retryDelay;
    /// <summary>
    /// Whether the delay is doubled for each failed attempt
    /// </summary>
    private readonly bool m_exponentialBackoff;

    /// <summary>
    /// The number of symbolic links that were not restored
    /// </summary>
    private int m_skippedLinks;
    /// <summary>
    /// The number of alternate data streams that were not restored
    /// </summary>
    private int m_skippedStreams;
    /// <summary>
    /// The number of entries whose permissions were not restored
    /// </summary>
    private int m_skippedPermissions;
    /// <summary>
    /// The number of files that could not be given their modification time
    /// </summary>
    private int m_skippedTimes;

    /// <summary>
    /// Wraps a backend as a restore destination
    /// </summary>
    /// <param name="backend">The backend, which is disposed with this instance</param>
    /// <param name="url">The url the backend was created from</param>
    /// <param name="options">The options of the restore</param>
    /// <param name="createBackend">Makes another backend for a url, with the same options</param>
    /// <param name="isConnectionRefusal">Tells if an error is that the destination refuses the connection, such as for a wrong password</param>
    public BackendRestoreDestinationProvider(IFolderEnabledBackend backend, string url, IReadOnlyDictionary<string, string?> options, Func<string, IBackend?> createBackend, Func<Exception, bool> isConnectionRefusal)
    {
        m_backend = backend;
        m_url = url;
        m_createBackend = createBackend;
        m_isConnectionRefusal = isConnectionRefusal;
        m_idleBackends.Add(backend);

        m_caseSensitivity = backend.HasCaseSensitivePaths ? CaseSensitivity.Sensitive : CaseSensitivity.Unknown;

        m_retries = Math.Max(0, Utility.Utility.ParseIntOption(options, "number-of-retries", DEFAULT_NUMBER_OF_RETRIES));
        m_retryDelay = Utility.Utility.ParseTimespanOption(options, "retry-delay", DEFAULT_RETRY_DELAY);
        m_exponentialBackoff = Utility.Utility.ParseBoolOption(options, "retry-with-exponential-backoff");

        TargetDestination = Path.DirectorySeparatorChar + backend.ProtocolKey;
    }

    /// <inheritdoc/>
    public string Key => m_backend.ProtocolKey;

    /// <inheritdoc/>
    public string DisplayName => m_backend.DisplayName;

    /// <inheritdoc/>
    public string Description => m_backend.Description;

    /// <inheritdoc/>
    public IList<ICommandLineArgument> SupportedCommands => m_backend.SupportedCommands;

    /// <summary>
    /// The logical folder the restored paths are below; it does not exist on this machine
    /// </summary>
    public string TargetDestination { get; }

    /// <summary>
    /// Checks if two backend urls point at the same folder. Urls that give different values for
    /// the same setting, such as another server for the same bucket, are not the same folder.
    /// </summary>
    /// <param name="url">The one url</param>
    /// <param name="otherUrl">The other url</param>
    /// <returns><c>true</c> if the urls point at the same folder</returns>
    public static bool IsSameLocation(string url, string otherUrl)
    {
        var a = new RelaxedUri(url);
        var b = new RelaxedUri(otherUrl);
        if (!string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) || a.Port != b.Port)
            return false;

        static string Normalize(RelaxedUri uri) => uri.HostAndPath.Replace('\\', '/').Trim('/');
        // Whether the server tells folders apart by casing is not known, so they are taken to be the same
        if (!string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase))
            return false;

        var otherParameters = b.QueryParameters;
        return a.QueryParameters.AllKeys.All(key =>
            key == null || otherParameters[key] == null || otherParameters[key] == a.QueryParameters[key]);
    }

    /// <inheritdoc/>
    public Task Initialize(CancellationToken cancel)
        // A destination that cannot be reached is reported here, and not once for each file.
        // A folder that does not exist is created later.
        => GetFolder("", cancel);

    /// <inheritdoc/>
    public Task Test(CancellationToken cancellationToken)
        => m_backend.TestAsync(true, cancellationToken);

    /// <inheritdoc/>
    public Task Finalize(Action<double>? progressCallback, bool isComplete, CancellationToken cancel)
    {
        var skipped = new List<string>();
        if (m_skippedLinks > 0)
            skipped.Add($"{m_skippedLinks} symbolic link(s)");
        if (m_skippedStreams > 0)
            skipped.Add($"{m_skippedStreams} alternate data stream(s)");
        if (m_skippedPermissions > 0)
            skipped.Add($"the permissions of {m_skippedPermissions} file(s) and folder(s)");

        if (skipped.Count > 0)
            Logging.Log.WriteWarningMessage(LOGTAG, "NotRestoredToBackend", null, "The destination {0} only stores files and folders, so these were not restored: {1}", DisplayName, string.Join(", ", skipped));
        if (m_skippedTimes > 0)
            Logging.Log.WriteInformationMessage(LOGTAG, "ModificationTimeNotRestored", "The destination {0} does not take a modification time, so {1} file(s) have the time they were restored", DisplayName, m_skippedTimes);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<bool> CreateFolderIfNotExists(string path, CancellationToken cancel)
        => await EnsureFolder(ToRelativePath(path), cancel).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<bool> FileExists(string path, CancellationToken cancel)
    {
        var relative = ToRelativePath(path);
        return m_staged.ContainsKey(relative) || await FindFile(relative, cancel).ConfigureAwait(false) != null;
    }

    /// <inheritdoc/>
    public async Task<long> GetFileLength(string path, CancellationToken cancel)
        => new FileInfo((await GetStagedFile(ToRelativePath(path), true, cancel).ConfigureAwait(false)).File.Name).Length;

    /// <inheritdoc/>
    public async Task<Stream> OpenRead(string path, CancellationToken cancel)
        => OpenStaged(await GetStagedFile(ToRelativePath(path), true, cancel).ConfigureAwait(false), FileAccess.Read);

    /// <inheritdoc/>
    public Task<Stream> OpenWrite(string path, CancellationToken cancel)
        => OpenReadWrite(path, cancel);

    /// <inheritdoc/>
    public async Task<Stream> OpenReadWrite(string path, CancellationToken cancel)
    {
        var staged = await GetStagedFile(ToRelativePath(path), false, cancel).ConfigureAwait(false);
        staged.IsWritten = true;
        return OpenStaged(staged, FileAccess.ReadWrite);
    }

    /// <inheritdoc/>
    public Task<bool> HasReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.FromResult(false);

    /// <inheritdoc/>
    public Task ClearReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc/>
    public Task<bool> WriteMetadata(string path, Dictionary<string, string?> metadata, bool restoreSymlinkMetadata, bool restorePermissions, bool hasRestoredEntriesBelow, CancellationToken cancel)
    {
        var relative = ToRelativePath(path);
        if (metadata.TryGetValue("CoreSymlinkTarget", out var linkTarget) && !string.IsNullOrWhiteSpace(linkTarget))
        {
            Interlocked.Increment(ref m_skippedLinks);
            return Task.FromResult(false);
        }

        if (restorePermissions && metadata.Keys.Any(x => x.StartsWith("unix:", StringComparison.Ordinal) || x.StartsWith("win-ext:", StringComparison.Ordinal)))
            Interlocked.Increment(ref m_skippedPermissions);

        // The metadata of a file that is not uploaded, as it is there already, is left as it is
        if (!m_staged.TryGetValue(relative, out var staged) || !staged.IsWritten)
            return Task.FromResult(false);

        if (metadata.TryGetValue("CoreLastWritetime", out var value) && long.TryParse(value, out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
            staged.LastModified = new DateTime(ticks, DateTimeKind.Utc);

        return Task.FromResult(true);
    }

    /// <inheritdoc/>
    public async Task<bool> ReplaceFileOfOtherLength(string path, long length, CancellationToken cancel)
    {
        var relative = ToRelativePath(path);
        // The size is negative when the listing does not have it
        if (m_staged.ContainsKey(relative) || await FindFile(relative, cancel).ConfigureAwait(false) is not { Size: >= 0 } entry || entry.Size == length)
            return false;

        m_staged[relative] = new StagedFile(new TempFile()) { IsWritten = true };
        return true;
    }

    /// <inheritdoc/>
    public async Task CommitFile(string path, CancellationToken cancel)
    {
        var relative = ToRelativePath(path);
        if (!m_staged.TryGetValue(relative, out var staged))
            return;

        if (SystemIO.IO_OS.IsAlternateDataStream(path))
            Interlocked.Increment(ref m_skippedStreams);
        else if (staged.IsWritten)
            await Upload(relative, staged, cancel).ConfigureAwait(false);

        DiscardFile(path);
    }

    /// <inheritdoc/>
    public void DiscardFile(string path)
    {
        // Nothing is kept for a path that was refused
        if (TryGetRelativePath(path) is { } relative && m_staged.TryRemove(relative, out var staged))
            staged.Dispose();
    }

    /// <inheritdoc/>
    public async Task DeleteFile(string path, CancellationToken cancel)
    {
        DiscardFile(path);

        var relative = ToRelativePath(path);
        var entry = await FindFile(relative, cancel).ConfigureAwait(false);
        if (entry == null)
            return;

        await WithBackend(m_url, backend => backend.DeleteAsync(Combine(GetParent(relative), entry.Name), cancel), "delete " + relative, cancel, true).ConfigureAwait(false);
        (await GetFolder(GetParent(relative), cancel).ConfigureAwait(false))?.Remove(entry.Name);
    }

    /// <inheritdoc/>
    public Task DeleteFolder(string path, CancellationToken cancel)
        => throw new NotSupportedException($"Folders are not deleted from the destination: {path}");

    /// <inheritdoc/>
    public IList<string> GetPriorityFiles() => [];

    /// <summary>
    /// Uploads a file, replacing the one that is at the destination
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="staged">The file to upload</param>
    /// <param name="cancel">The cancellation token</param>
    private async Task Upload(string relative, StagedFile staged, CancellationToken cancel)
    {
        var parent = GetParent(relative);
        await EnsureFolder(parent, cancel).ConfigureAwait(false);

        // A destination that finds the file in another casing keeps the name it has. This is
        // looked up before the upload, as the file is found in any case after it.
        var folder = await GetFolder(parent, cancel).ConfigureAwait(false);
        var name = GetName(relative);
        if (folder != null && await FindEntry(folder, name, cancel).ConfigureAwait(false) is { } existing)
            name = existing.Name;

        var keepsTime = false;
        await WithBackend(m_url, async backend =>
        {
            if (staged.LastModified is { } lastModified && await backend.GetCapabilityAsync<IModificationTimeEnabledBackend>(cancel).ConfigureAwait(false) is { } timeBackend)
            {
                keepsTime = true;
                using var stream = OpenStaged(staged, FileAccess.Read);
                await timeBackend.PutAsync(relative, stream, lastModified, cancel).ConfigureAwait(false);
            }
            else if (await backend.GetCapabilityAsync<IStreamingBackend>(cancel).ConfigureAwait(false) is { SupportsStreaming: true } streamingBackend)
            {
                using var stream = OpenStaged(staged, FileAccess.Read);
                await streamingBackend.PutAsync(relative, stream, cancel).ConfigureAwait(false);
            }
            else
                await backend.PutAsync(relative, staged.File.Name, cancel).ConfigureAwait(false);
        }, "upload " + relative, cancel, true).ConfigureAwait(false);

        if (staged.LastModified != null && !keepsTime)
            Interlocked.Increment(ref m_skippedTimes);

        folder?.Set(new RemoteEntry(name, false, new FileInfo(staged.File.Name).Length));
    }

    /// <summary>
    /// Gets the copy of a file, downloading it if it is at the destination
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="mustExist">Whether it is an error if there is no such file; otherwise an empty one is made</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The copy</returns>
    private async Task<StagedFile> GetStagedFile(string relative, bool mustExist, CancellationToken cancel)
    {
        if (m_staged.TryGetValue(relative, out var staged))
            return staged;

        var entry = await FindFile(relative, cancel).ConfigureAwait(false);
        if (entry == null && mustExist)
            throw new FileMissingException($"The file {relative} is not at the destination");

        staged = new StagedFile(new TempFile());
        try
        {
            if (entry != null)
                await Download(Combine(GetParent(relative), entry.Name), staged.File.Name, cancel).ConfigureAwait(false);
            m_staged[relative] = staged;
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Downloads a file from the destination
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="filename">The local file to write</param>
    /// <param name="cancel">The cancellation token</param>
    private Task Download(string relative, string filename, CancellationToken cancel)
        => WithBackend(m_url, async backend =>
        {
            if (await backend.GetCapabilityAsync<IStreamingBackend>(cancel).ConfigureAwait(false) is { SupportsStreaming: true } streamingBackend)
            {
                using var stream = File.Create(filename);
                await streamingBackend.GetAsync(relative, stream, cancel).ConfigureAwait(false);
            }
            else
                await backend.GetAsync(relative, filename, cancel).ConfigureAwait(false);
        }, "download " + relative, cancel, true);

    /// <summary>
    /// Opens the copy of a file
    /// </summary>
    /// <param name="staged">The copy</param>
    /// <param name="access">The access to open it with</param>
    /// <returns>The stream</returns>
    private static FileStream OpenStaged(StagedFile staged, FileAccess access)
        => new(staged.File.Name, FileMode.Open, access, FileShare.ReadWrite);

    /// <summary>
    /// Finds a file at the destination
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The entry, or <c>null</c> if there is no such file</returns>
    private async Task<RemoteEntry?> FindFile(string relative, CancellationToken cancel)
    {
        var folder = await GetFolder(GetParent(relative), cancel).ConfigureAwait(false);
        return folder != null && await FindEntry(folder, GetName(relative), cancel).ConfigureAwait(false) is { IsFolder: false } entry ? entry : null;
    }

    /// <summary>
    /// Finds an entry in a folder, the way the destination does
    /// </summary>
    /// <param name="folder">The folder</param>
    /// <param name="name">The name of the entry</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The entry, or <c>null</c> if there is no such entry</returns>
    private async Task<RemoteEntry?> FindEntry(RemoteFolder folder, string name, CancellationToken cancel)
    {
        if (folder.Find(name) is { } exact)
            return exact;

        if (m_caseSensitivity == CaseSensitivity.Sensitive || folder.FindAnyCasing(name) is not { } similar)
            return null;

        if (m_caseSensitivity == CaseSensitivity.Unknown)
        {
            await m_caseSensitivityLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (m_caseSensitivity == CaseSensitivity.Unknown)
                    m_caseSensitivity = await Exists(Combine(folder.Path, name), similar.IsFolder, cancel).ConfigureAwait(false)
                        ? CaseSensitivity.Insensitive
                        : CaseSensitivity.Sensitive;
            }
            finally
            {
                m_caseSensitivityLock.Release();
            }
        }

        return m_caseSensitivity == CaseSensitivity.Insensitive ? similar : null;
    }

    /// <summary>
    /// Asks the destination for a file or folder with this casing. The name is not in the listing,
    /// so it is only found if the destination ignores the casing.
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="isFolder">Whether to look for a folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns><c>true</c> if it exists</returns>
    private async Task<bool> Exists(string relative, bool isFolder, CancellationToken cancel)
    {
        if (isFolder)
            return await FolderExists(relative, cancel).ConfigureAwait(false);

        var exists = false;
        await WithBackend(m_url, async backend =>
        {
            using var probe = new ProbeStream();
            try
            {
                if (await backend.GetCapabilityAsync<IStreamingBackend>(cancel).ConfigureAwait(false) is { SupportsStreaming: true } streamingBackend)
                    await streamingBackend.GetAsync(relative, probe, cancel).ConfigureAwait(false);
                else
                {
                    using var file = new TempFile();
                    await backend.GetAsync(relative, file.Name, cancel).ConfigureAwait(false);
                }
                exists = true;
            }
            catch (FileMissingException)
            {
                exists = false;
            }
            catch (Exception) when (probe.HasContent && !cancel.IsCancellationRequested)
            {
                exists = true;
            }
        }, "look for " + relative, cancel, false).ConfigureAwait(false);

        return exists;
    }

    /// <summary>
    /// Asks the destination whether a folder exists
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns><c>true</c> if the folder exists</returns>
    private async Task<bool> FolderExists(string relative, CancellationToken cancel)
    {
        var exists = false;
        await WithBackend(GetFolderUrl(relative), async backend => exists = await FolderExists(backend, cancel).ConfigureAwait(false), "look for the folder " + relative, cancel, false).ConfigureAwait(false);
        return exists;
    }

    /// <summary>
    /// Asks a backend whether the folder its url points at exists
    /// </summary>
    /// <param name="backend">The backend</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns><c>true</c> if the folder exists</returns>
    private static async Task<bool> FolderExists(IBackend backend, CancellationToken cancel)
    {
        try
        {
            await backend.TestAsync(false, cancel).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex.GetBaseException() is FolderMissingException || ex is FolderMissingException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the url of a folder below the destination folder
    /// </summary>
    /// <param name="relative">The path below the destination folder, or an empty string for that folder</param>
    /// <returns>The url</returns>
    private string GetFolderUrl(string relative)
    {
        if (relative == "")
            return m_url;

        // The backends do not agree on how a url is decoded, such as whether a "+" is a space, so
        // the part that was given is kept as it is. Only what is added is encoded.
        var queryStart = m_url.IndexOf('?');
        var folderUrl = queryStart < 0 ? m_url : m_url.Substring(0, queryStart);
        var query = queryStart < 0 ? "" : m_url.Substring(queryStart);
        var separator = folderUrl.EndsWith('/') || folderUrl.EndsWith('\\') ? "" : "/";
        return folderUrl + separator + string.Join('/', relative.Split('/').Select(x => UrlEncoding.UrlPathEncode(x))) + query;
    }

    /// <summary>
    /// Gets what a folder holds
    /// </summary>
    /// <param name="relative">The path below the destination folder, or an empty string for that folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The entries, or <c>null</c> if the folder does not exist</returns>
    private async Task<RemoteFolder?> GetFolder(string relative, CancellationToken cancel)
    {
        if (m_folders.TryGetValue(relative, out var folder))
            return folder;

        await m_foldersLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await GetFolderLocked(relative, cancel).ConfigureAwait(false);
        }
        finally
        {
            m_foldersLock.Release();
        }
    }

    /// <summary>
    /// Gets what a folder holds, while the lock is held
    /// </summary>
    /// <inheritdoc cref="GetFolder"/>
    private async Task<RemoteFolder?> GetFolderLocked(string relative, CancellationToken cancel)
    {
        if (m_folders.TryGetValue(relative, out var folder))
            return folder;

        // A folder is only listed when the folder above it has it, as the backends do not agree on
        // how to report a folder that does not exist
        if (relative != "")
        {
            var parent = await GetFolderLocked(GetParent(relative), cancel).ConfigureAwait(false);
            if (parent == null || await FindEntry(parent, GetName(relative), cancel).ConfigureAwait(false) is not { } entry)
                return null;

            // A link to a folder is not always reported as a folder, such as by the SFTP backend.
            // What it holds must be known, or the files in it are taken to be missing and replaced.
            if (!entry.IsFolder && !await FolderExists(Combine(parent.Path, entry.Name), cancel).ConfigureAwait(false))
                return m_folders[relative] = null;

            // The same folder in another casing is only listed once
            var path = Combine(parent.Path, entry.Name);
            if (path != relative)
                return m_folders[relative] = await GetFolderLocked(path, cancel).ConfigureAwait(false);
        }

        await WithBackend(m_url, async backend =>
        {
            var entries = new RemoteFolder(relative);
            try
            {
                await foreach (var entry in ((IFolderEnabledBackend)backend).ListAsync(relative, cancel).ConfigureAwait(false))
                {
                    var name = entry.Name.Trim('/', '\\');
                    if (name == "")
                        continue;

                    if (entries.FindAnyCasing(name) is { } other && other.Name != name)
                        m_caseSensitivity = CaseSensitivity.Sensitive;
                    entries.Set(new RemoteEntry(name, entry.IsFolder, entry.Size));
                }
                folder = entries;
            }
            catch (FolderMissingException) when (relative == "")
            {
                folder = null;
            }
        }, "list " + (relative == "" ? "the destination folder" : relative), cancel, true).ConfigureAwait(false);

        return m_folders[relative] = folder;
    }

    /// <summary>
    /// Creates a folder, and the ones above it, if it does not exist
    /// </summary>
    /// <param name="relative">The path below the destination folder, or an empty string for that folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns><c>true</c> if the folder was created</returns>
    private async Task<bool> EnsureFolder(string relative, CancellationToken cancel)
    {
        if (m_folders.TryGetValue(relative, out var folder) && folder != null)
            return false;

        await m_foldersLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await EnsureFolderLocked(relative, cancel).ConfigureAwait(false);
        }
        finally
        {
            m_foldersLock.Release();
        }
    }

    /// <summary>
    /// Creates a folder, and the ones above it, if it does not exist, while the lock is held
    /// </summary>
    /// <inheritdoc cref="EnsureFolder"/>
    private async Task<bool> EnsureFolderLocked(string relative, CancellationToken cancel)
    {
        if (await GetFolderLocked(relative, cancel).ConfigureAwait(false) != null)
            return false;

        RemoteFolder? parent = null;
        if (relative != "")
        {
            await EnsureFolderLocked(GetParent(relative), cancel).ConfigureAwait(false);
            parent = await GetFolderLocked(GetParent(relative), cancel).ConfigureAwait(false);
        }

        // A backend only creates the folder its url points at
        await WithBackend(GetFolderUrl(relative), async backend =>
        {
            // An object store has no folders, so it does not report the folder as missing, and
            // creating it would be a request to create the bucket
            if (relative != "" && await FolderExists(backend, cancel).ConfigureAwait(false))
                return;

            try
            {
                await backend.CreateFolderAsync(cancel).ConfigureAwait(false);
            }
            catch (FolderAreadyExistedException)
            {
                // Someone else created it, which is the desired outcome
            }
        }, "create the folder " + relative, cancel, false).ConfigureAwait(false);

        var name = GetName(relative);
        m_folders[relative] = new RemoteFolder(parent == null ? relative : Combine(parent.Path, name));
        parent?.Set(new RemoteEntry(name, true, -1));
        return true;
    }

    /// <summary>
    /// Runs a call on a backend that no other call uses, and tries again with a new backend if it fails
    /// </summary>
    /// <param name="url">The url of the backend</param>
    /// <param name="action">The call</param>
    /// <param name="description">What the call does, for the log</param>
    /// <param name="cancel">The cancellation token</param>
    /// <param name="canReuse">Whether the backend can be used for another call afterwards</param>
    private async Task WithBackend(string url, Func<IBackend, Task> action, string description, CancellationToken cancel, bool canReuse)
    {
        ExceptionDispatchInfo? refusal = null;
        await RetryHelper.Retry(async () =>
        {
            cancel.ThrowIfCancellationRequested();

            // Only the backends for the destination folder itself are used again
            var reuse = url == m_url && canReuse;
            if (!reuse || !m_idleBackends.TryTake(out var backend))
                backend = m_createBackend(url) ?? throw new UserInformationException($"The destination {Utility.Utility.GetUrlWithoutCredentials(url)} is not supported", "InvalidRestoreDestination");

            var succeeded = false;
            try
            {
                await action(backend).ConfigureAwait(false);
                succeeded = true;
                m_hasConnected = true;
            }
            // Once a call has succeeded the settings are right, and a refusal can be temporary,
            // such as for a token that expired or a server with too many connections
            catch (Exception ex) when (!m_hasConnected && m_isConnectionRefusal(ex))
            {
                refusal = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (reuse && succeeded)
                    m_idleBackends.Add(backend);
                else if (!ReferenceEquals(backend, m_backend))
                    backend.Dispose();
            }
        }, (ex, attempt) =>
        {
            if (!cancel.IsCancellationRequested && attempt <= m_retries)
                Logging.Log.WriteRetryMessage(LOGTAG, "RestoreDestinationRetry", ex, "Failed to {0}, attempt {1} of {2}: {3}", description, attempt, m_retries + 1, ex.Message);
        }, m_retries + 1, attempt => Utility.Utility.GetRetryDelay(m_retryDelay, attempt, m_exponentialBackoff), cancel).ConfigureAwait(false);

        refusal?.Throw();
    }

    /// <summary>
    /// Maps a path below <see cref="TargetDestination"/> to a path below the destination folder,
    /// with slashes between the parts. A path that leaves the folder is refused.
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The path below the destination folder, or an empty string for that folder</returns>
    private string ToRelativePath(string path)
        => TryGetRelativePath(path)
            ?? throw new UserInformationException($"Path traversal detected: {path} is outside {TargetDestination}", "RestorePathTraversal");

    /// <summary>
    /// Maps a path as <see cref="ToRelativePath"/> does, but returns <c>null</c> for a path that is refused
    /// </summary>
    /// <inheritdoc cref="ToRelativePath"/>
    private string? TryGetRelativePath(string path)
    {
        if (!Util.AppendDirSeparator(path).StartsWith(Util.AppendDirSeparator(TargetDestination), StringComparison.Ordinal))
            return null;

        var parts = path.Substring(TargetDestination.Length)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        // A backslash is part of a name on other systems than Windows, but a server can take it as a separator
        return parts.SelectMany(x => x.Split('\\')).Any(x => x is "." or "..")
            ? null
            : string.Join('/', parts);
    }

    /// <summary>
    /// Gets the folder that holds a path
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <returns>The path of the folder, or an empty string for the destination folder</returns>
    private static string GetParent(string relative)
        => relative.LastIndexOf('/') is var index and >= 0 ? relative.Substring(0, index) : "";

    /// <summary>
    /// Gets the last part of a path
    /// </summary>
    /// <param name="relative">The path below the destination folder</param>
    /// <returns>The name</returns>
    private static string GetName(string relative)
        => relative.Substring(relative.LastIndexOf('/') + 1);

    /// <summary>
    /// Adds a name to the path of a folder
    /// </summary>
    /// <param name="folder">The folder, or an empty string for the destination folder</param>
    /// <param name="name">The name</param>
    /// <returns>The path below the destination folder</returns>
    private static string Combine(string folder, string name)
        => folder == "" ? name : folder + "/" + name;

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var staged in m_staged.Values)
            staged.Dispose();
        m_staged.Clear();

        while (m_idleBackends.TryTake(out var backend))
            if (!ReferenceEquals(backend, m_backend))
                backend.Dispose();
        m_backend.Dispose();
        m_foldersLock.Dispose();
        m_caseSensitivityLock.Dispose();
    }
}
