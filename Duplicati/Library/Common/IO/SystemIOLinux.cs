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
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;

namespace Duplicati.Library.Common.IO
{
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    public struct SystemIOLinux : ISystemIO
    {
        /// <summary>
        /// The log tag for messages
        /// </summary>
        private static readonly string LOGTAG = Log.LogTagFromType(typeof(SystemIOLinux));

        /// <summary>
        /// PInvoke methods
        /// </summary>
        private static class PInvoke
        {
            /// <summary>
            /// Gets the user ID of the current user
            /// </summary>
            /// <returns>The user ID</returns>
            [DllImport("libc")]
            public static extern uint getuid();

            /// <summary>
            /// Gets the group ID of the current user
            /// </summary>
            /// <returns></returns>
            [DllImport("libc")]
            public static extern uint getgid();
        }

        #region ISystemIO implementation

        public void DirectoryCreate(PathString path)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.CreateDirectory(NormalizePath(path.Path));
            else
                Directory.CreateDirectory(NormalizePath(path.Path));
        }

        public void DirectoryDelete(PathString path, bool recursive)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.DeleteDirectory(NormalizePath(path.Path), recursive);
            else
                Directory.Delete(NormalizePath(path.Path), recursive);
        }

        public bool DirectoryExists(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.DirectoryExists(NormalizePath(path.Path)) : Directory.Exists(NormalizePath(path.Path));
        }

        public void DirectoryMove(PathString sourceDirName, PathString destDirName)
        {
            if (RawPathIO.IsRaw(sourceDirName.Path) || RawPathIO.IsRaw(destDirName.Path))
                RawPathIO.MoveDirectory(NormalizePath(sourceDirName.Path), NormalizePath(destDirName.Path));
            else
                System.IO.Directory.Move(NormalizePath(sourceDirName.Path), NormalizePath(destDirName.Path));
        }

        public void FileDelete(PathString path)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.DeleteFile(path.Path);
            else
                File.Delete(path.Path);
        }

        public void FileCreateHardLink(PathString existingPath, PathString newPath)
            => PosixFile.CreateHardLink(existingPath, newPath);

        public void FileSetLastWriteTimeUtc(PathString path, DateTime time)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.SetLastWriteTimeUtc(path.Path, time);
            else
                File.SetLastWriteTimeUtc(path.Path, time);
        }

        public void FileSetCreationTimeUtc(PathString path, DateTime time)
        {
            // Only macOS lets the creation time be set. Elsewhere .NET sets the last write time
            // instead, which would overwrite the one that is restored.
            if (OperatingSystem.IsMacOS())
            {
                if (RawPathIO.IsRaw(path.Path))
                    RawPathIO.SetCreationTimeUtc(path.Path, time);
                else
                    File.SetCreationTimeUtc(path.Path, time);
            }
        }

        public DateTime FileGetLastWriteTimeUtc(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.GetLastWriteTimeUtc(path.Path) : File.GetLastWriteTimeUtc(path.Path);
        }

        public DateTime FileGetCreationTimeUtc(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.GetCreationTimeUtc(path.Path) : File.GetCreationTimeUtc(path.Path);
        }

        public bool FileExists(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.FileExists(path.Path) : File.Exists(path.Path);
        }

        public FileStream FileOpenRead(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.OpenRead(path.Path) : File.OpenRead(path.Path);
        }

        public FileStream FileOpenReadWrite(PathString path)
        {
            if (RawPathIO.IsRaw(path.Path))
                return RawPathIO.OpenReadWrite(path.Path);

            return File.Exists(path.Path)
                ? File.Open(path.Path, FileMode.Open, FileAccess.ReadWrite)
                : File.Create(path.Path);
        }

        public FileStream FileOpenWrite(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.OpenWrite(path.Path) : File.OpenWrite(path.Path);
        }

        public FileStream FileCreate(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.Create(path.Path) : File.Create(path.Path);
        }

        public FileAttributes GetFileAttributes(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.GetAttributes(NormalizePath(path.Path)) : File.GetAttributes(NormalizePath(path.Path));
        }

        public void SetFileAttributes(PathString path, FileAttributes attributes)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.SetAttributes(path.Path, attributes);
            else
                File.SetAttributes(path.Path, attributes);
        }

        public void CreateSymlink(PathString symlinkfile, PathString target, bool asDir)
        {
            PosixFile.CreateSymlink(symlinkfile, target);
        }

        public string? GetSymlinkTarget(PathString path)
        {
            return PosixFile.GetSymlinkTarget(new PathString(NormalizePath(path.Path)));
        }

        public string? PathGetDirectoryName(string path)
        {
            return Path.GetDirectoryName(NormalizePath(path));
        }

        public IEnumerable<string> EnumerateFileSystemEntries(PathString path)
        {
            if (RawPathIO.IsRaw(path.Path))
            {
                var (folders, files) = RawPathIO.List(path.Path);
                return folders.Concat(files);
            }
            return Directory.EnumerateFileSystemEntries(path.Path);
        }

        public IEnumerable<string> EnumerateFiles(PathString path)
        {
            return Directory.EnumerateFiles(path.Path);
        }

        public IEnumerable<string> EnumerateFiles(PathString path, string searchPattern, SearchOption searchOption)
        {
            return Directory.EnumerateFiles(path.Path, searchPattern, searchOption);
        }

        public IEnumerable<IFileEntry> EnumerateFileEntries(PathString path)
        {
            // For consistency with previous implementation, enumerate files first and directories after
            DirectoryInfo dir = new DirectoryInfo(path.Path);

            foreach (FileInfo file in dir.EnumerateFiles())
            {
                yield return FileEntry(file);
            }

            foreach (DirectoryInfo d in dir.EnumerateDirectories())
            {
                yield return DirectoryEntry(d);
            }
        }

        public string PathGetFileName(string path)
        {
            return Path.GetFileName(path);
        }

        public string PathGetExtension(string path)
        {
            return Path.GetExtension(path);
        }

        public string PathChangeExtension(string path, string? extension)
        {
            return Path.ChangeExtension(path, extension);
        }

        public string PathCombine(params string[] paths)
        {
            return Path.Combine(paths);
        }

        public void DirectorySetLastWriteTimeUtc(PathString path, DateTime time)
        {
            if (RawPathIO.IsRaw(path.Path))
                RawPathIO.SetLastWriteTimeUtc(NormalizePath(path.Path), time);
            else
                Directory.SetLastWriteTimeUtc(NormalizePath(path.Path), time);
        }

        public void DirectorySetCreationTimeUtc(PathString path, DateTime time)
        {
            // See FileSetCreationTimeUtc
            if (OperatingSystem.IsMacOS())
            {
                if (RawPathIO.IsRaw(path.Path))
                    RawPathIO.SetCreationTimeUtc(NormalizePath(path.Path), time);
                else
                    Directory.SetCreationTimeUtc(NormalizePath(path.Path), time);
            }
        }

        public void FileMove(PathString source, PathString target)
        {
            if (RawPathIO.IsRaw(source.Path) || RawPathIO.IsRaw(target.Path))
                RawPathIO.Move(source.Path, target.Path);
            else
                File.Move(source.Path, target.Path);
        }

        public long FileLength(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.Length(path.Path) : new FileInfo(path.Path).Length;
        }

        /// <summary>
        /// The prefix of the metadata keys that hold extended attributes
        /// </summary>
        private const string EXTENDED_ATTRIBUTE_KEY_PREFIX = "unix-ext:";

        /// <summary>
        /// Gets the keys that <see cref="GetMetadata"/> gives the extended attributes of a file or
        /// folder, without reading their values. An attribute without a value is listed here, but
        /// is not in the metadata.
        /// </summary>
        /// <param name="file">The file or folder to examine</param>
        /// <param name="isSymlink">A flag indicating if the target is a symlink</param>
        /// <param name="followSymlink">A flag indicating if a symlink should be followed</param>
        /// <returns>The keys</returns>
        public static IReadOnlyCollection<string> GetExtendedAttributeKeys(PathString file, bool isSymlink, bool followSymlink)
        {
            var names = PosixFile.GetExtendedAttributeNames(new PathString(NormalizePath(file.Path)), isSymlink, followSymlink);
            if (names == null || names.Length == 0)
                return [];

            return names.Select(x => EXTENDED_ATTRIBUTE_KEY_PREFIX + x).ToArray();
        }

        public Dictionary<string, string> GetMetadata(PathString file, bool isSymlink, bool followSymlink)
        {
            var f = NormalizePath(file.Path);
            var dict = new Dictionary<string, string>();

            var n = PosixFile.GetExtendedAttributes(new PathString(f), isSymlink, followSymlink);
            if (n != null)
                foreach (var x in n)
                    dict[EXTENDED_ATTRIBUTE_KEY_PREFIX + x.Key] = Convert.ToBase64String(x.Value);

            var fse = PosixFile.GetUserGroupAndPermissions(new PathString(f), followSymlink);
            dict["unix:uid-gid-perm"] = string.Format("{0}-{1}-{2}", fse.UID, fse.GID, fse.Permissions);
            if (fse.OwnerName != null)
            {
                dict["unix:owner-name"] = fse.OwnerName;
            }
            if (fse.GroupName != null)
            {
                dict["unix:group-name"] = fse.GroupName;
            }

            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    var flags = PosixFile.GetFileFlags(new PathString(f), isSymlink, followSymlink);
                    if (flags.HasValue)
                        dict["macos:flags"] = flags.Value.ToString();
                }
                catch (Exception ex)
                {
                    Log.WriteVerboseMessage(LOGTAG, "GetFileFlagsFailed", ex, "Failed to get file flags for \"{0}\"", f);
                }

                try
                {
                    var acl = PosixFile.GetAcl(new PathString(f), isSymlink, followSymlink);
                    if (!string.IsNullOrEmpty(acl))
                        dict["macos:acl"] = acl;
                }
                catch (Exception ex)
                {
                    Log.WriteVerboseMessage(LOGTAG, "GetAclFailed", ex, "Failed to get ACL for \"{0}\"", f);
                }
            }

            return dict;
        }

        /// <summary>
        /// The Linux extended attribute namespaces that the kernel uses for permissions:
        /// file capabilities and security labels, ACLs, and attributes only root can set
        /// </summary>
        private static readonly string[] PermissionExtendedAttributeNamespaces = ["security.", "system.", "trusted."];

        /// <summary>
        /// Tells whether a Linux extended attribute grants or changes permissions, such as
        /// <c>security.capability</c> or <c>system.posix_acl_access</c>, as opposed to the
        /// attributes in the <c>user.</c> namespace that only hold data
        /// </summary>
        /// <param name="name">The name of the extended attribute, without the metadata prefix</param>
        /// <returns><c>true</c> if the attribute is a permission, <c>false</c> otherwise</returns>
        public static bool IsPermissionExtendedAttribute(string name)
            => PermissionExtendedAttributeNamespaces.Any(x => name.StartsWith(x, StringComparison.OrdinalIgnoreCase));

        public void SetMetadata(PathString file, Dictionary<string, string> data, bool restorePermissions)
        {
            if (data == null)
                return;

            var f = NormalizePath(file.Path);

            foreach (var x in data.Where(x => x.Key.StartsWith("unix-ext:", StringComparison.Ordinal)).Select(x => new KeyValuePair<string, byte[]>(x.Key.Substring("unix-ext:".Length), Convert.FromBase64String(x.Value))))
            {
                // File capabilities, ACLs and security labels are permissions, and are only restored when asked for
                if (!restorePermissions && OperatingSystem.IsLinux() && IsPermissionExtendedAttribute(x.Key))
                {
                    Log.WriteVerboseMessage(LOGTAG, "SkipPermissionExtendedAttribute", "Not restoring extended attribute \"{0}\" on \"{1}\" because permissions are not restored", x.Key, f);
                    continue;
                }

                PosixFile.SetExtendedAttribute(new PathString(f), x.Key, x.Value);
            }

            if (restorePermissions && data.ContainsKey("unix:uid-gid-perm"))
            {
                var parts = data["unix:uid-gid-perm"].Split(new char[] { '-' });
                if (parts.Length == 3)
                {
                    long uid;
                    long gid;
                    long perm;

                    if (long.TryParse(parts[0], out uid) && long.TryParse(parts[1], out gid) && long.TryParse(parts[2], out perm))
                    {
                        if (data.ContainsKey("unix:owner-name"))
                            try { uid = PosixFile.GetUserID(data["unix:owner-name"]); }
                            catch { }

                        if (data.ContainsKey("unix:group-name"))
                            try { gid = PosixFile.GetGroupID(data["unix:group-name"]); }
                            catch { }

                        PosixFile.SetUserGroupAndPermissions(new PathString(f), uid, gid, perm);
                    }
                }
            }

            if (OperatingSystem.IsMacOS())
            {
                // SetMetadata is only reached for a symlink when the metadata should be
                // applied to the link itself (the restore destination skips symlinks
                // otherwise), so operate on the link rather than following it.
                var isSymlink = false;
                try { isSymlink = PosixFile.GetFileType(new PathString(f)) == PosixFile.FileType.Symlink; }
                catch { }

                if (restorePermissions)
                {
                    // Apply ACL before file flags, as flags like uchg (immutable) can prevent ACL changes
                    if (data.TryGetValue("macos:acl", out var acl) && !string.IsNullOrWhiteSpace(acl))
                    {
                        try { PosixFile.SetAcl(new PathString(f), acl, isSymlink, followSymlink: false); }
                        catch (Exception ex)
                        {
                            Log.WriteWarningMessage(LOGTAG, "SetAclFailed", ex, "Failed to restore ACL on \"{0}\": {1}", f, ex.Message);
                        }
                    }

                    // We consider file flags to be part of the permissions
                    if (data.TryGetValue("macos:flags", out var flagsStr) && uint.TryParse(flagsStr, out var flags))
                    {
                        try { PosixFile.SetFileFlags(new PathString(f), flags, isSymlink, followSymlink: false); }
                        catch (Exception ex)
                        {
                            Log.WriteWarningMessage(LOGTAG, "SetFileFlagsFailed", ex, "Failed to restore file flags on \"{0}\": {1}", f, ex.Message);
                        }
                    }
                }
            }
        }

        public string? GetPathRoot(string path)
        {
            return Path.GetPathRoot(path);
        }

        public string[] GetDirectories(PathString path)
        {
            return RawPathIO.GetDirectories(path.Path);
        }

        public string[] GetFiles(PathString path)
        {
            return RawPathIO.GetFiles(path.Path);
        }

        public string[] GetFiles(PathString path, string searchPattern)
        {
            return Directory.GetFiles(path.Path, searchPattern);
        }

        public DateTime GetCreationTimeUtc(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.GetCreationTimeUtc(path.Path) : File.GetCreationTimeUtc(path.Path);
        }

        public DateTime GetLastWriteTimeUtc(PathString path)
        {
            return RawPathIO.IsRaw(path.Path) ? RawPathIO.GetLastWriteTimeUtc(path.Path) : File.GetLastWriteTimeUtc(path.Path);
        }

        public IEnumerable<string> EnumerateDirectories(PathString path)
        {
            return Directory.EnumerateDirectories(path.Path);
        }

        public void FileCopy(PathString source, PathString target, bool overwrite)
        {
            File.Copy(source.Path, target.Path, overwrite);
        }

        public string PathGetFullPath(string path)
        {
            return Path.GetFullPath(path);
        }

        #endregion

        /// <summary>
        /// Normalizes a path, by removing any trailing slash, before calling system methods
        /// </summary>
        /// <returns>The path to normalize.</returns>
        /// <param name="path">The normalized path.</param>
        public static string NormalizePath(string path)
        {
            var p = Path.GetFullPath(path);

            // This should not be required, but some versions of Mono apparently do not strip the trailing slash
            return p.Length > 1 && p[p.Length - 1] == Path.DirectorySeparatorChar ? p.Substring(0, p.Length - 1) : p;
        }

        public IFileEntry DirectoryEntry(PathString path)
        {
            return DirectoryEntry(new DirectoryInfo(path.Path));
        }
        public IFileEntry DirectoryEntry(DirectoryInfo dInfo)
        {
            return new FileEntry(dInfo.Name, 0, dInfo.LastAccessTime, dInfo.LastWriteTime)
            {
                IsFolder = true
            };
        }

        public IFileEntry FileEntry(PathString path)
        {
            return FileEntry(new FileInfo(path.Path));
        }
        public IFileEntry FileEntry(FileInfo fileInfo)
        {
            return new FileEntry(fileInfo.Name, fileInfo.Length, fileInfo.LastAccessTime, fileInfo.LastWriteTime);
        }

        private static (long uid, long gid) GetOwnerAndGroup(string path)
        {
            var fi = PosixFile.GetUserGroupAndPermissions(new PathString(path));
            return (fi.UID, fi.GID);
        }

        /// <summary>
        /// Sets the unix permission user read-write Only.
        /// </summary>
        /// <param name="path">The file to set permissions on.</param>
        public void FileSetPermissionUserRWOnly(PathString path)
        {
            PosixFile.SetUserGroupAndPermissions(
                path,
                PInvoke.getuid(),
                PInvoke.getgid(),
                Convert.ToInt32("600", 8) /* FilePermissions.S_IRUSR | FilePermissions.S_IWUSR*/
            );
        }

        /// <summary>
        /// The permissions of a file that only its owner can access
        /// </summary>
        private const UnixFileMode OwnerOnlyFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        /// <summary>
        /// The permissions a new file gets, which is 0666 less the umask of the process, or -1 until it is known.
        /// It is an integer so that the threads of a restore read and write it whole.
        /// </summary>
        private static int m_defaultFileMode = -1;

        /// <inheritdoc />
        public FileStream FileOpenReadWriteOwnerOnly(PathString path, bool mustCreate, out Exception? limitError)
        {
            var stream = RawPathIO.IsRaw(path.Path)
                ? RawPathIO.OpenReadWriteOwnerOnly(path.Path, mustCreate)
                : new FileStream(path.Path, new FileStreamOptions
                {
                    // CreateNew maps to O_EXCL, which refuses a file that is put at the path by someone else
                    Mode = mustCreate ? FileMode.CreateNew : FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    UnixCreateMode = OwnerOnlyFileMode
                });

            limitError = LimitToOwner(stream.SafeFileHandle, path.Path);
            return stream;
        }

        /// <summary>
        /// Limits an open file to its owner
        /// </summary>
        /// <param name="handle">The open file</param>
        /// <param name="path">The path of the file, for messages</param>
        /// <returns>The reason the file is not limited to its owner, or <c>null</c> if it is</returns>
        internal static Exception? LimitToOwner(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
            Exception? limitError;
            try
            {
                // The mode only applies to a file that is created, and one that was there keeps what it had.
                // Set through the handle, the permissions are not set on another file that is put at the path.
                if (File.GetUnixFileMode(handle) != OwnerOnlyFileMode)
                    File.SetUnixFileMode(handle, OwnerOnlyFileMode);
                limitError = File.GetUnixFileMode(handle) == OwnerOnlyFileMode
                    ? null
                    : new IOException("The filesystem does not keep the permissions");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                limitError = ex;
            }

            // A filesystem without permissions, such as FAT, refuses the change or does not keep it
            if (limitError != null)
                Log.WriteVerboseMessage(LOGTAG, "OwnerOnlyPermissionsNotSet", limitError, "Failed to limit \"{0}\" to its owner: {1}", path, limitError.Message);

            return limitError;
        }

        /// <inheritdoc />
        public void FileSetPermissionDefault(PathString path)
        {
            // Threads that get here together each find the same permissions
            var mode = System.Threading.Volatile.Read(ref m_defaultFileMode);
            if (mode < 0)
                System.Threading.Volatile.Write(ref m_defaultFileMode, mode = (int)ProbeDefaultFileMode(path));

            PosixFile.SetPermissions(path, mode);
        }

        /// <summary>
        /// Finds the permissions a new file gets by creating one. The umask can only be read by setting it,
        /// which would change the permissions of the files that other threads create at that moment.
        /// </summary>
        /// <param name="path">A file in a folder that can be written to, used if the temporary folder cannot.</param>
        /// <returns>The permissions of a new file.</returns>
        private static UnixFileMode ProbeDefaultFileMode(PathString path)
        {
            static UnixFileMode Probe(string folder)
            {
                var probe = Path.Combine(folder, ".duplicati-probe-" + Guid.NewGuid().ToString("N"));
                using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return File.GetUnixFileMode(stream.SafeFileHandle);
            }

            try
            {
                return Probe(Path.GetTempPath());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Probe(Path.GetDirectoryName(path.Path) ?? throw new IOException($"No folder to find the default permissions in for \"{path.Path}\"", ex));
            }
        }

        /// <summary>
        /// Sets the permission to read-write only for the current user.
        /// </summary>
        /// <param name="path">The directory to set permissions on.</param>
        /// <param name="excludeCurrentUser">Do not use the current user for the permissions</param>
        public void DirectorySetPermissionUserRWOnly(PathString path, bool excludeCurrentUser)
        {
            PosixFile.SetUserGroupAndPermissions(
                path,
                excludeCurrentUser ? RootUid : PInvoke.getuid(),
                PInvoke.getgid(),
                Convert.ToInt32("700", 8) /* FilePermissions.S_IRUSR | FilePermissions.S_IWUSR | FilePermissions.S_IXUSR */
            );
        }

        /// <summary>
        /// Checks whether the directory has the read-write only permission for the current user,
        /// matching the permissions applied by <see cref="DirectorySetPermissionUserRWOnly"/>.
        /// </summary>
        /// <param name="path">The directory to check permissions on.</param>
        /// <param name="excludeCurrentUser">Do not include the current user when checking permissions</param>
        /// <param name="detail">A human-readable description of why the check failed, if it did; otherwise <see cref="string.Empty"/>.</param>
        /// <returns><c>true</c> if the directory has the expected permissions; otherwise <c>false</c>.</returns>
        public bool DirectoryHasPermissionUserRWOnly(PathString path, bool excludeCurrentUser, out string detail)
            => HasPermissionUserRWOnly(path.Path, excludeCurrentUser, Convert.ToInt32("700", 8), out detail);

        /// <summary>
        /// The root user id, which is always considered a trusted owner.
        /// </summary>
        private const long RootUid = 0;

        /// <summary>
        /// Checks whether the path has the expected user read-write only permission.
        /// The owner may be either the current user or root: a root-owned, mode 0700
        /// directory is a common and secure setup (for example a system service reading a
        /// configuration folder provisioned by an installer running as root), so it must not
        /// be rejected. The security property that matters is that no group or other access
        /// bits are set; the exact owning uid/gid beyond "current user or root" is not required.
        /// </summary>
        /// <param name="path">The path to check permissions on.</param>
        /// <param name="excludeCurrentUser">Do not include the current user in the permission check</param>
        /// <param name="expectedMode">The expected octal mode (e.g. 0700 for directories).</param>
        /// <param name="detail">A human-readable description of why the check failed, if it did; otherwise <see cref="string.Empty"/>.</param>
        /// <returns><c>true</c> if the expected permissions are set; otherwise <c>false</c>.</returns>
        private static bool HasPermissionUserRWOnly(string path, bool excludeCurrentUser, int expectedMode, out string detail)
        {
            detail = string.Empty;
            try
            {
                // The mode of a link is always 777 and says nothing about the folder it points to,
                // and the link can be changed to point elsewhere, so a link is not accepted. A
                // trailing slash would make lstat look at the folder the link points to.
                if (PosixFile.GetFileType(new PathString(path.Length > 1 ? path.TrimEnd('/') : path)) == PosixFile.FileType.Symlink)
                {
                    detail = "it is a symbolic link";
                    return false;
                }

                var info = PosixFile.GetUserGroupAndPermissions(new PathString(path));
                var expectedModeStr = Convert.ToString(expectedMode, 8);

                if ((info.Permissions & expectedMode) != expectedMode)
                {
                    detail = $"permissions are {Convert.ToString((long)info.Permissions, 8)} but expected {expectedModeStr}";
                    return false;
                }

                // No group/other access bits should be set
                var groupAndOther = Convert.ToInt32("077", 8);
                if ((info.Permissions & groupAndOther) != 0)
                {
                    detail = $"permissions allow group or other access ({Convert.ToString((long)info.Permissions, 8)})";
                    return false;
                }

                // The owner must be the current user or root. A root-owned folder is trusted
                // because only root (a fully privileged principal) could have created it, and
                // an unprivileged attacker cannot own a folder as root.
                var uid = excludeCurrentUser ? RootUid : PInvoke.getuid();
                if (info.UID != uid && info.UID != RootUid)
                {
                    detail = $"owner is uid {info.UID} but expected the current user (uid {uid}) or root";
                    return false;
                }
            }
            catch (Exception ex)
            {
                detail = $"failed to read permissions: {ex.Message}";
                return false;
            }

            return true;
        }

        /// <inheritdoc />
        public bool SupportsAlternateDataStreams => false;

        /// <inheritdoc />
        public IEnumerable<string> EnumerateAlternateDataStreams(PathString path)
            => [];

        /// <inheritdoc />
        public bool IsAlternateDataStream(string path)
            => false;

        /// <inheritdoc />
        public string GetAlternateDataStreamParent(string path)
            => path;
    }
}

