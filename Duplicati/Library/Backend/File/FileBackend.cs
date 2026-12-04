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

using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using System.Runtime.CompilerServices;
using Duplicati.StreamUtil;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend
{
    // ReSharper disable once UnusedMember.Global
    // This class is instantiated dynamically in the BackendLoader.
    /// <summary>
    /// The file backend implementation
    /// </summary>
    public class File : IBackend, IStreamingBackend, IQuotaEnabledBackend, IRenameEnabledBackend, IFolderEnabledBackend, ILinkEnabledBackend, IFolderDeleteEnabledBackend, IModificationTimeEnabledBackend, IFileInfoEnabledBackend
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<File>();
        /// <summary>
        /// The option key for the destination marker file
        /// </summary>
        private const string OPTION_DESTINATION_MARKER = "alternate-destination-marker";
        /// <summary>
        /// The option key for the alternate target paths
        /// </summary>
        private const string OPTION_ALTERNATE_PATHS = "alternate-target-paths";
        /// <summary>
        /// The option key for moving files instead of copying them
        /// </summary>
        private const string OPTION_MOVE_FILE = "use-move-for-put";
        /// <summary>
        /// The option key for linking downloaded files instead of copying them
        /// </summary>
        private const string OPTION_HARDLINK_GET = "use-hardlink-for-get";
        /// <summary>
        /// The option key for forcing reauthentication against the remote share
        /// </summary>
        private const string OPTION_FORCE_REAUTH = "force-smb-authentication";
        /// <summary>
        /// The option key for disabling length verification
        /// </summary>
        private const string OPTION_DISABLE_LENGTH_VERIFICATION = "disable-length-verification";
        /// <summary>
        /// The option key for disabling filename sanitization
        /// </summary>
        private const string OPTION_DISABLE_FILENAME_SANITIZATION = "disable-filename-sanitation";

        /// <summary>
        /// The path to the remote file storage (i.e., the directory where files are stored)
        /// </summary>
        private readonly string m_path;
        /// <summary>
        /// The username for authentication against the remote share
        /// </summary>
        private string? m_username;
        /// <summary>
        /// The password for authentication against the remote share
        /// </summary>
        private string? m_password;
        /// <summary>
        /// Flag to indicate if the file should be moved instead of copied
        /// </summary>
        private readonly bool m_moveFile;
        /// <summary>
        /// Flag to indicate if a downloaded file should be a hard link to the stored file instead of a copy
        /// </summary>
        private readonly bool m_hardlinkGet;
        /// <summary>
        /// Flag to indicate if the backend has already authenticated
        /// </summary>
        private bool m_hasAutenticated;
        /// <summary>
        /// Flag to indicate if the backend should force reauthentication
        /// </summary>
        private readonly bool m_forceReauth;
        /// <summary>
        /// Flag to indicate if the destination file length should be verified against the source file length
        /// </summary>
        private readonly bool m_verifyDestinationLength;
        /// <summary>
        /// Flag to indicate if filename sanitization is disabled
        /// </summary>
        private readonly bool m_disableFilenameSanitization;
        /// <summary>
        /// The timeout options for the backend operations
        /// </summary>
        private readonly TimeoutOptionsHelper.Timeouts m_timeouts;

        /// <summary>
        /// The system IO abstraction used for file operations
        /// </summary>
        private readonly ISystemIO systemIO = SystemIO.IO_OS;

        /// <summary>
        /// Unused constructor for dynamic loading purposes
        /// </summary>
        public File()
        {
            m_path = null!;
            m_timeouts = null!;
        }

        /// <summary>
        /// Constructs a file backend with the specified URL and options.
        /// </summary>
        /// <param name="url">The url to the remote file storage</param>
        /// <param name="options">The options for the file backend</param>
        public File(string url, Dictionary<string, string?> options)
            : this(url, options, SystemIO.IO_OS)
        {
        }

        /// <summary>
        /// Constructs a file backend that uses the given file system, so tests can stand in for a share that stops answering.
        /// </summary>
        /// <param name="url">The url to the remote file storage</param>
        /// <param name="options">The options for the file backend</param>
        /// <param name="systemIO">The file system to use</param>
        internal File(string url, Dictionary<string, string?> options, ISystemIO systemIO)
        {
            this.systemIO = systemIO;
            var uri = new Utility.RelaxedUri(url);
            var path = uri.HostAndPath;
            var auth = AuthOptionsHelper.Parse(options, uri.Username, uri.Password);
            m_timeouts = TimeoutOptionsHelper.Parse(options);
            m_username = auth.Username;
            m_password = auth.Password;

            if (!Path.IsPathRooted(path))
                path = systemIO.PathGetFullPath(path);

            var altPaths = options.GetValueOrDefault(OPTION_ALTERNATE_PATHS);
            var markerfile = options.GetValueOrDefault(OPTION_DESTINATION_MARKER);
            // A marker alone guards the one path, such as a mount point that exists while the share is not mounted
            if (!string.IsNullOrWhiteSpace(altPaths) || !string.IsNullOrWhiteSpace(markerfile))
            {
                List<string> paths =
                [
                    path,
                    .. (altPaths ?? "").Split(new string[] {Path.PathSeparator.ToString() }, StringSplitOptions.RemoveEmptyEntries),
                ];

                //On windows we expand the drive letter * to all drives
                if (OperatingSystem.IsWindows())
                {
                    var drives = DriveInfo.GetDrives();
                    for (var i = 0; i < paths.Count; i++)
                    {
                        if (paths[i].StartsWith("*:", StringComparison.Ordinal))
                        {
                            var rpl_path = paths[i].Substring(1);
                            paths.RemoveAt(i);
                            i--;
                            foreach (var di in drives)
                                paths.Insert(++i, di.Name[0] + rpl_path);
                        }
                    }
                }

                //If there is a marker file, we do not allow the primary target path
                // to be accepted, unless it contains the marker file
                if (!string.IsNullOrWhiteSpace(markerfile))
                    path = null;

                foreach (string p in paths)
                {
                    try
                    {
                        if (systemIO.DirectoryExists(p) && (markerfile == null || systemIO.FileExists(systemIO.PathCombine(p, markerfile))))
                        {
                            path = p;
                            break;
                        }
                    }
                    catch
                    {
                    }
                }

                if (string.IsNullOrWhiteSpace(path))
                    throw new UserInformationException(Strings.FileBackend.NoDestinationWithMarkerFileError(markerfile, paths.ToArray()), "NoDestinationWithMarker");
            }

            m_path = path;
            m_moveFile = Utility.Utility.ParseBoolOption(options, OPTION_MOVE_FILE);
            m_hardlinkGet = Utility.Utility.ParseBoolOption(options, OPTION_HARDLINK_GET);
            m_forceReauth = Utility.Utility.ParseBoolOption(options, OPTION_FORCE_REAUTH);
            m_verifyDestinationLength = !Utility.Utility.ParseBoolOption(options, OPTION_DISABLE_LENGTH_VERIFICATION);
            m_disableFilenameSanitization = Utility.Utility.ParseBoolOption(options, OPTION_DISABLE_FILENAME_SANITIZATION);
            m_hasAutenticated = false;
        }

        /// <summary>
        /// Pre-authenticates against the remote share if necessary.
        /// </summary>
        private void PreAuthenticate()
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                if (!string.IsNullOrEmpty(m_username) && m_password != null && !m_hasAutenticated)
                {
                    Win32.PreAuthenticate(m_path, m_username, m_password, m_forceReauth);
                    m_hasAutenticated = true;
                }
            }
            catch
            { }
        }

        /// <summary>
        /// Sanitizes the filenames if filename sanitization is enabled.
        /// </summary>
        /// <param name="filename">The filename to sanitize</param>
        /// <returns>The sanitized filename</returns>
        private string SanitizeFilename(string filename)
        {
            if (m_disableFilenameSanitization)
                return filename;

            // Trim null characters due to issue with Sharepoint mounted folders
            return filename.Trim('\0');
        }

        /// <summary>
        /// Gets the remote path for the specified file.
        /// </summary>
        /// <param name="remotename">The remote filename</param>
        /// <returns>The remote path for the specified file</returns>
        private string GetRemoteName(string remotename)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(m_path))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            return systemIO.PathCombine(m_path, SanitizeFilename(remotename));
        }

        #region IBackendInterface Members

        /// <inheritdoc />
        public string DisplayName => Strings.FileBackend.DisplayName;

        /// <inheritdoc />
        public virtual string ProtocolKey => "file";

        /// <inheritdoc/>
        // The local filesystem follows the operating system, which is the default
        public bool HasCaseSensitivePaths => false;

        // Moving and linking work on whole files, so both need the file-based transfers
        public bool SupportsStreaming => !m_moveFile && !m_hardlinkGet;

        /// <inheritdoc />
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            PreAuthenticate();

            await foreach (var entry in ReadFolderAsync(m_path, cancelToken).ConfigureAwait(false))
                yield return entry;
        }

        /// <summary>
        /// The largest number of entries read from a folder in one timed call
        /// </summary>
        internal const int LIST_CHUNK_SIZE = 1000;

        /// <summary>
        /// Reads the entries of a folder in chunks, where each chunk is read within the list timeout.
        /// The folder is read on another thread than the one that waits for it, as a read from a share
        /// that stops answering cannot be interrupted, and only one chunk is held in memory at a time.
        /// </summary>
        /// <param name="folder">The folder to read</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The entries of the folder</returns>
        private async IAsyncEnumerable<IFileEntry> ReadFolderAsync(string folder, [EnumeratorCancellation] CancellationToken cancelToken)
        {
            // The folder checks are part of the first chunk, so they are within the timeout as well
            var reader = new FolderChunkReader(() =>
            {
                if (!systemIO.DirectoryExists(m_path))
                    throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));
                if (folder != m_path && !systemIO.DirectoryExists(folder))
                    throw new FolderMissingException(Strings.FileBackend.FolderMissingError(folder));

                return systemIO.EnumerateFileEntries(folder).GetEnumerator();
            });

            // A slow share that still answers gets a short chunk instead of a timeout
            var chunkTime = m_timeouts.ListTimeout / 2;

            try
            {
                while (!reader.Completed)
                {
                    var chunk = await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancelToken, _ => reader.ReadChunk(LIST_CHUNK_SIZE, chunkTime)).ConfigureAwait(false);

                    foreach (var entry in chunk)
                        yield return new FileEntry(SanitizeFilename(entry.Name), entry.Size, entry.LastAccess, entry.LastModification, entry.IsFolder, entry.IsArchived);
                }
            }
            finally
            {
                reader.Close();
            }
        }

        /// <summary>
        /// Reads a folder in chunks. A read that was given up on a timeout keeps running,
        /// so the reader keeps track of who closes the folder: the read if one is running, otherwise the caller.
        /// </summary>
        private sealed class FolderChunkReader
        {
            private const int IDLE = 0;
            private const int READING = 1;
            private const int CLOSED = 2;

            private readonly Func<IEnumerator<IFileEntry>> m_open;
            private IEnumerator<IFileEntry>? m_enumerator;
            private int m_state = IDLE;
            private volatile bool m_completed;

            /// <summary>
            /// Creates a reader
            /// </summary>
            /// <param name="open">The call that opens the folder; it runs as part of the first chunk</param>
            public FolderChunkReader(Func<IEnumerator<IFileEntry>> open)
            {
                m_open = open;
            }

            /// <summary>
            /// True when the last entry of the folder has been read
            /// </summary>
            public bool Completed => m_completed;

            /// <summary>
            /// Reads the next entries of the folder
            /// </summary>
            /// <param name="maxCount">The largest number of entries to read</param>
            /// <param name="maxTime">The time after which the entries read so far are returned</param>
            /// <returns>The entries; at least one unless the folder has no more</returns>
            public List<IFileEntry> ReadChunk(int maxCount, TimeSpan maxTime)
            {
                var chunk = new List<IFileEntry>();

                // The caller gave up before the read started
                if (Interlocked.CompareExchange(ref m_state, READING, IDLE) != IDLE)
                    return chunk;

                try
                {
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    m_enumerator ??= m_open();

                    while (true)
                    {
                        if (!m_enumerator.MoveNext())
                        {
                            m_completed = true;
                            break;
                        }

                        chunk.Add(m_enumerator.Current);
                        if (chunk.Count >= maxCount || started.Elapsed >= maxTime)
                            break;
                    }

                    return chunk;
                }
                finally
                {
                    // The caller gave up while the folder was read, so nobody else closes it
                    if (Interlocked.CompareExchange(ref m_state, IDLE, READING) != READING)
                        m_enumerator?.Dispose();
                }
            }

            /// <summary>
            /// Closes the folder, or leaves it to a read that is still running
            /// </summary>
            public void Close()
            {
                if (Interlocked.Exchange(ref m_state, CLOSED) == IDLE)
                    m_enumerator?.Dispose();
            }
        }

        /// <summary>
        /// Resolves a relative sub-path (using '/' or the OS separator) against the
        /// backend root <see cref="m_path"/>, returning the canonicalized absolute
        /// filesystem path. The path is constrained to remain within the backend root:
        /// segments that would escape it (<c>..</c>, absolute paths, or alternate
        /// roots) are rejected to prevent directory traversal outside the configured
        /// destination via backend-supplied or caller-supplied names.
        /// </summary>
        /// <param name="subPath">The relative sub-path to resolve; null/empty/whitespace returns the backend root.</param>
        /// <returns>The canonicalized absolute path under <see cref="m_path"/>.</returns>
        /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="subPath"/> would resolve to a path outside the backend root.</exception>
        private string ResolveContainedPath(string? subPath)
        {
            if (string.IsNullOrWhiteSpace(subPath))
                return m_path;

            // Reject absolute or alternate-rooted paths before joining, since
            // Path.Combine would replace m_path with them rather than append.
            // On Windows a path like "C:\x" or "\x" is rooted; on Unix "/x" is.
            if (System.IO.Path.IsPathRooted(subPath))
                throw new DirectoryNotFoundException($"Refusing to resolve rooted path outside backend root: {subPath}");

            // Normalize separators and trim leading/trailing separators, then reject
            // any ".." segment. Path.Combine does not collapse "..", so a segment of
            // ".." would resolve above m_path; rejecting it (rather than relying on a
            // post-canonicalization check) keeps the intent explicit and cross-platform.
            var sep = System.IO.Path.DirectorySeparatorChar;
            var altSep = System.IO.Path.AltDirectorySeparatorChar;
            var normalized = subPath.Replace(altSep, sep).Trim(sep);
            var segments = normalized.Split(sep);
            foreach (var segment in segments)
                if (segment == "..")
                    throw new DirectoryNotFoundException($"Refusing to resolve path containing a parent-directory segment ('..') outside backend root: {subPath}");

            var combined = systemIO.PathCombine(m_path, normalized);

            // Final containment guard: canonicalize both sides and verify the result
            // remains under the backend root. This catches any remaining edge cases
            // (e.g. symlinks resolved by the OS, or future path shapes).
            var fullCombined = systemIO.PathGetFullPath(combined);
            var fullRoot = systemIO.PathGetFullPath(m_path);
            if (!fullCombined.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new DirectoryNotFoundException($"Refusing to resolve path outside backend root: {subPath}");

            return combined;
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<IFileEntry> ListAsync(string? path, [EnumeratorCancellation] CancellationToken cancelToken)
        {
            PreAuthenticate();

            // Resolve the folder to list: the backend root when path is null/empty,
            // otherwise the subfolder joined onto the backend root. ResolveContainedPath
            // constrains the result to remain within the backend root (rejecting ".."
            // and absolute paths) so a caller-supplied or backend-supplied name cannot
            // list outside the configured destination.
            var listPath = ResolveContainedPath(path);

            await foreach (var entry in ReadFolderAsync(listPath, cancelToken).ConfigureAwait(false))
                yield return entry;
        }

        /// <inheritdoc />
        public Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(m_path))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            // ResolveContainedPath constrains the result to remain within the backend
            // root (rejecting ".." and absolute paths) so a caller-supplied or
            // backend-supplied name cannot stat outside the configured destination.
            var fullPath = ResolveContainedPath(SanitizeFilename(path));

            if (systemIO.FileExists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                return Task.FromResult<IFileEntry?>(new FileEntry(SanitizeFilename(fi.Name), fi.Length, fi.LastAccessTime, fi.LastWriteTime, false, (fi.Attributes & System.IO.FileAttributes.Archive) != 0));
            }

            if (systemIO.DirectoryExists(fullPath))
            {
                var di = new DirectoryInfo(fullPath);
                return Task.FromResult<IFileEntry?>(new FileEntry(SanitizeFilename(di.Name), 0, di.LastAccessTime, di.LastWriteTime, true, false));
            }

            return Task.FromResult<IFileEntry?>(null);
        }

#if DEBUG_RETRY
        /// <inheritdoc />
        public async Task Put(string remotename, System.IO.Stream stream, CancellationToken cancelToken)
        {
            try
            {
                using(var writestream = systemIO.FileCreate(GetRemoteName(remotename)))
                {
                    if (Random.Shared.NextDouble() > 0.6666)
                        throw new Exception("Random upload failure");
                    await Utility.Utility.CopyStreamAsync(stream, writestream, cancelToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }

        }
#else
        /// <inheritdoc />
        public async Task PutAsync(string targetFilename, Stream sourceStream, CancellationToken cancelToken)
        {
            try
            {
                string targetFilePath = GetRemoteName(targetFilename);
                long copiedBytes = 0;
                using (var targetStream = systemIO.FileCreate(targetFilePath))
                using (var timeoutStream = targetStream.ObserveWriteTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call))
                    copiedBytes = await Utility.Utility.CopyStreamAsync(sourceStream, timeoutStream, true, cancelToken).ConfigureAwait(false);

                VerifyMatchingSize(targetFilePath, sourceStream, copiedBytes);
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }

        }
#endif

        /// <inheritdoc />
        public async Task PutAsync(string targetFilename, Stream sourceStream, DateTime lastModifiedUtc, CancellationToken cancelToken)
        {
            await PutAsync(targetFilename, sourceStream, cancelToken).ConfigureAwait(false);
            try
            {
                systemIO.FileSetLastWriteTimeUtc(GetRemoteName(targetFilename), lastModifiedUtc.Kind == DateTimeKind.Local ? lastModifiedUtc.ToUniversalTime() : lastModifiedUtc);
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }
        }

        /// <summary>
        /// Opens a remote file for reading within the read-write timeout. A share can stop answering
        /// while the file is opened, which on a WebDAV drive is also when the file is downloaded.
        /// </summary>
        /// <param name="remotename">The remote filename</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The opened file</returns>
        private async Task<Stream> OpenReadWithTimeoutAsync(string remotename, CancellationToken cancelToken)
        {
            var open = Task.Run(() => (Stream)systemIO.FileOpenRead(GetRemoteName(remotename)));
            try
            {
                return await Utility.Utility.WithTimeout(m_timeouts.ReadWriteTimeout, cancelToken, _ => open).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // The open is left to finish on its own; close the file if it does
                _ = open.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
                throw;
            }
        }

        /// <inheritdoc />
        public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            try
            {
                // FileOpenRead has flags System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read
                using (var readstream = await OpenReadWithTimeoutAsync(remotename, cancelToken).ConfigureAwait(false))
                using (var timeoutStream = readstream.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call))
                    await Utility.Utility.CopyStreamAsync(timeoutStream, stream, true, cancelToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }

        }

        /// <inheritdoc />
        public Task PutAsync(string targetFilename, string sourceFilePath, CancellationToken cancelToken)
        {
            try
            {
                string targetFilePath = GetRemoteName(targetFilename);
                if (m_moveFile)
                {
                    if (systemIO.FileExists(targetFilePath))
                        systemIO.FileDelete(targetFilePath);

                    var sourceFileInfo = new FileInfo(sourceFilePath);
                    var sourceFileLength = sourceFileInfo.Exists ? (long?)sourceFileInfo.Length : null;

                    systemIO.FileMove(sourceFilePath, targetFilePath);
                    if (m_verifyDestinationLength)
                        VerifyMatchingSize(targetFilePath, null, sourceFileLength);
                }
                else
                {
                    systemIO.FileCopy(sourceFilePath, targetFilePath, true);
                    if (m_verifyDestinationLength)
                        VerifyMatchingSize(targetFilePath, sourceFilePath);
                }

                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }

        }

        /// <inheritdoc />
        public Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            try
            {
                var source = GetRemoteName(remotename);
                if (!m_hardlinkGet || !TryCreateHardLink(source, filename))
                    systemIO.FileCopy(source, filename, true);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }
        }

        /// <summary>
        /// Replaces the target file with a hard link to the source file.
        /// </summary>
        /// <param name="source">The stored file</param>
        /// <param name="target">The file to replace with the link</param>
        /// <returns>True if the link was created; false if the caller should copy instead</returns>
        private bool TryCreateHardLink(string source, string target)
        {
            try
            {
                // Neither CreateHardLink nor link() overwrites an existing file
                if (systemIO.FileExists(target))
                    systemIO.FileDelete(target);

                var created = OperatingSystem.IsWindows()
                    ? CreateHardLinkW(target, source, IntPtr.Zero)
                    : Mono.Unix.Native.Syscall.link(source, target) == 0;

                if (!created)
                    Logging.Log.WriteVerboseMessage(LOGTAG, "HardLinkFailed", null, "Could not link {0} to {1}, copying it instead", target, source);
                return created;
            }
            catch (Exception ex)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "HardLinkFailed", ex, "Could not link {0} to {1}, copying it instead", target, source);
                return false;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        /// <inheritdoc />
        public async Task DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, _
                => systemIO.FileDelete(GetRemoteName(remotename))
            ).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<IFileEntry?> GetFileInfoAsync(string remotename, CancellationToken cancelToken)
            => await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, _ =>
            {
                var path = GetRemoteName(remotename);
                if (!systemIO.FileExists(path))
                    return (IFileEntry?)null;

                var fi = new FileInfo(path);
                return new FileEntry(remotename, fi.Length, fi.LastAccessTime, fi.LastWriteTime, false, (fi.Attributes & System.IO.FileAttributes.Archive) != 0);
            }).ConfigureAwait(false);

        /// <inheritdoc />
        public IList<ICommandLineArgument> SupportedCommands
        {
            get
            {
                var lst = new List<ICommandLineArgument>();
                if (OperatingSystem.IsWindows())
                    lst.AddRange([
                        .. AuthOptionsHelper.GetOptions(),
                        new CommandLineArgument(OPTION_FORCE_REAUTH, CommandLineArgument.ArgumentType.Boolean, Strings.FileBackend.ForceReauthShort, Strings.FileBackend.ForceReauthLong)
                    ]);

                lst.AddRange([
                    new CommandLineArgument(OPTION_DESTINATION_MARKER, CommandLineArgument.ArgumentType.String, Strings.FileBackend.AlternateDestinationMarkerShort, Strings.FileBackend.AlternateDestinationMarkerLong(OPTION_ALTERNATE_PATHS)),
                    new CommandLineArgument(OPTION_ALTERNATE_PATHS, CommandLineArgument.ArgumentType.Path, Strings.FileBackend.AlternateTargetPathsShort, Strings.FileBackend.AlternateTargetPathsLong(OPTION_DESTINATION_MARKER, System.IO.Path.PathSeparator)),
                    new CommandLineArgument(OPTION_MOVE_FILE, CommandLineArgument.ArgumentType.Boolean, Strings.FileBackend.UseMoveForPutShort, Strings.FileBackend.UseMoveForPutLong),
                    new CommandLineArgument(OPTION_HARDLINK_GET, CommandLineArgument.ArgumentType.Boolean, Strings.FileBackend.UseHardlinkForGetShort, Strings.FileBackend.UseHardlinkForGetLong),
                    new CommandLineArgument(OPTION_DISABLE_LENGTH_VERIFICATION, CommandLineArgument.ArgumentType.Boolean, Strings.FileBackend.DisableLengthVerificationShort, Strings.FileBackend.DisableLengthVerificationLong),
                    new CommandLineArgument(OPTION_DISABLE_FILENAME_SANITIZATION, CommandLineArgument.ArgumentType.Boolean, Strings.FileBackend.DisableFilenameSanitizationShort, Strings.FileBackend.DisableFilenameSanitizationLong),
                    .. TimeoutOptionsHelper.GetOptions()
                ]);

                return lst;
            }
        }

        /// <inheritdoc />
        public string Description => Strings.FileBackend.Description;

        /// <inheritdoc />
        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => this.TestBackendAsync(alsoWrite, cancelToken);

        /// <inheritdoc />
        public async Task CreateFolderAsync(CancellationToken cancelToken)
        {
            if (systemIO.DirectoryExists(m_path))
                throw new FolderAreadyExistedException();

            await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, _
                => systemIO.DirectoryCreate(m_path)
            ).ConfigureAwait(false);
        }

        #endregion

        #region IDisposable Members

        /// <inheritdoc />
        public void Dispose()
        {
            m_username = null;
            m_password = null;
        }

        #endregion

        /// <summary>
        /// Maps System.IO exceptions to Duplicati specific exceptions.
        /// </summary>
        /// <param name="ex">The exception to map.</param>
        private static void MapException(Exception ex)
        {
            if (ex is DirectoryNotFoundException)
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(ex.Message), ex);
            if (ex is FileNotFoundException)
                throw new FileMissingException(Strings.FileBackend.FileNotFoundError(ex.Message), ex);
        }

        /// <inheritdoc />
        public virtual Task<IQuotaInfo?> GetQuotaInfoAsync(CancellationToken cancelToken)
        {
            var spaceInfo = Utility.Utility.GetFreeSpaceForPath(m_path);
            if (spaceInfo != null)
                return Task.FromResult<IQuotaInfo?>(new QuotaInfo(spaceInfo.Value.TotalSpace, spaceInfo.Value.FreeSpace));

            return Task.FromResult<IQuotaInfo?>(null);
        }

        /// <inheritdoc />
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(Array.Empty<string>());

        /// <inheritdoc />
        public Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
        {
            var source = GetRemoteName(oldname);
            var target = GetRemoteName(newname);
            if (systemIO.FileExists(target))
                systemIO.FileDelete(target);
            systemIO.FileMove(source, target);

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task CreateHardLinkAsync(string existingName, string targetName, CancellationToken cancellationToken)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(m_path))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            // Both names come from the caller and are resolved under the backend root, so
            // a link can neither read from nor write to a place outside the destination.
            var source = ResolveContainedPath(SanitizeFilename(existingName));
            var target = ResolveContainedPath(SanitizeFilename(targetName));

            try
            {
                await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancellationToken, _
                    => systemIO.FileCreateHardLink(source, target)
                ).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MapException(ex);
                throw;
            }
        }

        /// <inheritdoc />
        public async Task DeleteFolderRecursiveAsync(string path, CancellationToken cancellationToken)
        {
            PreAuthenticate();

            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Refusing to delete the backend root folder", nameof(path));

            var folder = ResolveContainedPath(SanitizeFilename(path));
            if (string.Equals(systemIO.PathGetFullPath(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar), systemIO.PathGetFullPath(m_path).TrimEnd(System.IO.Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("Refusing to delete the backend root folder", nameof(path));
            if (!systemIO.DirectoryExists(folder))
                return;

            await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancellationToken, _
                => systemIO.DirectoryDelete(folder, true)
            ).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that the target file size matches the source file size.
        /// </summary>
        /// <param name="targetFilePath">The path to the target file</param>
        /// <param name="sourceFilePath"> The path to the source file</param>
        private static void VerifyMatchingSize(string targetFilePath, string sourceFilePath)
        {
            try
            {
                var targetFileInfo = new FileInfo(targetFilePath);
                if (!targetFileInfo.Exists)
                    throw new FileMissingException($"Target file does not exist. Target: {targetFilePath}");

                var sourceFileInfo = new FileInfo(sourceFilePath);
                if (!sourceFileInfo.Exists)
                    throw new FileMissingException($"Source file does not exist. Source: {sourceFilePath}");

                if (targetFileInfo.Length != sourceFileInfo.Length)
                    throw new FileMissingException($"Target file size ({targetFileInfo.Length:n0}) is different from source file size ({sourceFileInfo.Length:n0}). Target: {targetFilePath}");
            }
            catch
            {
                try { System.IO.File.Delete(targetFilePath); } catch { }
                throw;
            }
        }

        /// <summary>
        /// Verifies that the target file size matches the source stream length or expected length.
        /// </summary>
        /// <param name="targetFilePath">The path to the target file</param>
        /// <param name="sourceStream">The source stream to check the length against</param>
        /// <param name="expectedLength">The expected length of the file</param>
        private static void VerifyMatchingSize(string targetFilePath, Stream? sourceStream, long? expectedLength)
        {
            try
            {
                var targetFileInfo = new FileInfo(targetFilePath);
                if (!targetFileInfo.Exists)
                    throw new FileMissingException($"Target file does not exist. Target: {targetFilePath}");

                bool isStreamPostion = false;
                long? sourceStreamLength = sourceStream == null ? null : Utility.Utility.GetStreamLength(sourceStream, out isStreamPostion);

                if (sourceStreamLength.HasValue && targetFileInfo.Length != sourceStreamLength.Value)
                    throw new FileMissingException($"Target file size ({targetFileInfo.Length:n0}) is different from the source length ({sourceStreamLength.Value:n0}){(isStreamPostion ? " - ending stream position" : "")}. Target: {targetFilePath}");

                if (expectedLength.HasValue && targetFileInfo.Length != expectedLength.Value)
                    throw new FileMissingException($"Target file size ({targetFileInfo.Length:n0}) is different from the expected length ({expectedLength.Value:n0}). Target: {targetFilePath}");
            }
            catch
            {
                try { System.IO.File.Delete(targetFilePath); }
                catch { }
                throw;
            }
        }
    }
}
