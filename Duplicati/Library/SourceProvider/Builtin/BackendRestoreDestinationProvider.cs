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
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.SourceProvider;

/// <summary>
/// A restore destination that wraps a backend. A backend stores whole files, so each file is put
/// together in a temporary file and uploaded when it is committed.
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
    /// backend can answer that. A folder that does not exist is <c>null</c>.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, RemoteEntry>?> m_folders;
    /// <summary>
    /// Compares names the way the destination does
    /// </summary>
    private readonly StringComparer m_nameComparer;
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
    public BackendRestoreDestinationProvider(IFolderEnabledBackend backend, string url, IReadOnlyDictionary<string, string?> options, Func<string, IBackend?> createBackend)
    {
        m_backend = backend;
        m_url = url;
        m_createBackend = createBackend;
        m_idleBackends.Add(backend);

        m_nameComparer = backend.HasCaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        m_folders = new(m_nameComparer);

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

        await WithBackend(m_url, backend => backend.DeleteAsync(Combine(GetParent(relative), entry.Name), cancel), "delete " + relative, cancel).ConfigureAwait(false);
        (await GetFolder(GetParent(relative), cancel).ConfigureAwait(false))?.TryRemove(entry.Name, out _);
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
        }, "upload " + relative, cancel).ConfigureAwait(false);

        if (staged.LastModified != null && !keepsTime)
            Interlocked.Increment(ref m_skippedTimes);

        var name = GetName(relative);
        if (await GetFolder(parent, cancel).ConfigureAwait(false) is { } folder)
            folder[name] = new RemoteEntry(name, false, new FileInfo(staged.File.Name).Length);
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
        }, "download " + relative, cancel);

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
        return folder != null && folder.TryGetValue(GetName(relative), out var entry) && !entry.IsFolder ? entry : null;
    }

    /// <summary>
    /// Gets what a folder holds
    /// </summary>
    /// <param name="relative">The path below the destination folder, or an empty string for that folder</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The entries, or <c>null</c> if the folder does not exist</returns>
    private async Task<ConcurrentDictionary<string, RemoteEntry>?> GetFolder(string relative, CancellationToken cancel)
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
    private async Task<ConcurrentDictionary<string, RemoteEntry>?> GetFolderLocked(string relative, CancellationToken cancel)
    {
        if (m_folders.TryGetValue(relative, out var folder))
            return folder;

        // A folder is only listed when the folder above it has it, as the backends do not agree on
        // how to report a folder that does not exist
        if (relative != "")
        {
            var parent = await GetFolderLocked(GetParent(relative), cancel).ConfigureAwait(false);
            if (parent == null || !parent.TryGetValue(GetName(relative), out var entry) || !entry.IsFolder)
                return m_folders[relative] = null;
        }

        await WithBackend(m_url, async backend =>
        {
            var entries = new ConcurrentDictionary<string, RemoteEntry>(m_nameComparer);
            try
            {
                await foreach (var entry in ((IFolderEnabledBackend)backend).ListAsync(relative, cancel).ConfigureAwait(false))
                {
                    var name = entry.Name.Trim('/', '\\');
                    if (name != "")
                        entries[name] = new RemoteEntry(name, entry.IsFolder, entry.Size);
                }
                folder = entries;
            }
            catch (FolderMissingException) when (relative == "")
            {
                folder = null;
            }
        }, "list " + (relative == "" ? "the destination folder" : relative), cancel).ConfigureAwait(false);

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

        if (relative != "")
            await EnsureFolderLocked(GetParent(relative), cancel).ConfigureAwait(false);

        // A backend only creates the folder its url points at
        var url = m_url;
        if (relative != "")
        {
            var uri = new RelaxedUri(m_url);
            var basePath = uri.Path?.TrimEnd('/', '\\') ?? "";
            url = uri.SetPath(basePath == "" ? relative : basePath + "/" + relative).ToString();
        }

        await WithBackend(url, async backend =>
        {
            // An object store has no folders, so it does not report the folder as missing, and
            // creating it would be a request to create the bucket
            if (relative != "")
                try
                {
                    await backend.TestAsync(false, cancel).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex.GetBaseException() is FolderMissingException || ex is FolderMissingException)
                {
                }

            try
            {
                await backend.CreateFolderAsync(cancel).ConfigureAwait(false);
            }
            catch (FolderAreadyExistedException)
            {
                // Someone else created it, which is the desired outcome
            }
        }, "create the folder " + relative, cancel).ConfigureAwait(false);

        m_folders[relative] = new ConcurrentDictionary<string, RemoteEntry>(m_nameComparer);
        if (relative != "" && m_folders.TryGetValue(GetParent(relative), out var parent) && parent != null)
            parent[GetName(relative)] = new RemoteEntry(GetName(relative), true, -1);
        return true;
    }

    /// <summary>
    /// Runs a call on a backend that no other call uses, and tries again with a new backend if it fails
    /// </summary>
    /// <param name="url">The url of the backend</param>
    /// <param name="action">The call</param>
    /// <param name="description">What the call does, for the log</param>
    /// <param name="cancel">The cancellation token</param>
    private Task WithBackend(string url, Func<IBackend, Task> action, string description, CancellationToken cancel)
        => RetryHelper.Retry(async () =>
        {
            cancel.ThrowIfCancellationRequested();

            // Only the backends for the destination folder itself are used again
            var reuse = url == m_url;
            if (!reuse || !m_idleBackends.TryTake(out var backend))
                backend = m_createBackend(url) ?? throw new UserInformationException($"The destination {Utility.Utility.GetUrlWithoutCredentials(url)} is not supported", "InvalidRestoreDestination");

            var succeeded = false;
            try
            {
                await action(backend).ConfigureAwait(false);
                succeeded = true;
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
        }, m_retries + 1, attempt => Utility.Utility.GetRetryDelay(m_retryDelay, attempt, m_exponentialBackoff), cancel);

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
    }
}
