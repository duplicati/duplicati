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
using System.Collections.Generic;
using System.Security.AccessControl;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using Duplicati.Library.Interface;
using Newtonsoft.Json;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;

namespace Duplicati.Library.Common.IO
{
    [SupportedOSPlatform("windows")]
    public struct SystemIOWindows : ISystemIO
    {
        // Based on the constant names used in
        // https://github.com/dotnet/runtime/blob/v5.0.12/src/libraries/Common/src/System/IO/PathInternal.Windows.cs
        private const string ExtendedDevicePathPrefix = @"\\?\";
        private const string UncPathPrefix = @"\\";
        private const string AltUncPathPrefix = @"//";
        private const string UncExtendedPathPrefix = @"\\?\UNC\";

        private static readonly string DIRSEP = Util.DirectorySeparatorString;

        /// <summary>
        /// Encapsulation of Win32 calls
        /// </summary>
        private static class Win32API
        {
            /// <summary>
            /// The stream info levels for FindFirstStreamW
            /// </summary>
            public enum STREAM_INFO_LEVELS
            {
                FindStreamInfoStandard = 0,
                FindStreamInfoMaxInfoLevel = 1
            }

            /// <summary>
            /// The access mode for CreateFile to only read attributes
            /// </summary>
            public const uint FILE_READ_ATTRIBUTES = 0x0080;
            /// <summary>
            /// Open only an existing file
            /// </summary>
            public const uint OPEN_EXISTING = 3;
            /// <summary>
            /// The share mode for CreateFile to allow read access
            /// </summary>
            public const uint FILE_SHARE_READ = 0x00000001;
            /// <summary>
            /// The share mode for CreateFile to allow write access
            /// </summary>
            public const uint FILE_SHARE_WRITE = 0x00000002;
            /// <summary>
            /// The share mode for CreateFile to allow delete access
            /// </summary>
            public const uint FILE_SHARE_DELETE = 0x00000004;
            /// <summary>
            /// The control code that reads the reparse data of a file
            /// </summary>
            public const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
            /// <summary>
            /// The largest reparse data buffer that can be returned
            /// </summary>
            public const int MAXIMUM_REPARSE_DATA_BUFFER_SIZE = 16 * 1024;
            /// <summary>
            /// The reparse tag of a symlink made by WSL that is not a Windows symlink
            /// </summary>
            public const uint IO_REPARSE_TAG_LX_SYMLINK = 0xA000001D;

            /// <summary>
            /// Sends a control code to a device or file
            /// </summary>
            /// <param name="hDevice">The file handle</param>
            /// <param name="dwIoControlCode">The control code</param>
            /// <param name="lpInBuffer">The input buffer</param>
            /// <param name="nInBufferSize">The size of the input buffer</param>
            /// <param name="lpOutBuffer">The output buffer</param>
            /// <param name="nOutBufferSize">The size of the output buffer</param>
            /// <param name="lpBytesReturned">The number of bytes written to the output buffer</param>
            /// <param name="lpOverlapped">Pointer to an overlapped structure</param>
            /// <returns><c>true</c> if the call succeeds, <c>false</c> otherwise</returns>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                uint nInBufferSize,
                byte[] lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                IntPtr lpOverlapped);

            /// <summary>
            /// Creates a file handle
            /// </summary>
            /// <param name="lpFileName">The filename</param>
            /// <param name="dwDesiredAccess">The access mode</param>
            /// <param name="dwShareMode">The share mode</param>
            /// <param name="lpSecurityAttributes">Pointer to security attributes</param>
            /// <param name="dwCreationDisposition">Create mode flags</param>
            /// <param name="dwFlagsAndAttributes">Flags and attributes</param>
            /// <param name="hTemplateFile">Handle to a template file</param>
            /// <returns>A filehandle for the entry</returns>
            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern SafeFileHandle CreateFileW(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);

            /// <summary>
            /// Gets the file size
            /// </summary>
            /// <param name="hFile">The file handle</param>
            /// <param name="lpFileSize">The size of the file</param>
            /// <returns><c>true</c> if the call succeeds, <c>false</c> otherwise
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetFileSizeEx(SafeFileHandle hFile, out long lpFileSize);

            /// <summary>
            /// The WIN32_FIND_STREAM_DATA structure
            /// </summary>
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct WIN32_FIND_STREAM_DATA
            {
                public long StreamSize;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
                public string cStreamName;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr FindFirstStreamW(string lpFileName, STREAM_INFO_LEVELS InfoLevel, out WIN32_FIND_STREAM_DATA lpFindStreamData, uint dwFlags);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool FindNextStreamW(IntPtr hFindStream, out WIN32_FIND_STREAM_DATA lpFindStreamData);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool FindClose(IntPtr hFindFile);

            /// <summary>
            /// Creates a hard link to an existing file
            /// </summary>
            /// <param name="lpFileName">The name of the new link</param>
            /// <param name="lpExistingFileName">The name of the existing file</param>
            /// <param name="lpSecurityAttributes">Reserved, must be <c>IntPtr.Zero</c></param>
            /// <returns><c>true</c> if the call succeeds, <c>false</c> otherwise</returns>
            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

            /// <summary>
            /// The request is not supported (for example a FAT volume)
            /// </summary>
            public const int ERROR_NOT_SUPPORTED = 50;

            /// <summary>
            /// The function is not valid on this volume
            /// </summary>
            public const int ERROR_INVALID_FUNCTION = 1;

            /// <summary>
            /// The source and target are on different volumes
            /// </summary>
            public const int ERROR_NOT_SAME_DEVICE = 17;

            /// <summary>
            /// The file has reached the maximum number of hard links
            /// </summary>
            public const int ERROR_TOO_MANY_LINKS = 1142;

            /// <summary>
            /// The file was not found
            /// </summary>
            public const int ERROR_FILE_NOT_FOUND = 2;

            /// <summary>
            /// The access mode for CreateFile to write
            /// </summary>
            public const uint GENERIC_WRITE = 0x40000000;
            /// <summary>
            /// Needed by CreateFile to open a folder
            /// </summary>
            public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
            /// <summary>
            /// Makes CreateFile open a reparse point itself, not what it points to
            /// </summary>
            public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
            /// <summary>
            /// The control code that sets the reparse data of a file or folder
            /// </summary>
            public const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
            /// <summary>
            /// The reparse tag of a junction, which is also that of a mounted volume
            /// </summary>
            public const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
            /// <summary>
            /// The reparse tag of an app execution alias
            /// </summary>
            public const uint IO_REPARSE_TAG_APPEXECLINK = 0x8000001B;

            /// <summary>
            /// The WIN32_FIND_DATA structure, which carries the reparse tag in dwReserved0
            /// </summary>
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct WIN32_FIND_DATA
            {
                public uint dwFileAttributes;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
                public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
                public uint nFileSizeHigh;
                public uint nFileSizeLow;
                public uint dwReserved0;
                public uint dwReserved1;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public string cFileName;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
                public string cAlternateFileName;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATA lpFindFileData);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);
        }

        /// <summary>
        /// The current user SID
        /// </summary>
        private static readonly SecurityIdentifier CURRENT_USER_SID = WindowsIdentity.GetCurrent().User!; // Only an anonymous identity has no user

        /// <summary>
        /// The LocalSystem user SID
        /// </summary>
        private static readonly SecurityIdentifier LOCAL_SYSTEM_SID = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        /// <summary>
        /// The Administrator user SID
        /// </summary>
        private static readonly SecurityIdentifier ADMINISTRATORS_SID = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        /// <summary>
        /// Prefix path with one of the extended device path prefixes
        /// (@"\\?\" or @"\\?\UNC\") but only if it's a fully qualified
        /// path with no relative components (i.e., with no "." or ".."
        /// as part of the path).
        /// </summary>
        public static string AddExtendedDevicePathPrefix(string path)
        {
            if (IsPrefixedWithExtendedDevicePathPrefix(path))
            {
                // For example: \\?\C:\Temp\foo.txt or \\?\UNC\example.com\share\foo.txt
                return path;
            }
            else
            {
                var hasRelativePathComponents = HasRelativePathComponents(path);
                if (IsPrefixedWithUncPathPrefix(path) && !hasRelativePathComponents)
                {
                    // For example: \\example.com\share\foo.txt or //example.com/share/foo.txt
                    return UncExtendedPathPrefix + ConvertSlashes(path.Substring(UncPathPrefix.Length));
                }
                else if (DotNetRuntimePathWindows.IsPathFullyQualified(path) && !hasRelativePathComponents)
                {
                    // For example: C:\Temp\foo.txt or C:/Temp/foo.txt
                    return ExtendedDevicePathPrefix + ConvertSlashes(path);
                }
                else
                {
                    // A relative path or a fully qualified path with relative
                    // path components so the extended device path prefixes
                    // cannot be applied.
                    //
                    // For example: foo.txt or C:\Temp\..\foo.txt
                    return path;
                }
            }
        }

        /// <summary>
        /// Returns the path to give Windows, with the names of <see cref="RawFileName"/> turned back
        /// into those of the file system, and with an extended device path prefix if it can have one
        /// </summary>
        /// <param name="path">The path in text form</param>
        /// <returns>The path for Windows</returns>
        private static string ToWindowsPath(PathString path)
            => AddExtendedDevicePathPrefix(RawFileName.ToWindows(path.Path));

        /// <summary>
        /// Returns true if prefixed with @"\\" or @"//".
        /// </summary>
        private static bool IsPrefixedWithUncPathPrefix(string path)
        {
            return path.StartsWith(UncPathPrefix, StringComparison.Ordinal) ||
                path.StartsWith(AltUncPathPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns true if prefixed with @"\\?\UNC\" or @"\\?\".
        /// </summary>
        private static bool IsPrefixedWithExtendedDevicePathPrefix(string path)
        {
            return path.StartsWith(UncExtendedPathPrefix, StringComparison.Ordinal) ||
                path.StartsWith(ExtendedDevicePathPrefix, StringComparison.Ordinal);
        }

        private static string[] relativePathComponents = new[] { ".", ".." };

        /// <summary>
        /// Returns true if <paramref name="path"/> contains relative path components; i.e., "." or "..".
        /// </summary>
        private static bool HasRelativePathComponents(string path)
        {
            return GetPathComponents(path).Any(pathComponent => relativePathComponents.Contains(pathComponent));
        }

        /// <summary>
        /// Returns a sequence representing the files and directories in <paramref name="path"/>.
        /// </summary>
        private static IEnumerable<string> GetPathComponents(string? path)
        {
            while (!String.IsNullOrEmpty(path))
            {
                var pathComponent = Path.GetFileName(path);
                if (!String.IsNullOrEmpty(pathComponent))
                {
                    yield return pathComponent;
                }
                path = Path.GetDirectoryName(path);
            }
        }

        /// <summary>
        /// Removes the artifacts the Windows WebDAV redirector leaves in a directory listing.
        /// It reports entry names with a trailing null character, which makes .NET return
        /// unusable paths and the "." and ".." entries (https://github.com/dotnet/runtime/issues/49803).
        /// </summary>
        /// <param name="paths">The paths returned by a directory enumeration</param>
        /// <returns>The paths without trailing null characters, and without "." and ".."</returns>
        public static IEnumerable<string> RemoveTrailingNullEntries(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                if (!path.EndsWith('\0'))
                {
                    yield return path;
                    continue;
                }

                var trimmed = path.TrimEnd('\0');
                if (relativePathComponents.Contains(Path.GetFileName(trimmed)))
                    continue;

                yield return trimmed;
            }
        }

        /// <summary>
        /// Removes either of the extended device path prefixes
        /// (@"\\?\" or @"\\?\UNC\") if <paramref name="path"/> is prefixed
        /// with one of them.
        /// </summary>
        public static string RemoveExtendedDevicePathPrefix(string path)
        {
            if (path.StartsWith(UncExtendedPathPrefix, StringComparison.Ordinal))
            {
                // @"\\?\UNC\example.com\share\file.txt" to @"\\example.com\share\file.txt"
                return UncPathPrefix + path.Substring(UncExtendedPathPrefix.Length);
            }
            else if (path.StartsWith(ExtendedDevicePathPrefix, StringComparison.Ordinal))
            {
                // @"\\?\C:\file.txt" to @"C:\file.txt"
                return path.Substring(ExtendedDevicePathPrefix.Length);
            }
            else
            {
                return path;
            }
        }

        /// <summary>
        /// Convert forward slashes to backslashes.
        /// </summary>
        /// <returns>Path with forward slashes replaced by backslashes.</returns>
        private static string ConvertSlashes(string path)
        {
            return path.Replace("/", Util.DirectorySeparatorString);
        }


        [SupportedOSPlatform("windows")]
        private class FileSystemAccess
        {
            // Use JsonProperty Attribute to allow readonly fields to be set by deserializer
            // https://github.com/duplicati/duplicati/issues/4028
            [JsonProperty]
            public readonly FileSystemRights Rights;
            [JsonProperty]
            public readonly AccessControlType ControlType;
            [JsonProperty]
            public readonly string SID;
            [JsonProperty]
            public readonly bool Inherited;
            [JsonProperty]
            public readonly InheritanceFlags Inheritance;
            [JsonProperty]
            public readonly PropagationFlags Propagation;

            public FileSystemAccess()
            {
                // The deserializer sets the fields
                SID = null!;
            }

            public FileSystemAccess(FileSystemAccessRule rule)
            {
                Rights = rule.FileSystemRights;
                ControlType = rule.AccessControlType;
                SID = rule.IdentityReference.Value;
                Inherited = rule.IsInherited;
                Inheritance = rule.InheritanceFlags;
                Propagation = rule.PropagationFlags;
            }

            public FileSystemAccessRule Create(FileSystemSecurity owner)
            {
                return (FileSystemAccessRule)owner.AccessRuleFactory(
                    new System.Security.Principal.SecurityIdentifier(SID),
                    (int)Rights,
                    Inherited,
                    Inheritance,
                    Propagation,
                    ControlType);
            }
        }

        private static JsonSerializer? _cachedSerializer;

        private JsonSerializer Serializer
        {
            get
            {
                if (_cachedSerializer != null)
                {
                    return _cachedSerializer;
                }

                _cachedSerializer = JsonSerializer.Create(
                    new JsonSerializerSettings { Culture = System.Globalization.CultureInfo.InvariantCulture });

                return _cachedSerializer;
            }
        }

        private string SerializeObject<T>(T o)
        {
            using (var tw = new StringWriter())
            {
                Serializer.Serialize(tw, o);
                tw.Flush();
                return tw.ToString();
            }
        }

        private T? DeserializeObject<T>(string data)
        {
            using (var tr = new StringReader(data))
                return (T?)Serializer.Deserialize(tr, typeof(T));
        }


        [SupportedOSPlatform("windows")]
        private FileSystemSecurity GetAccessControlDir(string path)
            => new DirectoryInfo(ToWindowsPath(new PathString(path))).GetAccessControl();


        [SupportedOSPlatform("windows")]
        private FileSystemSecurity GetAccessControlFile(string path)
            => new FileInfo(ToWindowsPath(new PathString(path))).GetAccessControl();


        [SupportedOSPlatform("windows")]
        private void SetAccessControlFile(string path, FileSecurity rules)
            => new FileInfo(ToWindowsPath(new PathString(path))).SetAccessControl(rules);

        [SupportedOSPlatform("windows")]
        private void SetAccessControlDir(string path, DirectorySecurity rules)
            => new DirectoryInfo(ToWindowsPath(new PathString(path))).SetAccessControl(rules);

        #region ISystemIO implementation
        public void DirectoryCreate(PathString path)
            => Directory.CreateDirectory(ToWindowsPath(path));

        public void DirectoryDelete(PathString path, bool recursive)
            => Directory.Delete(ToWindowsPath(path), recursive);

        public bool DirectoryExists(PathString path)
            => Directory.Exists(ToWindowsPath(path));

        public void DirectoryMove(PathString sourceDirName, PathString destDirName)
            => Directory.Move(ToWindowsPath(sourceDirName), ToWindowsPath(destDirName));

        public void FileDelete(PathString path)
            => File.Delete(ToWindowsPath(path));

        public void FileCreateHardLink(PathString existingPath, PathString newPath)
        {
            if (Win32API.CreateHardLinkW(ToWindowsPath(newPath), ToWindowsPath(existingPath), IntPtr.Zero))
                return;

            var error = Marshal.GetLastWin32Error();
            var message = $"Unable to create hard link from \"{newPath}\" to \"{existingPath}\": {new Win32Exception(error).Message} ({error})";
            if (error is Win32API.ERROR_NOT_SUPPORTED or Win32API.ERROR_INVALID_FUNCTION or Win32API.ERROR_NOT_SAME_DEVICE or Win32API.ERROR_TOO_MANY_LINKS)
                throw new HardLinkNotSupportedException(message);
            if (error == Win32API.ERROR_FILE_NOT_FOUND)
                throw new FileNotFoundException(message, existingPath.Path);
            throw new IOException(message, new Win32Exception(error));
        }

        public void FileSetLastWriteTimeUtc(PathString path, DateTime time)
            => File.SetLastWriteTimeUtc(ToWindowsPath(path), time);

        public void FileSetCreationTimeUtc(PathString path, DateTime time)
            => File.SetCreationTimeUtc(ToWindowsPath(path), time);

        public DateTime FileGetLastWriteTimeUtc(PathString path)
            => File.GetLastWriteTimeUtc(ToWindowsPath(path));

        public DateTime FileGetCreationTimeUtc(PathString path)
            => File.GetCreationTimeUtc(ToWindowsPath(path));

        public bool FileExists(PathString path)
            => File.Exists(ToWindowsPath(path));

        public FileStream FileOpenRead(PathString path)
            => File.Open(ToWindowsPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        public FileStream FileOpenReadWrite(PathString path)
            => !FileExists(path)
                ? FileCreate(path)
                : File.Open(ToWindowsPath(path), FileMode.Open, FileAccess.ReadWrite);

        public FileStream FileOpenWrite(PathString path)
            => !FileExists(path)
                ? FileCreate(path)
                : File.OpenWrite(ToWindowsPath(path));

        public FileStream FileCreate(PathString path)
            => File.Create(ToWindowsPath(path));

        public FileAttributes GetFileAttributes(PathString path)
            => File.GetAttributes(ToWindowsPath(path));

        public void SetFileAttributes(PathString path, FileAttributes attributes)
        {
            File.SetAttributes(ToWindowsPath(path), attributes);
        }

        /// <summary>
        /// Returns the symlink target if the entry is a symlink, and null otherwise
        /// </summary>
        /// <param name="file">The file or folder to examine</param>
        /// <returns>The symlink target</returns>
        public string? GetSymlinkTarget(PathString file)
        {
            var path = ToWindowsPath(file);
            return (new FileInfo(path).LinkTarget ?? GetWslSymlinkTarget(path)) is { } target ? RawFileName.FromWindows(target) : null;
        }

        /// <summary>
        /// Returns the target of a symlink made by WSL, which .NET does not read, or null if
        /// the entry is not one. WSL makes such a symlink when it cannot make a Windows
        /// symlink, for example when the target is an absolute path or does not exist.
        /// </summary>
        /// <param name="path">The file to examine</param>
        /// <returns>The symlink target</returns>
        private static string? GetWslSymlinkTarget(string path)
        {
            using var handle = Win32API.CreateFileW(
                path,
                0,
                Win32API.FILE_SHARE_READ | Win32API.FILE_SHARE_WRITE | Win32API.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Win32API.OPEN_EXISTING,
                Win32API.FILE_FLAG_OPEN_REPARSE_POINT | Win32API.FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);
            if (handle.IsInvalid)
                return null;

            var buffer = new byte[Win32API.MAXIMUM_REPARSE_DATA_BUFFER_SIZE];
            if (!Win32API.DeviceIoControl(handle, Win32API.FSCTL_GET_REPARSE_POINT, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out var returned, IntPtr.Zero))
                return null;

            // The data is the reparse tag, the length of what follows the 8-byte header,
            // a version of 4 bytes and then the target as UTF-8
            if (returned < 12 || BitConverter.ToUInt32(buffer, 0) != Win32API.IO_REPARSE_TAG_LX_SYMLINK)
                return null;

            var length = BitConverter.ToUInt16(buffer, 4);
            if (length < 4 || 8 + length > returned)
                return null;

            return System.Text.Encoding.UTF8.GetString(buffer, 12, length - 4);
        }

        public IEnumerable<string> EnumerateFileSystemEntries(PathString path)
            => RemoveTrailingNullEntries(Directory.EnumerateFileSystemEntries(ToWindowsPath(path))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix);

        public IEnumerable<string> EnumerateFiles(PathString path)
            => RemoveTrailingNullEntries(Directory.EnumerateFiles(ToWindowsPath(path))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix);

        public IEnumerable<string> EnumerateFiles(PathString path, string searchPattern, SearchOption searchOption)
            => RemoveTrailingNullEntries(Directory.EnumerateFiles(ToWindowsPath(path), RawFileName.ToWindows(searchPattern), searchOption)).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix);

        public string PathGetFileName(string path)
            => RemoveExtendedDevicePathPrefix(Path.GetFileName(AddExtendedDevicePathPrefix(path)));

        public string? PathGetDirectoryName(string path)
            => Path.GetDirectoryName(AddExtendedDevicePathPrefix(path)) is { } directory ? RemoveExtendedDevicePathPrefix(directory) : null;

        public string PathGetExtension(string path)
            => RemoveExtendedDevicePathPrefix(Path.GetExtension(AddExtendedDevicePathPrefix(path)));

        public string PathChangeExtension(string path, string? extension)
            => RemoveExtendedDevicePathPrefix(Path.ChangeExtension(AddExtendedDevicePathPrefix(path), extension));

        public void DirectorySetLastWriteTimeUtc(PathString path, DateTime time)
        {
            Directory.SetLastWriteTimeUtc(ToWindowsPath(path), time);
        }

        public void DirectorySetCreationTimeUtc(PathString path, DateTime time)
        {
            Directory.SetCreationTimeUtc(ToWindowsPath(path), time);
        }

        public void FileMove(PathString source, PathString target)
        {
            File.Move(ToWindowsPath(source), ToWindowsPath(target));
        }

        public string? GetPathRoot(string path)
            => IsPrefixedWithExtendedDevicePathPrefix(path)
                ? Path.GetPathRoot(path)
                : Path.GetPathRoot(AddExtendedDevicePathPrefix(path)) is { } root ? RemoveExtendedDevicePathPrefix(root) : null;
        public string[] GetDirectories(PathString path)
            => IsPrefixedWithExtendedDevicePathPrefix(path.Path)
                ? RemoveTrailingNullEntries(Directory.GetDirectories(ToWindowsPath(path))).Select(RawFileName.FromWindows).ToArray()
                : RemoveTrailingNullEntries(Directory.GetDirectories(ToWindowsPath(path))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix).ToArray();

        public string[] GetFiles(PathString path)
            => IsPrefixedWithExtendedDevicePathPrefix(path.Path)
                ? RemoveTrailingNullEntries(Directory.GetFiles(ToWindowsPath(path))).Select(RawFileName.FromWindows).ToArray()
                : RemoveTrailingNullEntries(Directory.GetFiles(ToWindowsPath(path))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix).ToArray();

        public string[] GetFiles(PathString path, string searchPattern)
            => IsPrefixedWithExtendedDevicePathPrefix(path.Path)
                ? RemoveTrailingNullEntries(Directory.GetFiles(ToWindowsPath(path), RawFileName.ToWindows(searchPattern))).Select(RawFileName.FromWindows).ToArray()
                : RemoveTrailingNullEntries(Directory.GetFiles(ToWindowsPath(path), RawFileName.ToWindows(searchPattern))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix).ToArray();

        public DateTime GetCreationTimeUtc(PathString path)
            => Directory.GetCreationTimeUtc(ToWindowsPath(path));

        public DateTime GetLastWriteTimeUtc(PathString path)
            => Directory.GetLastWriteTimeUtc(ToWindowsPath(path));

        public IEnumerable<string> EnumerateDirectories(PathString path)
            => IsPrefixedWithExtendedDevicePathPrefix(path.Path)
                ? RemoveTrailingNullEntries(Directory.EnumerateDirectories(ToWindowsPath(path))).Select(RawFileName.FromWindows)
                : RemoveTrailingNullEntries(Directory.EnumerateDirectories(ToWindowsPath(path))).Select(RawFileName.FromWindows).Select(RemoveExtendedDevicePathPrefix);

        public IEnumerable<IFileEntry> EnumerateFileEntries(PathString path)
        {
            // For consistency with previous implementation, enumerate files first and directories after
            var dir = new DirectoryInfo(ToWindowsPath(path));

            foreach (FileInfo file in dir.EnumerateFiles())
                yield return FileEntry(file);

            foreach (DirectoryInfo d in dir.EnumerateDirectories())
                yield return DirectoryEntry(d);
        }

        public void FileCopy(PathString source, PathString target, bool overwrite)
            => File.Copy(ToWindowsPath(source), ToWindowsPath(target), overwrite);

        public string PathGetFullPath(string path)
        {
            // Desired behavior:
            // 1. If path is already prefixed with \\?\, it should be left untouched
            // 2. If path is not already prefixed with \\?\, the return value should also not be prefixed
            // 3. If path is relative or has relative components, that should be resolved by calling Path.GetFullPath()
            // 4. If path is not relative and has no relative components, prefix with \\?\ to prevent normalization from munging "problematic Windows paths"
            return IsPrefixedWithExtendedDevicePathPrefix(path)
                ? path
                : RemoveExtendedDevicePathPrefix(Path.GetFullPath(AddExtendedDevicePathPrefix(path)));
        }

        public IFileEntry DirectoryEntry(PathString path)
            => DirectoryEntry(new DirectoryInfo(ToWindowsPath(path)));

        public IFileEntry DirectoryEntry(DirectoryInfo dInfo)
            => new FileEntry(RawFileName.FromWindows(dInfo.Name), 0, dInfo.LastAccessTime, dInfo.LastWriteTime)
            {
                IsFolder = true
            };

        public IFileEntry FileEntry(PathString path)
            => FileEntry(new FileInfo(ToWindowsPath(path)));

        public IFileEntry FileEntry(FileInfo fileInfo)
        {
            var lastAccess = new DateTime();
            try
            {
                // Internally this will convert the FILETIME value from Windows API to a
                // DateTime. If the value represents a date after 12/31/9999 it will throw
                // ArgumentOutOfRangeException, because this is not supported by DateTime.
                // Some file systems seem to set strange access timestamps on files, which
                // may lead to this exception being thrown. Since the last accessed
                // timestamp is not important such exeptions are just silently ignored.
                lastAccess = fileInfo.LastAccessTime;
            }
            catch { }
            return new FileEntry(RawFileName.FromWindows(fileInfo.Name), fileInfo.Length, lastAccess, fileInfo.LastWriteTime);
        }

        [SupportedOSPlatform("windows")]
        public Dictionary<string, string> GetMetadata(PathString path, bool isSymlink, bool followSymlink)
        {
            var isDirTarget = path.Path.EndsWith(DIRSEP, StringComparison.Ordinal);
            var targetpath = isDirTarget ? path.Path.Substring(0, path.Path.Length - 1) : path.Path;
            var dict = new Dictionary<string, string>();

            FileSystemSecurity rules = isDirTarget ? GetAccessControlDir(targetpath) : GetAccessControlFile(targetpath);
            var objs = new List<FileSystemAccess>();
            foreach (var f in rules.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier)))
                objs.Add(new FileSystemAccess((FileSystemAccessRule)f));

            dict["win-ext:accessrules"] = SerializeObject(objs);

            // Only include the following key when its value is True.
            // This prevents unnecessary 'metadata change' detections when upgrading from
            // older versions (pre-2.0.5.101) that didn't store this value at all.
            // When key is not present, its value is presumed False by the restore code.
            if (rules.AreAccessRulesProtected)
            {
                dict["win-ext:accessrulesprotected"] = "True";
            }

            return dict;
        }

        [SupportedOSPlatform("windows")]
        public void SetMetadata(PathString path, Dictionary<string, string> data, bool restorePermissions)
        {
            if (restorePermissions)
            {
                var isDirTarget = path.Path.EndsWith(DIRSEP, StringComparison.Ordinal);
                var targetpath = isDirTarget ? path.Path.Substring(0, path.Path.Length - 1) : path.Path;

                FileSystemSecurity rules = isDirTarget ? GetAccessControlDir(targetpath) : GetAccessControlFile(targetpath);

                // The key is only stored when the value is True, so without it the rules were inherited.
                // Metadata without any access rules says nothing about the protection.
                if (data.ContainsKey("win-ext:accessrulesprotected") || data.ContainsKey("win-ext:accessrules"))
                {
                    var isProtected = data.TryGetValue("win-ext:accessrulesprotected", out var value) && bool.Parse(value);
                    if (rules.AreAccessRulesProtected != isProtected)
                        rules.SetAccessRuleProtection(isProtected, false);
                }

                if (data.ContainsKey("win-ext:accessrules"))
                {
                    var content = DeserializeObject<FileSystemAccess[]>(data["win-ext:accessrules"]);
                    var c = rules.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier));
                    for (var i = c.Count - 1; i >= 0; i--)
                        rules.RemoveAccessRule((FileSystemAccessRule)c[i]!);

                    Exception? ex = null;

                    // The metadata holds a serialized array, never a JSON null
                    foreach (var r in content!)
                    {
                        // Attempt to apply as many rules as we can
                        try
                        {
                            rules.AddAccessRule(r.Create(rules));
                        }
                        catch (Exception e)
                        {
                            ex = e;
                        }
                    }

                    if (ex != null)
                        throw ex;
                }

                if (isDirTarget)
                    SetAccessControlDir(targetpath, (DirectorySecurity)rules);
                else
                    SetAccessControlFile(targetpath, (FileSecurity)rules);
            }
        }

        public string PathCombine(params string[] paths)
            => Path.Combine(paths);

        /// <inheritdoc />
        public bool SupportsAlternateDataStreams => true;

        /// <inheritdoc />
        public bool IsAlternateDataStream(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            // Extracts the root component (e.g., "C:\", "C:", "\\server\share\", or "\\?\C:\")
            var root = Path.GetPathRoot(path) ?? string.Empty;

            // If a colon exists outside of the root structure, it's an alternate data stream
            return path.AsSpan(root.Length).Contains(':');
        }

        /// <inheritdoc />
        public string GetAlternateDataStreamParent(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            // Extracts the root component (e.g., "C:\", "C:", "\\server\share\", or "\\?\C:\")
            var root = Path.GetPathRoot(path) ?? string.Empty;
            var relativePath = path.AsSpan(root.Length);

            var idx = relativePath.IndexOf(':');
            if (idx < 0)
                return path;

            return root + relativePath.Slice(0, idx).ToString();
        }

        /// <inheritdoc />
        [SupportedOSPlatform("windows")]
        public IEnumerable<string> EnumerateAlternateDataStreams(PathString path)
        {
            var prefixed = ToWindowsPath(path);
            var data = new Win32API.WIN32_FIND_STREAM_DATA();
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = Win32API.FindFirstStreamW(prefixed, Win32API.STREAM_INFO_LEVELS.FindStreamInfoStandard, out data, 0);
                if (handle == new IntPtr(-1))
                    yield break;

                do
                {
                    // Skip the main stream (::$DATA)
                    if (data.cStreamName == "::$DATA")
                        continue;

                    // Clean the stream name by removing the :$DATA suffix
                    var streamName = data.cStreamName;
                    if (streamName.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase))
                        streamName = streamName.Substring(0, streamName.Length - ":$DATA".Length);

                    yield return RawFileName.FromWindows(streamName);
                }
                while (Win32API.FindNextStreamW(handle, out data));
            }
            finally
            {
                if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                    Win32API.FindClose(handle);
            }
        }

        /// <summary>
        /// Returns the length of a file or alternate data stream.
        /// </summary>
        /// <summary>
        /// Reads the attributes, size and time of last write of a file with one query of the file
        /// system, with the values <see cref="GetFileAttributes"/>, <see cref="FileLength"/> and
        /// <see cref="FileGetLastWriteTimeUtc"/> give.
        /// </summary>
        /// <param name="path">The file to examine</param>
        /// <returns>The values, or <c>null</c> if there is no file at the path, or it is one whose values are read in other ways: an alternate data stream or a reparse point</returns>
        public static (FileAttributes Attributes, long Length, DateTime LastWriteTimeUtc)? TryGetFileStat(PathString path)
        {
            // The size of a stream is read from a handle to it
            if (new SystemIOWindows().IsAlternateDataStream(path.Path))
                return null;

            // The values are cached from one read of the file
            var info = new FileInfo(ToWindowsPath(path));
            if (!info.Exists)
                return null;

            // A symlink, a junction or a file that is fetched on demand
            var attributes = info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return null;

            return (attributes, info.Length, info.LastWriteTimeUtc);
        }

        public long FileLength(PathString path)
        {
            if (!IsAlternateDataStream(path.Path))
                return new FileInfo(ToWindowsPath(path)).Length;

            using SafeFileHandle handle = Win32API.CreateFileW(
                        ToWindowsPath(path),
                        Win32API.FILE_READ_ATTRIBUTES,
                        Win32API.FILE_SHARE_READ | Win32API.FILE_SHARE_WRITE | Win32API.FILE_SHARE_DELETE, // Broad sharing flags avoid collisions
                        IntPtr.Zero,
                        Win32API.OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open handle to alternative data stream ");

            // Retrieve the size directly from the stream handle
            if (!Win32API.GetFileSizeEx(handle, out long streamSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to retrieve alternate data stream size.");

            return streamSize;
        }

        /// <summary>
        /// Reports whether the path is a directory junction, as opposed to a symbolic link.
        /// Both are reparse points with a target, but of different kinds.
        /// </summary>
        /// <param name="path">The path to check, with or without a trailing separator</param>
        /// <returns><c>true</c> if the path is a junction; <c>false</c> if it is not, or cannot be read.</returns>
        public bool IsJunction(string path)
            => HasReparseTag(path, Win32API.IO_REPARSE_TAG_MOUNT_POINT);

        /// <summary>
        /// Reports whether the path is an app execution alias, which starts an app from the Microsoft Store.
        /// It looks like an empty file, but cannot be opened, and Windows makes it when the app is installed.
        /// </summary>
        /// <param name="path">The path to check</param>
        /// <returns><c>true</c> if the path is an app execution alias; <c>false</c> if it is not, or cannot be read.</returns>
        public bool IsAppExecutionAlias(string path)
            => HasReparseTag(path, Win32API.IO_REPARSE_TAG_APPEXECLINK);

        /// <summary>
        /// Reports whether the path is a reparse point of a given kind
        /// </summary>
        /// <param name="path">The path to check, with or without a trailing separator</param>
        /// <param name="tag">The reparse tag to check for</param>
        /// <returns><c>true</c> if the path is a reparse point with the tag; <c>false</c> if it is not, or cannot be read.</returns>
        private static bool HasReparseTag(string path, uint tag)
        {
            var handle = Win32API.FindFirstFileW(ToWindowsPath(new PathString(path.TrimEnd(Path.DirectorySeparatorChar))), out var data);
            if (handle == new IntPtr(-1))
                return false;
            Win32API.FindClose(handle);

            return (data.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0
                && data.dwReserved0 == tag;
        }

        /// <summary>
        /// Makes a directory junction. Unlike a symbolic link, a junction needs no privilege
        /// to make. .NET has no call for it, so the reparse data is set directly.
        /// </summary>
        /// <param name="junction">The path of the junction to make</param>
        /// <param name="target">The folder it points to; a relative path is taken from the folder that holds the junction</param>
        public void CreateJunction(string junction, string target)
        {
            if (FileExists(new PathString(junction)) || DirectoryExists(new PathString(junction)))
                throw new IOException(string.Format("File already exists: {0}", junction));

            junction = RawFileName.ToWindows(junction);
            target = RawFileName.ToWindows(target);

            // The name the file system follows is in the NT form, and must be absolute
            var fullTarget = target.StartsWith(ExtendedDevicePathPrefix, StringComparison.Ordinal)
                ? target.Substring(ExtendedDevicePathPrefix.Length)
                : Path.GetFullPath(target, Path.GetDirectoryName(junction.TrimEnd(Path.DirectorySeparatorChar)) ?? "");
            // Encoding.Unicode would replace a surrogate that is not part of a pair
            var substituteName = MemoryMarshal.AsBytes((@"\??\" + fullTarget).AsSpan()).ToArray();
            var printName = MemoryMarshal.AsBytes(fullTarget.AsSpan()).ToArray();

            // REPARSE_DATA_BUFFER with a MountPointReparseBuffer: the two names follow each
            // other in the path buffer, each ending with a null character
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.Unicode, true))
            {
                w.Write(Win32API.IO_REPARSE_TAG_MOUNT_POINT);
                w.Write((ushort)(8 + substituteName.Length + 2 + printName.Length + 2));
                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write((ushort)substituteName.Length);
                w.Write((ushort)(substituteName.Length + 2));
                w.Write((ushort)printName.Length);
                w.Write(substituteName);
                w.Write((ushort)0);
                w.Write(printName);
                w.Write((ushort)0);
            }
            var buffer = ms.ToArray();

            var path = AddExtendedDevicePathPrefix(junction.TrimEnd(Path.DirectorySeparatorChar));
            Directory.CreateDirectory(path);
            try
            {
                using var handle = Win32API.CreateFileW(path, Win32API.GENERIC_WRITE, 0, IntPtr.Zero, Win32API.OPEN_EXISTING,
                    Win32API.FILE_FLAG_BACKUP_SEMANTICS | Win32API.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Unable to open the folder for the junction: {junction}");

                if (!Win32API.DeviceIoControl(handle, Win32API.FSCTL_SET_REPARSE_POINT, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Unable to create junction: {junction}");
            }
            catch
            {
                // Do not leave the empty folder behind in place of the junction
                try { Directory.Delete(path); }
                catch { }
                throw;
            }
        }

        public void CreateSymlink(PathString symlinkfile, PathString target, bool asDir)
        {
            if (FileExists(symlinkfile) || DirectoryExists(symlinkfile))
                throw new IOException(string.Format("File already exists: {0}", symlinkfile));


            if (asDir)
            {
                Directory.CreateSymbolicLink(ToWindowsPath(symlinkfile), RawFileName.ToWindows(target.Path));
            }
            else
            {
                File.CreateSymbolicLink(ToWindowsPath(symlinkfile), RawFileName.ToWindows(target.Path));
            }

            //Sadly we do not get a notification if the creation fails :(
            FileAttributes attr = 0;
            if ((!asDir && FileExists(symlinkfile)) || (asDir && DirectoryExists(symlinkfile)))
                try { attr = GetFileAttributes(symlinkfile); }
                catch { }

            if ((attr & FileAttributes.ReparsePoint) == 0)
                throw new IOException(string.Format("Unable to create symlink, check account permissions: {0}", symlinkfile));
        }

        /// <inheritdoc />
        public FileStream FileOpenReadWriteOwnerOnly(PathString path, bool mustCreate, out Exception? limitError)
        {
            limitError = null;
            // The stream is not shared, so nobody else can open the file before
            // the permissions it inherited from the folder are replaced
            var stream = mustCreate
                ? new FileStream(ToWindowsPath(path), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                : FileOpenReadWrite(path);
            try
            {
                // A file that is made here has the owner a new file gets, which it keeps, so it does
                // not differ from other new files once it has its permissions. A file that was there
                // can have an owner that is free to change the permissions back, and is taken over.
                var file = new FileInfo(ToWindowsPath(path));
                var owner = file.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                var trustedOwner = owner != null && (owner.Equals(CURRENT_USER_SID) || owner.Equals(LOCAL_SYSTEM_SID) || owner.Equals(ADMINISTRATORS_SID));
                file.SetAccessControl(CreateUserRWOnlySecurity(!trustedOwner));
            }
            catch (Exception ex)
            {
                limitError = ex;
                // A filesystem without permissions, such as FAT or exFAT, refuses the change
                Duplicati.Library.Logging.Log.WriteVerboseMessage(Duplicati.Library.Logging.Log.LogTagFromType<SystemIOWindows>(), "OwnerOnlyPermissionsNotSet", ex, "Failed to limit \"{0}\" to the current user: {1}", path.Path, ex.Message);
            }

            return stream;
        }

        /// <inheritdoc />
        public void FileSetPermissionDefault(PathString path)
        {
            var rules = (FileSecurity)GetAccessControlFile(path.Path);

            // Without protection the file inherits from its folder again, and the rules of its own are
            // removed, which leaves what a new file in the folder has
            rules.SetAccessRuleProtection(false, false);
            var own = rules.GetAccessRules(true, false, typeof(SecurityIdentifier));
            for (var i = own.Count - 1; i >= 0; i--)
                rules.RemoveAccessRuleSpecific((FileSystemAccessRule)own[i]!);

            SetAccessControlFile(path.Path, rules);
        }

        /// <summary>
        /// Restricts the file so only the current user, SYSTEM and Administrators have full control, with inheritance disabled.
        /// </summary>
        /// <param name="path">The file to set permissions on.</param>
        public void FileSetPermissionUserRWOnly(PathString path)
            => new FileInfo(path.Path).SetAccessControl(CreateUserRWOnlySecurity(true));

        /// <summary>
        /// Creates the security settings of a file that only the current user, SYSTEM and Administrators have full control of, with inheritance disabled.
        /// </summary>
        /// <param name="setOwner"><c>true</c> to make the current user the owner, <c>false</c> to leave the owner as it is.</param>
        /// <returns>The security settings to apply to the file.</returns>
        private static FileSecurity CreateUserRWOnlySecurity(bool setOwner)
        {
            // Create directory security settings
            var security = new FileSecurity();

            // Remove inherited permissions to ensure only the current user has access
            security.SetAccessRuleProtection(true, false);

            var users = new[] {
                CURRENT_USER_SID,
                LOCAL_SYSTEM_SID,
                ADMINISTRATORS_SID
            }.ToHashSet();

            // Grant the users read access
            foreach (var user in users)
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow
                ));

            // Explicitly set the owner to the current user so the applied state matches what
            // HasPermissionUserRWOnly verifies. Without this, the owner is whatever the
            // filesystem assigned at creation (e.g. the Administrators group or a different
            // account), which could cause the verification to reject a file we just locked down.
            if (setOwner)
                TrySetOwner(security, CURRENT_USER_SID);

            return security;
        }

        /// <summary>
        /// Opens a file so that its permissions can be changed through the handle. A file can be moved while
        /// it is open like this, and the handle then still is to the file that was moved, whatever is at
        /// its path afterwards.
        /// </summary>
        /// <param name="path">The file to open.</param>
        /// <returns>The open file</returns>
        public FileStream FileOpenForPermissionChange(PathString path)
            => new FileInfo(path.Path).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.ChangePermissions, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None, null);

        /// <summary>
        /// Makes an open file take its permissions from the folder it is in, if it has been set to not inherit them.
        /// A file keeps its permissions when it is moved inside a volume, so a file that was restricted with
        /// <see cref="FileSetPermissionUserRWOnly"/> stays restricted in the folder it is moved to.
        /// A file that already inherits its permissions is left as it is, and so is a file in a folder that
        /// has no permissions for a file to inherit.
        /// </summary>
        /// <param name="file">The file to set permissions on, opened with <see cref="FileOpenForPermissionChange"/>.</param>
        /// <param name="folder">The folder that the file is in.</param>
        /// <returns><c>true</c> if the permissions were changed; <c>false</c> if the file already inherits them, or the folder has none to give</returns>
        public bool FileSetPermissionInherited(FileStream file, PathString folder)
        {
            if (!file.GetAccessControl().AreAccessRulesProtected)
                return false;

            // Without a permission to inherit, the file would be left with an empty list, which denies all access.
            // A new file in such a folder gets the default permissions of the account that makes it, and the
            // permissions of a temporary file are the closest to those.
            if (!new DirectoryInfo(folder.Path).GetAccessControl(AccessControlSections.Access)
                    .GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Any(x => x.AccessControlType == AccessControlType.Allow && x.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit)))
                return false;

            // An empty list that is not protected leaves only the permissions of the folder.
            // The owner is not touched, as changing it can require a privilege.
            var security = new FileSecurity();
            security.SetAccessRuleProtection(false, false);
            file.SetAccessControl(security);
            return true;
        }

        /// <summary>
        /// Attempts to set the owner of the security descriptor to the current user, so that a
        /// file or directory locked down by <see cref="FileSetPermissionUserRWOnly"/> or
        /// <see cref="DirectorySetPermissionUserRWOnly"/> has a trusted owner that
        /// <see cref="HasPermissionUserRWOnly"/> will accept. Setting the owner can require the
        /// SeRestorePrivilege in some scenarios, so failures are ignored: the existing owner may
        /// already be a trusted principal (SYSTEM or Administrators), which verification accepts.
        /// </summary>
        /// <param name="security">The security descriptor to update.</param>
        /// <param name="userId">The id of the user to set as owner</param>
        private static void TrySetOwner(FileSystemSecurity security, SecurityIdentifier userId)
        {
            try
            {
                security.SetOwner(userId);
            }
            catch
            {
                // Best-effort: the owner may already be a trusted principal, which is accepted
                // by the verification. Setting a new owner can require additional privileges.
            }
        }

        /// <summary>
        /// Restricts the directory so only the current user, SYSTEM and Administrators have full control, with inheritance disabled.
        /// </summary>
        /// <param name="path">The directory to set permissions on.</param>
        /// <param name="excludeCurrentUser">Do not include the current user.</param>
        public void DirectorySetPermissionUserRWOnly(PathString path, bool excludeCurrentUser)
        {
            // Create directory security settings
            var security = new DirectorySecurity();

            // Remove inherited permissions to ensure only the current user has access
            security.SetAccessRuleProtection(true, false);

            var self = excludeCurrentUser ? ADMINISTRATORS_SID : CURRENT_USER_SID;

            var users = new[] {
                self,
                LOCAL_SYSTEM_SID,
                ADMINISTRATORS_SID
            }.ToHashSet();

            // Grant the users full access
            foreach (var user in users)
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl, // Using full-control to allow changing permissions as well
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, // Apply to subfolders & files
                    PropagationFlags.None, // Keeps inheritance settings intact
                    AccessControlType.Allow
                ));

            // Explicitly set the owner to the current user so the applied state matches what
            // HasPermissionUserRWOnly verifies. Without this, the owner is whatever the
            // filesystem assigned at creation (e.g. the Administrators group or a different
            // account), which could cause the verification to reject a folder we just locked down.
            TrySetOwner(security, self);

            // Adjust with the new security settings
            new DirectoryInfo(path.Path).SetAccessControl(security);
        }


        /// <summary>
        /// Checks whether the directory has the read-write only permission for the current user,
        /// matching the permissions applied by <see cref="DirectorySetPermissionUserRWOnly"/>.
        /// </summary>
        /// <param name="path">The directory to check permissions on.</param>
        /// <param name="excludeCurrentUser">Do not accept the current user as part of the security check</param>
        /// <param name="detail">A human-readable description of why the check failed, if it did; otherwise <see cref="string.Empty"/>.</param>
        /// <returns><c>true</c> if the directory has the expected permissions; otherwise <c>false</c>.</returns>
        public bool DirectoryHasPermissionUserRWOnly(PathString path, bool excludeCurrentUser, out string detail)
            => HasPermissionUserRWOnly(new DirectoryInfo(path.Path).GetAccessControl(), excludeCurrentUser, "folder", out detail);

        /// <summary>
        /// Verifies that a file or directory access control object grants full control to
        /// only the current user, SYSTEM and Administrators, has inheritance disabled, and is
        /// owned by one of those principals.
        /// </summary>
        /// <param name="security">The access control object for the file or directory.</param>
        /// <param name="excludeCurrentUser">Do not accept the current user as part of the security check</param>
        /// <param name="kind">A label such as "file" or "folder" used in detail messages.</param>
        /// <param name="detail">A human-readable description of why the check failed, if it did; otherwise <see cref="string.Empty"/>.</param>
        /// <returns><c>true</c> if the expected permissions are set; otherwise <c>false</c>.</returns>
        private static bool HasPermissionUserRWOnly(FileSystemSecurity security, bool excludeCurrentUser, string kind, out string detail)
        {
            detail = string.Empty;
            try
            {
                // The owner must be one of the trusted principals. An unexpected owner
                // can modify the DACL regardless of the explicit access rules, which
                // would allow them to grant themselves access later. Any of these principals
                // is privileged and cannot be impersonated by an unprivileged attacker, so all
                // three are accepted. DirectorySetPermissionUserRWOnly explicitly sets the owner
                // to the current user, so a folder we lock down always satisfies this check.
                var expected = new[] { excludeCurrentUser ? ADMINISTRATORS_SID : CURRENT_USER_SID, LOCAL_SYSTEM_SID, ADMINISTRATORS_SID }.ToHashSet();
                var ownerRef = security.GetOwner(typeof(SecurityIdentifier));
                var owner = ownerRef as SecurityIdentifier;
                if (owner == null || !expected.Contains(owner))
                {
                    detail = $"the {kind} owner is {(ownerRef == null ? "(unknown)" : ownerRef.Value)} but expected one of SYSTEM, Administrators or the current user";
                    return false;
                }

                // Inheritance must be disabled (protected from parent), matching SetAccessRuleProtection(true, false)
                if (!security.AreAccessRulesProtected)
                {
                    detail = $"the {kind} inherits permissions from its parent";
                    return false;
                }

                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                var found = new HashSet<SecurityIdentifier>();

                foreach (var rule in rules.Cast<FileSystemAccessRule>())
                {
                    // Any deny rule means the entry is not in the expected secure state
                    if (rule.AccessControlType == AccessControlType.Deny)
                    {
                        detail = $"a deny access rule is present for {rule.IdentityReference}";
                        return false;
                    }

                    // Only allow rules for the expected SIDs are permitted
                    if (!expected.Contains(rule.IdentityReference))
                    {
                        detail = $"an unexpected access rule grants rights to {rule.IdentityReference}";
                        return false;
                    }

                    found.Add((SecurityIdentifier)rule.IdentityReference);
                }

                // All expected SIDs must be present
                if (found.Count != expected.Count)
                {
                    var missing = expected.Except(found).Select(x => x.ToString());
                    detail = $"missing access rules for: {string.Join(", ", missing)}";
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
        #endregion
    }
}

