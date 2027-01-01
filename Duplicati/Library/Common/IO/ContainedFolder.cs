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
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Mono.Unix.Native;

namespace Duplicati.Library.Common.IO;

/// <summary>
/// An open folder that is known to be inside another folder, with the file operations that are
/// done on the entries in it by name.
/// </summary>
/// <remarks>
/// A path that is checked and then used can lead somewhere else when it is used: a folder in it
/// can be replaced by a link in between. Here the folder is opened first and the open folder is
/// what is checked, so the answer cannot change afterwards.
/// On Linux and macOS the entries are then reached through the open folder, and no path is
/// followed again. On Windows the open folder keeps the folders above it from being renamed or
/// deleted, the entries are reached by the path the folder was found to have, which has no links
/// in it, and a file that is opened is itself checked to be inside.
/// </remarks>
public sealed class ContainedFolder : IDisposable
{
    /// <summary>
    /// The number of folders that are passed on the way up before giving up
    /// </summary>
    private const int MaxDepth = 4096;

    /// <summary>
    /// The open folder
    /// </summary>
    private readonly SafeFileHandle m_handle;

    /// <summary>
    /// The path the folder was opened with, for messages
    /// </summary>
    private readonly string m_path;

    /// <summary>
    /// On Windows, the path of the folder with no links in it, and that of the folder it is inside
    /// </summary>
    private readonly string? m_realPath, m_realRoot;

    private ContainedFolder(SafeFileHandle handle, string path, string? realPath, string? realRoot)
    {
        m_handle = handle;
        m_path = path;
        m_realPath = realPath;
        m_realRoot = realRoot;
    }

    /// <summary>
    /// Opens a folder if it is inside another folder, or is that folder, wherever the links in the two paths lead
    /// </summary>
    /// <param name="folder">The folder to open</param>
    /// <param name="root">The folder it has to be inside</param>
    /// <returns>The open folder, or <c>null</c> if it is not inside</returns>
    public static ContainedFolder? TryOpen(string folder, string root)
    {
        if (OperatingSystem.IsWindows())
            return TryOpenWindows(folder, root);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return TryOpenUnix(folder, root);
        throw new PlatformNotSupportedException();
    }

    /// <summary>
    /// Opens a file in the folder for writing, and creates it if it is not there. What the file holds is kept.
    /// </summary>
    /// <param name="name">The name of the file in the folder</param>
    /// <param name="access">Write, or read and write</param>
    /// <param name="ownerOnly"><c>true</c> to limit the file to its owner, as <see cref="ISystemIO.FileOpenReadWriteOwnerOnly"/> does</param>
    /// <param name="limitError">The reason the file is not limited to its owner, when that was asked for</param>
    /// <returns>The stream, or <c>null</c> if the name is a link that is not followed, or that leads out of the folder this one is inside</returns>
    public FileStream? OpenFile(string name, FileAccess access, bool ownerOnly, out Exception? limitError)
    {
        CheckName(name);
        if (OperatingSystem.IsWindows())
            return OpenFileWindows(name, access, ownerOnly, out limitError);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return OpenFileUnix(name, access, ownerOnly, out limitError);
        throw new PlatformNotSupportedException();
    }

    /// <summary>
    /// Deletes a file in the folder. A link is deleted, not what it leads to, and a missing file is not an error.
    /// </summary>
    /// <param name="name">The name of the file in the folder</param>
    public void DeleteFile(string name)
    {
        CheckName(name);
        if (OperatingSystem.IsWindows())
            SystemIO.IO_OS.FileDelete(new PathString(EntryPath(name)));
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            DeleteFileUnix(name);
        else
            throw new PlatformNotSupportedException();
    }

    /// <summary>
    /// Moves a file in the folder to a name that is not taken, in this folder or in another one
    /// </summary>
    /// <param name="name">The name of the file in the folder</param>
    /// <param name="target">The folder to move the file to</param>
    /// <param name="targetName">The name of the file in that folder</param>
    public void MoveFile(string name, ContainedFolder target, string targetName)
    {
        CheckName(name);
        CheckName(targetName);
        if (OperatingSystem.IsWindows())
            SystemIO.IO_OS.FileMove(new PathString(EntryPath(name)), new PathString(target.EntryPath(targetName)));
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            MoveFileUnix(name, target, targetName);
        else
            throw new PlatformNotSupportedException();
    }

    /// <inheritdoc />
    public void Dispose()
        => m_handle.Dispose();

    /// <summary>
    /// A name with a separator in it is a path, which would be followed out of the folder
    /// </summary>
    private static void CheckName(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOf(Path.DirectorySeparatorChar) >= 0 || name.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            throw new ArgumentException($"\"{name}\" is not the name of an entry in a folder", nameof(name));
    }

    #region Linux and macOS

    /// <summary>
    /// The file descriptor of the open folder
    /// </summary>
    private int Descriptor => (int)m_handle.DangerousGetHandle();

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static ContainedFolder? TryOpenUnix(string folder, string root)
    {
        if (Syscall.stat(RawFileName.ToMonoForm(root), out var rootStat) != 0)
            throw RawPathIO.Error(root);

        var fd = Syscall.open(RawFileName.ToMonoForm(folder), OpenFlags.O_RDONLY | OpenFlags.O_DIRECTORY | OpenFlags.O_CLOEXEC);
        if (fd < 0)
            throw RawPathIO.Error(folder);

        var handle = new SafeFileHandle(fd, true);
        try
        {
            if (IsInside(fd, rootStat, folder))
                return new ContainedFolder(handle, folder, null, null);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        handle.Dispose();
        return null;
    }

    /// <summary>
    /// Goes up from an open folder until the root folder or the top of the filesystem is met. The
    /// parent of an open folder is the folder it is in, whatever links were followed to open it.
    /// </summary>
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static bool IsInside(int folder, Stat root, string path)
    {
        var current = folder;
        try
        {
            if (Syscall.fstat(current, out var stat) != 0)
                throw RawPathIO.Error(path);

            for (var i = 0; i < MaxDepth; i++)
            {
                if (stat.st_dev == root.st_dev && stat.st_ino == root.st_ino)
                    return true;

                var parent = Syscall.openat(current, "..", OpenFlags.O_RDONLY | OpenFlags.O_DIRECTORY | OpenFlags.O_CLOEXEC, 0);
                if (parent < 0)
                    throw RawPathIO.Error(path);
                if (current != folder)
                    Syscall.close(current);
                current = parent;

                if (Syscall.fstat(current, out var parentStat) != 0)
                    throw RawPathIO.Error(path);

                // The top folder is its own parent
                if (parentStat.st_dev == stat.st_dev && parentStat.st_ino == stat.st_ino)
                    return false;
                stat = parentStat;
            }

            return false;
        }
        finally
        {
            if (current != folder)
                Syscall.close(current);
        }
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private FileStream? OpenFileUnix(string name, FileAccess access, bool ownerOnly, out Exception? limitError)
    {
        limitError = null;
        var flags = (access == FileAccess.Write ? OpenFlags.O_WRONLY : OpenFlags.O_RDWR) | OpenFlags.O_CREAT | OpenFlags.O_NOFOLLOW | OpenFlags.O_CLOEXEC;
        var mode = ownerOnly ? FilePermissions.S_IRUSR | FilePermissions.S_IWUSR : FilePermissions.DEFFILEMODE;
        var fd = OpenAt(Descriptor, name, flags, mode);
        if (fd < 0)
        {
            // What a link is refused with: ELOOP on Linux and macOS, EMLINK on some other systems
            if (Stdlib.GetLastError() is Errno.ELOOP or Errno.EMLINK)
                return null;
            throw RawPathIO.Error(Path.Combine(m_path, name));
        }

        var handle = new SafeFileHandle(fd, true);

        // .NET takes this lock on a file it opens for one user alone, and refuses a file that
        // is held open. A filesystem without such locks gives another error, which is ignored.
        if (flock(fd, LOCK_EX | LOCK_NB) != 0 && Stdlib.GetLastError() == Errno.EWOULDBLOCK)
        {
            handle.Dispose();
            throw new IOException($"The process cannot access the file \"{Path.Combine(m_path, name)}\" because it is being used by another process.");
        }

        var stream = new FileStream(handle, access);
        if (ownerOnly)
            limitError = SystemIOLinux.LimitToOwner(stream.SafeFileHandle, Path.Combine(m_path, name));
        return stream;
    }

    /// <summary>
    /// Opens an entry of an open folder, and creates it with the permissions given
    /// </summary>
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static int OpenAt(int folder, string name, OpenFlags flags, FilePermissions mode)
    {
        if (!(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
            return Syscall.openat(folder, RawFileName.ToMonoForm(name), flags, mode);

        // The permissions are an optional argument of openat. On Apple arm64 such an argument is
        // passed on the stack and not in the next free register, where a call with a fixed list
        // of arguments puts it, and the file would get whatever is on the stack as its permissions.
        // With the registers filled up, the argument is the first one that goes on the stack.
        var bytes = RawFileName.Decode(name);
        var terminated = new byte[bytes.Length + 1];
        bytes.CopyTo(terminated, 0);
        return openat_apple_arm64(folder, terminated, NativeConvert.FromOpenFlags(flags), 0, 0, 0, 0, 0, (int)NativeConvert.FromFilePermissions(mode));
    }

    /// <summary>The lock that only one open file can hold</summary>
    private const int LOCK_EX = 2;
    /// <summary>Fail when the lock is taken, in place of waiting for it</summary>
    private const int LOCK_NB = 4;

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int openat_apple_arm64(int dirfd, byte[] pathname, int flags, nint unused3, nint unused4, nint unused5, nint unused6, nint unused7, int mode);

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private void DeleteFileUnix(string name)
    {
        if (Syscall.unlinkat(Descriptor, RawFileName.ToMonoForm(name), 0) != 0 && Stdlib.GetLastError() != Errno.ENOENT)
            throw RawPathIO.Error(Path.Combine(m_path, name));
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private void MoveFileUnix(string name, ContainedFolder target, string targetName)
    {
        var unixTarget = RawFileName.ToMonoForm(targetName);
        if (Syscall.fstatat(target.Descriptor, unixTarget, out _, AtFlags.AT_SYMLINK_NOFOLLOW) == 0)
            throw new IOException($"The file \"{Path.Combine(target.m_path, targetName)}\" already exists");
        if (Syscall.renameat(Descriptor, RawFileName.ToMonoForm(name), target.Descriptor, unixTarget) != 0)
            throw RawPathIO.Error(Path.Combine(m_path, name));
    }

    #endregion

    #region Windows

    /// <summary>
    /// The path of an entry in the folder, with no links in the folders of it. The path is in
    /// text form, as <see cref="SystemIO.IO_OS"/> takes it, so the path Windows gave is encoded
    /// and the name is left as it is: decoding the path a second time could change it.
    /// </summary>
    private string EntryPath(string name)
        => Path.Combine(RawFileName.FromWindows(m_realPath ?? throw new InvalidOperationException("The folder has no path")), name);

    [SupportedOSPlatform("windows")]
    private static ContainedFolder? TryOpenWindows(string folder, string root)
    {
        string realRoot;
        using (var rootHandle = OpenFolderHandle(root))
            realRoot = GetFinalPath(rootHandle, root);

        // The handle is not shared for deletion, so neither this folder nor a folder above it
        // can be renamed or deleted, and so replaced by a link, while it is open
        var handle = OpenFolderHandle(folder);
        try
        {
            var realPath = GetFinalPath(handle, folder);
            if (IsInsideWindows(realPath, realRoot))
                return new ContainedFolder(handle, folder, realPath, realRoot);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        handle.Dispose();
        return null;
    }

    [SupportedOSPlatform("windows")]
    private FileStream? OpenFileWindows(string name, FileAccess access, bool ownerOnly, out Exception? limitError)
    {
        limitError = null;
        var path = new PathString(EntryPath(name));
        var stream = ownerOnly
            ? SystemIO.IO_OS.FileOpenReadWriteOwnerOnly(path, false, out limitError)
            : access == FileAccess.Write
                ? SystemIO.IO_OS.FileOpenWrite(path)
                : SystemIO.IO_OS.FileOpenReadWrite(path);

        try
        {
            // The name can be a link to a file, which is followed when the file is opened
            if (IsInsideWindows(GetFinalPath(stream.SafeFileHandle, path.Path), m_realRoot!)) // Set with the path on Windows
                return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        stream.Dispose();
        return null;
    }

    /// <summary>
    /// Compares two paths that have no links in them
    /// </summary>
    private static bool IsInsideWindows(string realPath, string realRoot)
    {
        realRoot = realRoot.TrimEnd('\\');
        return realPath.Length == realRoot.Length
            ? string.Equals(realPath, realRoot, StringComparison.OrdinalIgnoreCase)
            : realPath.StartsWith(realRoot + "\\", StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenFolderHandle(string path)
    {
        // A handle that asks for no access is left out when the sharing of a folder is checked,
        // and the folder could then be renamed while the handle is open
        var handle = CreateFileW(ToExtendedPath(path), FILE_LIST_DIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND
            ? new DirectoryNotFoundException($"Could not find the folder \"{path}\"")
            : new IOException($"Failed to open the folder \"{path}\": {new Win32Exception(error).Message}", new Win32Exception(error));
    }

    /// <summary>
    /// Returns the full path to give Windows, with the extended device path prefix
    /// </summary>
    /// <remarks>
    /// Without the prefix Windows, and <see cref="Path.GetFullPath(string)"/>, remove the dots and
    /// spaces a name ends with, and the path is then that of another folder. The prefix is put on
    /// first, so a path that is already a full one is not changed. A relative path cannot have the
    /// prefix until it has been made a full one, and loses such dots and spaces as it always has.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private static string ToExtendedPath(string path)
        => SystemIOWindows.AddExtendedDevicePathPrefix(Path.GetFullPath(SystemIOWindows.AddExtendedDevicePathPrefix(RawFileName.ToWindows(path))));

    /// <summary>
    /// Returns the path of an open file or folder, where every link has been followed
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string GetFinalPath(SafeFileHandle handle, string path)
    {
        // A volume that has no drive letter only has a path with the name of the volume
        foreach (var flags in new[] { VOLUME_NAME_DOS, VOLUME_NAME_GUID })
        {
            var buffer = new char[1024];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, flags);
            if (length > buffer.Length)
            {
                buffer = new char[length];
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, flags);
            }

            if (length > 0 && length <= buffer.Length)
                return new string(buffer, 0, (int)length).TrimEnd('\0');
        }

        var error = Marshal.GetLastWin32Error();
        throw new IOException($"Failed to find where \"{path}\" is: {new Win32Exception(error).Message}", new Win32Exception(error));
    }

    private const uint FILE_LIST_DIRECTORY = 0x1;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint VOLUME_NAME_DOS = 0x0;
    private const uint VOLUME_NAME_GUID = 0x1;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    #endregion
}
