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
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mono.Unix.Native;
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
        /// Flag that keeps the warning about permissions of uploaded files to one per backend instance
        /// </summary>
        private int m_movePermissionWarningLogged;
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
                        if (systemIO.DirectoryExists(new PathString(p)) && (markerfile == null || systemIO.FileExists(new PathString(systemIO.PathCombine(p, markerfile)))))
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
        /// Gets the remote path for the specified file. The name can come from the local
        /// database or from another storage, so it is resolved under the backend root: a
        /// rooted name or a name with a ".." segment cannot read, write, delete or rename
        /// a file outside the configured destination.
        /// </summary>
        /// <param name="remotename">The remote filename</param>
        /// <returns>The remote path for the specified file</returns>
        private string GetRemoteName(string remotename)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(new PathString(m_path)))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            if (string.IsNullOrWhiteSpace(remotename))
                throw new ArgumentException("The remote filename is empty", nameof(remotename));

            return ResolveContainedPath(SanitizeFilename(remotename));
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

            var res = await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancelToken, _ =>
            {
                if (!systemIO.DirectoryExists(new PathString(m_path)))
                    throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

                return ReadFolder(m_path);
            }).ConfigureAwait(false);

            foreach (var entry in res)
                yield return entry;
        }

        /// <summary>
        /// Reads all entries of a folder. The entries are read here rather than when they are returned,
        /// so a share that stops answering is caught by the timeout around the call.
        /// </summary>
        /// <param name="folder">The folder to read</param>
        /// <returns>The entries of the folder</returns>
        private List<IFileEntry> ReadFolder(string folder)
            => systemIO.EnumerateFileEntries(new PathString(folder))
                .Select(entry => (IFileEntry)new FileEntry(SanitizeFilename(entry.Name), entry.Size, entry.LastAccess, entry.LastModification, entry.IsFolder, entry.IsArchived))
                .ToList();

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
            // (e.g. future path shapes). Links are not resolved, so a link that is
            // placed in the destination folder is followed, as it is for the root itself.
            // The root is compared with a separator at the end, so a folder next to the
            // root with a name that starts with the name of the root is not inside it.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var fullCombined = systemIO.PathGetFullPath(combined);
            var fullRoot = systemIO.PathGetFullPath(m_path).TrimEnd(sep, altSep);
            if (!string.Equals(fullCombined.TrimEnd(sep, altSep), fullRoot, comparison) && !fullCombined.StartsWith(fullRoot + sep, comparison))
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

            var res = await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancelToken, _ =>
            {
                if (!systemIO.DirectoryExists(new PathString(m_path)))
                    throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));
                if (!systemIO.DirectoryExists(new PathString(listPath)))
                    throw new FolderMissingException(Strings.FileBackend.FolderMissingError(listPath));

                return ReadFolder(listPath);
            }).ConfigureAwait(false);

            foreach (var entry in res)
                yield return entry;
        }

        /// <inheritdoc />
        public Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(new PathString(m_path)))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            // ResolveContainedPath constrains the result to remain within the backend
            // root (rejecting ".." and absolute paths) so a caller-supplied or
            // backend-supplied name cannot stat outside the configured destination.
            var fullPath = ResolveContainedPath(SanitizeFilename(path));

            if (systemIO.FileExists(new PathString(fullPath)))
            {
                var fi = new FileInfo(fullPath);
                return Task.FromResult<IFileEntry?>(new FileEntry(SanitizeFilename(fi.Name), fi.Length, fi.LastAccessTime, fi.LastWriteTime, false, (fi.Attributes & System.IO.FileAttributes.Archive) != 0));
            }

            if (systemIO.DirectoryExists(new PathString(fullPath)))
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
                using (var targetStream = systemIO.FileCreate(new PathString(targetFilePath)))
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
                systemIO.FileSetLastWriteTimeUtc(new PathString(GetRemoteName(targetFilename)), lastModifiedUtc.Kind == DateTimeKind.Local ? lastModifiedUtc.ToUniversalTime() : lastModifiedUtc);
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
            var open = Task.Run(() => (Stream)systemIO.FileOpenRead(new PathString(GetRemoteName(remotename))));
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
                    if (systemIO.FileExists(new PathString(targetFilePath)))
                        systemIO.FileDelete(new PathString(targetFilePath));

                    var sourceFileInfo = new FileInfo(sourceFilePath);
                    var sourceFileLength = sourceFileInfo.Exists ? (long?)sourceFileInfo.Length : null;

                    if (OperatingSystem.IsWindows())
                        MoveToDestinationWindows(sourceFilePath, targetFilePath);
                    else
                        MoveToDestinationUnix(sourceFilePath, targetFilePath);
                    if (m_verifyDestinationLength)
                        VerifyMatchingSize(targetFilePath, null, sourceFileLength);
                }
                else
                {
                    // On Windows a copy gets the permissions of the folder. Elsewhere it gets the mode of the
                    // source, so the file is written to the destination, as a streamed upload does
                    if (OperatingSystem.IsWindows())
                        systemIO.FileCopy(new PathString(sourceFilePath), new PathString(targetFilePath), true);
                    else
                        WriteToDestination(sourceFilePath, targetFilePath);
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

        /// <summary>
        /// Logs that a file that was moved to the destination did not get the permissions that a file written
        /// there gets. Temporary files can only be read by the current user, and a move keeps that.
        /// The file is already in place, so the upload is not failed.
        /// </summary>
        /// <param name="path">The path of the file in the destination</param>
        /// <param name="ex">Why the permissions were not changed</param>
        private void LogPermissionsNotApplied(string path, Exception ex)
        {
            if (System.Threading.Interlocked.Exchange(ref m_movePermissionWarningLogged, 1) == 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "MovedFilePermissionsNotInherited", ex, "Failed to give the file \"{0}\" the permissions of the destination folder, so it may only be readable by the current user: {1}", path, ex.Message);
        }

        /// <summary>
        /// Moves a file to the destination on Windows, and makes it take its permissions from the folder.
        /// A move inside a volume keeps the permissions of a temporary file.
        /// </summary>
        /// <param name="source">The path of the file to move</param>
        /// <param name="target">The path of the file in the destination</param>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private void MoveToDestinationWindows(string source, string target)
        {
            var windowsIO = new SystemIOWindows();

            // The file is opened before it is moved, and its permissions are changed through the handle.
            // A change by path could be sent to another file by a user that can write to the destination.
            FileStream? moved = null;
            Exception? openError = null;
            try { moved = windowsIO.FileOpenForPermissionChange(new PathString(source)); }
            catch (Exception ex) { openError = ex; }

            using (moved)
            {
                systemIO.FileMove(new PathString(source), new PathString(target));
                try
                {
                    // A move to another volume is a copy, and the handle is then to the temporary file that
                    // was deleted, where the change has no effect
                    if (moved != null)
                        windowsIO.FileSetPermissionInherited(moved, new PathString(Path.GetDirectoryName(target) ?? m_path));
                    else if (new FileInfo(target).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access).AreAccessRulesProtected)
                        throw new IOException("The file could not be opened before it was moved", openError);
                }
                catch (Exception ex)
                {
                    LogPermissionsNotApplied(target, ex);
                }
            }
        }

        /// <summary>
        /// Moves a file to the destination on Linux and macOS, and gives it the permissions of a new file there.
        /// A move inside a filesystem keeps the mode of a temporary file.
        /// </summary>
        /// <param name="source">The path of the file to move</param>
        /// <param name="target">The path of the file in the destination</param>
        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private void MoveToDestinationUnix(string source, string target)
        {
            // The file is opened before it is moved, without following a link, and its permissions are changed
            // through the descriptor. A change by path follows a link, so a user that can write to the
            // destination could put a link in place of the file, and have the permissions of another file changed.
            var fd = Syscall.open(source, OpenFlags.O_RDONLY | OpenFlags.O_NOFOLLOW);
            var openError = fd < 0 ? Stdlib.GetLastError() : default;
            try
            {
                if (Syscall.rename(source, target) != 0)
                {
                    var renameError = Stdlib.GetLastError();
                    if (renameError == Errno.EXDEV)
                    {
                        // A move to another filesystem is a copy, and the copy would get the mode of the temporary file
                        WriteToDestination(source, target);
                        systemIO.FileDelete(new PathString(source));
                        return;
                    }

                    // The framework reports what is wrong, or handles a path that cannot be passed as text
                    systemIO.FileMove(new PathString(source), new PathString(target));
                    LogPermissionsNotApplied(target, new IOException($"The file could not be moved directly: {renameError}"));
                    return;
                }

                try
                {
                    if (fd < 0)
                        throw new IOException($"The file could not be opened before it was moved: {openError}");
                    ApplyNewFilePermissions(fd, Path.GetDirectoryName(target) is { Length: > 0 } folder ? folder : m_path);
                }
                catch (Exception ex)
                {
                    LogPermissionsNotApplied(target, ex);
                }
            }
            finally
            {
                if (fd >= 0)
                    Syscall.close(fd);
            }
        }

        /// <summary>
        /// Writes the data of a file to a file in the destination, which gets the permissions of a new file
        /// if it is created, as with a streamed upload
        /// </summary>
        /// <param name="source">The path of the file to read</param>
        /// <param name="target">The path of the file in the destination</param>
        private void WriteToDestination(string source, string target)
        {
            using (var input = systemIO.FileOpenRead(new PathString(source)))
            using (var output = systemIO.FileCreate(new PathString(target)))
                Utility.Utility.CopyStream(input, output);
        }

        /// <summary>
        /// The mode of a temporary file, which only the owner can read and write
        /// </summary>
        private const UnixFileMode OWNER_ONLY_MODE = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        /// <summary>
        /// The extended attribute that holds the access control list of a file on Linux
        /// </summary>
        private const string POSIX_ACL_ATTRIBUTE = "system.posix_acl_access";

        /// <summary>
        /// The mode and group that a new file gets in a folder of the destination, and on Linux its access
        /// control list if it has one, by folder. The umask of the process does not give the mode, as a default
        /// access control list on the folder replaces the umask, and the group can come from the folder.
        /// A folder where this cannot be found is not kept, so the next file tries again.
        /// </summary>
        private readonly ConcurrentDictionary<string, (FilePermissions Mode, uint Group, byte[]? Acl)> m_newFilePermissions = new();

        /// <summary>
        /// Finds the permissions that a new file gets in a folder, by creating one.
        /// There is no call that reads the umask without changing it.
        /// </summary>
        /// <param name="folder">The folder in the destination</param>
        /// <returns>The mode and group of a new file, and its access control list if it has one</returns>
        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private static (FilePermissions Mode, uint Group, byte[]? Acl) ProbeNewFilePermissions(string folder)
        {
            // The file must be created here, and is read through the descriptor, so that it is not
            // a file that another user has put at the path
            var probe = Path.Combine(folder, $".duplicati-probe-{Guid.NewGuid():N}");
            var fd = Syscall.open(probe, OpenFlags.O_WRONLY | OpenFlags.O_CREAT | OpenFlags.O_EXCL, FilePermissions.DEFFILEMODE);
            if (fd < 0)
                throw new IOException($"Failed to create a file in \"{folder}\" to find the permissions of a new file: {Stdlib.GetLastError()}");

            try
            {
                if (Syscall.fstat(fd, out var stat) != 0)
                    throw new IOException($"Failed to read the permissions of a new file in \"{folder}\": {Stdlib.GetLastError()}");

                byte[]? acl = null;
                if (OperatingSystem.IsLinux())
                {
                    if (Syscall.fgetxattr(fd, POSIX_ACL_ATTRIBUTE, out var value) >= 0)
                        acl = value is { Length: > 0 } ? value : null;
                    else if (Stdlib.GetLastError() is var error && error != Errno.ENODATA && error != Errno.EOPNOTSUPP)
                        throw new IOException($"Failed to read the access control list of a new file in \"{folder}\": {error}");
                }

                return (stat.st_mode & FilePermissions.ACCESSPERMS, stat.st_gid, acl);
            }
            finally
            {
                Syscall.close(fd);
                Syscall.unlink(probe);
            }
        }

        /// <summary>
        /// Gives an open file with the permissions of a temporary file the permissions of a new file in a folder.
        /// A file with other permissions is left as it is.
        /// </summary>
        /// <param name="fd">The descriptor of the file, opened before it was moved to the folder</param>
        /// <param name="folder">The folder in the destination that the file was moved to</param>
        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private void ApplyNewFilePermissions(int fd, string folder)
        {
            const FilePermissions ownerOnly = FilePermissions.S_IRUSR | FilePermissions.S_IWUSR;
            if (Syscall.fstat(fd, out var stat) != 0)
                throw new IOException($"Failed to read the permissions: {Stdlib.GetLastError()}");
            if ((stat.st_mode & FilePermissions.S_IFMT) != FilePermissions.S_IFREG || (stat.st_mode & FilePermissions.ACCESSPERMS) != ownerOnly || stat.st_uid != Syscall.geteuid())
                return;

            var (mode, group, acl) = m_newFilePermissions.GetOrAdd(folder, ProbeNewFilePermissions);

            // A moved file keeps the group of the temporary folder, and the group bits of the mode are for
            // the group that a new file in the destination gets
            if (stat.st_gid != group && Syscall.fchown(fd, -1, unchecked((int)group)) != 0)
                throw new IOException($"Failed to set the group: {Stdlib.GetLastError()}");

            if (acl != null)
            {
                // With a named user or group in the list, the group bits of the mode hold the mask of the list
                // and not what the group gets. Setting the list also sets the mode, and setting the mode
                // first would give the group the mask.
                if (Syscall.fsetxattr(fd, POSIX_ACL_ATTRIBUTE, acl) != 0)
                    throw new IOException($"Failed to set the access control list: {Stdlib.GetLastError()}");
                return;
            }

            // A list from a default list on the temporary folder would take effect again with the new mode
            if (OperatingSystem.IsLinux() && Syscall.fremovexattr(fd, POSIX_ACL_ATTRIBUTE) != 0 && Stdlib.GetLastError() is var removeError && removeError != Errno.ENODATA && removeError != Errno.EOPNOTSUPP)
                throw new IOException($"Failed to remove the access control list: {removeError}");

            if (mode != ownerOnly && Syscall.fchmod(fd, mode) != 0)
                throw new IOException($"Failed to set the mode: {Stdlib.GetLastError()}");
        }

        /// <summary>
        /// Copies a stored file to a local file.
        /// On Linux and macOS a file copy gives the target the mode of the source, also when the target is
        /// there already. The target is usually a temporary file that only the current user can read, and it
        /// would be opened to everyone that can read the stored file. Writing the data into the target
        /// leaves the permissions of a file that is there as they are, and a file that is not there is
        /// created for the current user only.
        /// </summary>
        /// <param name="source">The path of the stored file</param>
        /// <param name="target">The path of the local file</param>
        private void CopyToLocalFile(string source, string target)
        {
            if (OperatingSystem.IsWindows())
            {
                systemIO.FileCopy(new PathString(source), new PathString(target), true);
                return;
            }

            using (var input = systemIO.FileOpenRead(new PathString(source)))
            using (var output = new FileStream(target, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = OWNER_ONLY_MODE }))
                Utility.Utility.CopyStream(input, output);
        }

        /// <inheritdoc />
        public Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            try
            {
                var source = GetRemoteName(remotename);
                if (!m_hardlinkGet || !TryCreateHardLink(source, filename))
                    CopyToLocalFile(source, filename);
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
                if (systemIO.FileExists(new PathString(target)))
                    systemIO.FileDelete(new PathString(target));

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
                => systemIO.FileDelete(new PathString(GetRemoteName(remotename)))
            ).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<IFileEntry?> GetFileInfoAsync(string remotename, CancellationToken cancelToken)
            => await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, _ =>
            {
                var path = GetRemoteName(remotename);
                if (!systemIO.FileExists(new PathString(path)))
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
            if (systemIO.DirectoryExists(new PathString(m_path)))
                throw new FolderAreadyExistedException();
            if (systemIO.FileExists(new PathString(Path.TrimEndingDirectorySeparator(m_path))))
                throw new FolderIsAFileException();

            await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, _
                => systemIO.DirectoryCreate(new PathString(m_path))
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
            if (systemIO.FileExists(new PathString(target)))
                systemIO.FileDelete(new PathString(target));
            systemIO.FileMove(new PathString(source), new PathString(target));

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task CreateHardLinkAsync(string existingName, string targetName, CancellationToken cancellationToken)
        {
            PreAuthenticate();

            if (!systemIO.DirectoryExists(new PathString(m_path)))
                throw new FolderMissingException(Strings.FileBackend.FolderMissingError(m_path));

            // Both names come from the caller and are resolved under the backend root, so
            // a link can neither read from nor write to a place outside the destination.
            var source = ResolveContainedPath(SanitizeFilename(existingName));
            var target = ResolveContainedPath(SanitizeFilename(targetName));

            try
            {
                await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancellationToken, _
                    => systemIO.FileCreateHardLink(new PathString(source), new PathString(target))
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
            if (!systemIO.DirectoryExists(new PathString(folder)))
                return;

            await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancellationToken, _
                => systemIO.DirectoryDelete(new PathString(folder), true)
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
