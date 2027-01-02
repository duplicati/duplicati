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
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Mono.Unix;
using Mono.Unix.Native;

namespace Duplicati.Library.Common.IO;

/// <summary>
/// File operations on Linux and macOS for paths in the text form of <see cref="RawFileName"/>. .NET can
/// neither find nor create a name whose bytes are not valid UTF-8, so these go through libc with
/// the bytes of the name. Each operation does what the .NET call it stands in for does.
/// </summary>
public static class RawPathIO
{
    /// <summary>
    /// Returns <c>true</c> if the path must be handled by this class: on Linux and macOS, a path that holds
    /// a character standing for a byte
    /// </summary>
    /// <param name="path">The path to examine</param>
    /// <returns><c>true</c> if the path needs the raw operations</returns>
    public static bool IsRaw(string? path)
        => RawFileName.NamesAreBytes && RawFileName.HasEscapes(path);

    /// <summary>
    /// Lists the entries of a folder with the names in text form, as
    /// <see cref="Directory.GetDirectories(string)"/> and <see cref="Directory.GetFiles(string)"/>
    /// would: a symbolic link to a folder is listed as a folder.
    /// </summary>
    /// <param name="path">The folder to list</param>
    /// <returns>The full paths of the folders and of the files</returns>
    public static (string[] Folders, string[] Files) List(string path)
    {
        var folders = new List<string>();
        var files = new List<string>();
        var unixFolder = RawFileName.ToMonoForm(path);
        var entries = new UnixDirectoryInfo(unixFolder).GetEntries();
        foreach (var e in entries)
        {
            if (e.d_name == "." || e.d_name == "..")
                continue;

            var full = Path.Combine(path, RawFileName.FromUnix(e.d_name));
            var isFolder = e.d_type switch
            {
                4 => true, // DT_DIR
                10 or 0 => Syscall.stat(Path.Combine(unixFolder, e.d_name), out var st) == 0 && IsDirectory(st), // DT_LNK, DT_UNKNOWN
                _ => false
            };
            (isFolder ? folders : files).Add(full);
        }
        return (folders.ToArray(), files.ToArray());
    }

    /// <summary>
    /// The options <see cref="Directory.GetDirectories(string)"/> and <see cref="Directory.GetFiles(string)"/> list with
    /// </summary>
    private static readonly EnumerationOptions ListOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        MatchType = MatchType.Win32,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    /// <summary>
    /// Lists the folders or the files of a folder. On Linux and macOS the folder is listed through
    /// <see cref="List"/> when its path is in raw form, or when it holds a name .NET cannot list as it is.
    /// That is decided from all the entries of the folder, as .NET can sort an entry with such a name into
    /// the wrong list: it cannot examine a symbolic link to a folder, or an entry whose type the file
    /// system does not give, and lists it as a file. The names are examined in the same read of the
    /// folder that lists it, so a folder without such names is read once, as .NET does.
    /// </summary>
    /// <param name="path">The folder to list</param>
    /// <param name="folders"><c>true</c> to list the folders, <c>false</c> to list the files</param>
    /// <returns>The full paths of the folders or of the files</returns>
    private static string[] ListEntries(string path, bool folders)
    {
        if (!RawFileName.NamesAreBytes)
            return folders ? Directory.GetDirectories(path) : Directory.GetFiles(path);

        if (!IsRaw(path))
        {
            var needsRaw = false;
            var entries = new FileSystemEnumerable<string>(path, (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath(), ListOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    // Once a name needs the raw listing the result is dropped, so the rest is
                    // skipped without examining it
                    if (needsRaw || RawFileName.NeedsRawListing(entry.FileName))
                    {
                        needsRaw = true;
                        return false;
                    }
                    return entry.IsDirectory == folders;
                }
            };

            var result = entries.ToArray();
            if (!needsRaw)
                return result;
        }

        var (rawFolders, rawFiles) = List(path);
        return folders ? rawFolders : rawFiles;
    }

    /// <summary>
    /// Lists the folders of a folder, taking the raw names when .NET cannot list them
    /// </summary>
    /// <param name="path">The folder to list</param>
    /// <returns>The full paths of the folders</returns>
    public static string[] GetDirectories(string path)
        => ListEntries(path, true);

    /// <summary>
    /// Lists the files of a folder, taking the raw names when .NET cannot list them
    /// </summary>
    /// <param name="path">The folder to list</param>
    /// <returns>The full paths of the files</returns>
    public static string[] GetFiles(string path)
        => ListEntries(path, false);

    /// <summary>
    /// Moves a folder; the target must not exist, as with <see cref="Directory.Move(string, string)"/>
    /// </summary>
    /// <param name="source">The folder to move</param>
    /// <param name="target">The new path</param>
    public static void MoveDirectory(string source, string target)
    {
        if (!DirectoryExists(source))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{source}'.");
        Move(source, target);
    }

    /// <summary>
    /// Returns <c>true</c> if the path is a file, or a symbolic link that does not point to a folder
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns><c>true</c> if the file exists</returns>
    public static bool FileExists(string path)
    {
        var p = RawFileName.ToMonoForm(path);
        if (Syscall.stat(p, out var st) == 0)
            return !IsDirectory(st);
        // A link whose target is missing is still a file to .NET
        return Syscall.lstat(p, out var lst) == 0 && (lst.st_mode & FilePermissions.S_IFMT) == FilePermissions.S_IFLNK;
    }

    /// <summary>
    /// Returns <c>true</c> if the path is a folder, or a symbolic link to one
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns><c>true</c> if the folder exists</returns>
    public static bool DirectoryExists(string path)
        => Syscall.stat(RawFileName.ToMonoForm(path), out var st) == 0 && IsDirectory(st);

    /// <summary>
    /// Returns the attributes of a file or folder, or -1 if it does not exist, as <see cref="FileSystemInfo.Attributes"/> does
    /// </summary>
    /// <param name="path">The path in text form</param>
    /// <returns>The attributes, or -1</returns>
    /// <exception cref="IOException">The path cannot be examined</exception>
    public static FileAttributes GetAttributesOrMissing(string path)
    {
        if (Syscall.lstat(RawFileName.ToMonoForm(path), out _) == 0)
            return GetAttributes(path);

        var errno = Stdlib.GetLastError();
        if (errno is Errno.ENOENT or Errno.ENOTDIR)
            return (FileAttributes)(-1);
        throw new IOException($"Unable to examine {path}: {errno}");
    }

    /// <summary>
    /// Returns the attributes of the path as <see cref="File.GetAttributes(string)"/> does on Unix
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The attributes</returns>
    public static FileAttributes GetAttributes(string path)
    {
        var p = RawFileName.ToMonoForm(path);
        // The error tells a path that is missing from one that cannot be examined
        if (Syscall.lstat(p, out var lst) != 0)
            throw Error(path);

        var st = lst;
        var isLink = (lst.st_mode & FilePermissions.S_IFMT) == FilePermissions.S_IFLNK;
        if (isLink && Syscall.stat(p, out var target) == 0)
            st = target;

        FileAttributes attributes = default;
        if (IsReadOnly(st))
            attributes |= FileAttributes.ReadOnly;
        if (isLink)
            attributes |= FileAttributes.ReparsePoint;
        if (IsDirectory(st))
            attributes |= FileAttributes.Directory;
        if (Path.GetFileName(path.TrimEnd('/')).StartsWith('.'))
            attributes |= FileAttributes.Hidden;
        return attributes == default ? FileAttributes.Normal : attributes;
    }

    /// <summary>
    /// Sets the read-only attribute as <see cref="File.SetAttributes(string, FileAttributes)"/> does on Unix
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="attributes">The attributes</param>
    public static void SetAttributes(string path, FileAttributes attributes)
    {
        var st = Stat(path, true);
        var mode = st.st_mode & ~FilePermissions.S_IFMT;
        var write = FilePermissions.S_IWUSR | FilePermissions.S_IWGRP | FilePermissions.S_IWOTH;
        var newMode = attributes.HasFlag(FileAttributes.ReadOnly) ? mode & ~write : mode | FilePermissions.S_IWUSR;
        if (newMode != mode)
            Check(Syscall.chmod(RawFileName.ToMonoForm(path), newMode), path);
    }

    /// <summary>
    /// Returns the size of a file
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The size in bytes</returns>
    public static long Length(string path)
        => Stat(path, true).st_size;

    /// <summary>
    /// Returns the last write time of a path, following a symbolic link if its target exists
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The time in UTC</returns>
    public static DateTime GetLastWriteTimeUtc(string path)
    {
        var st = StatOrLink(path);
        return ToDateTime(st.st_mtime, st.st_mtime_nsec);
    }

    /// <summary>
    /// Returns the creation time of a path. On macOS this is the birth time, as .NET gives it. Linux
    /// has no creation time in stat, so there this is the older of the status change and last write
    /// times.
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The time in UTC</returns>
    public static DateTime GetCreationTimeUtc(string path)
    {
        var st = StatOrLink(path);
        if (OperatingSystem.IsMacOS() && TryGetText(path, out var text))
            return IsDirectory(st) ? Directory.GetCreationTimeUtc(text) : File.GetCreationTimeUtc(text);

        var ctime = ToDateTime(st.st_ctime, st.st_ctime_nsec);
        var mtime = ToDateTime(st.st_mtime, st.st_mtime_nsec);
        return ctime < mtime ? ctime : mtime;
    }

    /// <summary>
    /// Sets the last write time of a path, following a symbolic link, and keeps the access time
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="time">The time</param>
    public static void SetLastWriteTimeUtc(string path, DateTime time)
    {
        var ticks = time.ToUniversalTime() - DateTime.UnixEpoch;
        var seconds = (long)Math.Floor(ticks.TotalSeconds);
        var times = new[]
        {
            new Timespec { tv_sec = 0, tv_nsec = Syscall.UTIME_OMIT },
            new Timespec { tv_sec = seconds, tv_nsec = (ticks.Ticks - seconds * TimeSpan.TicksPerSecond) * 100 }
        };
        Check(Syscall.utimensat(Syscall.AT_FDCWD, RawFileName.ToMonoForm(path), times, 0), path);
    }

    /// <summary>
    /// Sets the creation time of a path on macOS, following a symbolic link, as
    /// <see cref="File.SetCreationTimeUtc(string, DateTime)"/> does. Only macOS lets the creation
    /// time be set.
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="time">The time</param>
    public static void SetCreationTimeUtc(string path, DateTime time)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Only macOS lets the creation time be set");

        var st = StatOrLink(path);
        if (!TryGetText(path, out var text))
            throw new IOException($"The creation time of \"{path}\" cannot be set, because its name is not valid UTF-8");

        if (IsDirectory(st))
            Directory.SetCreationTimeUtc(text, time);
        else
            File.SetCreationTimeUtc(text, time);
    }

    /// <summary>
    /// Returns the path with each character that stands for a byte replaced by the text those bytes
    /// spell. On macOS every name is valid UTF-8, so an escape there stands for a real character in
    /// U+EF80 to U+EFFF, and .NET finds the path by this text.
    /// </summary>
    /// <param name="path">The path in text form</param>
    /// <param name="text">The path as .NET takes it</param>
    /// <returns><c>false</c> if the bytes of the path are not valid UTF-8</returns>
    private static bool TryGetText(string path, out string text)
    {
        try
        {
            text = StrictUtf8.GetString(RawFileName.Decode(path));
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = path;
            return false;
        }
    }

    /// <summary>
    /// UTF-8 that throws on bytes that are not valid UTF-8, instead of replacing them
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Opens a file for reading
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The stream</returns>
    public static FileStream OpenRead(string path)
        => Open(path, OpenFlags.O_RDONLY, FileAccess.Read, FilePermissions.DEFFILEMODE);

    /// <summary>
    /// Opens or creates a file for writing, as <see cref="File.OpenWrite(string)"/> does
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The stream</returns>
    public static FileStream OpenWrite(string path)
        => Open(path, OpenFlags.O_WRONLY | OpenFlags.O_CREAT, FileAccess.Write, FilePermissions.DEFFILEMODE);

    /// <summary>
    /// Opens or creates a file for reading and writing
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The stream</returns>
    public static FileStream OpenReadWrite(string path)
        => Open(path, OpenFlags.O_RDWR | OpenFlags.O_CREAT, FileAccess.ReadWrite, FilePermissions.DEFFILEMODE);

    /// <summary>
    /// Opens or creates a file for reading and writing. A file that is created can only be accessed by its owner.
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="mustCreate"><c>true</c> to fail if there is a file at the path</param>
    /// <returns>The stream</returns>
    public static FileStream OpenReadWriteOwnerOnly(string path, bool mustCreate)
        => Open(path, OpenFlags.O_RDWR | OpenFlags.O_CREAT | (mustCreate ? OpenFlags.O_EXCL : 0), FileAccess.ReadWrite, FilePermissions.S_IRUSR | FilePermissions.S_IWUSR);

    /// <summary>
    /// Creates or truncates a file, as <see cref="File.Create(string)"/> does
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The stream</returns>
    public static FileStream Create(string path)
        => Open(path, OpenFlags.O_RDWR | OpenFlags.O_CREAT | OpenFlags.O_TRUNC, FileAccess.ReadWrite, FilePermissions.DEFFILEMODE);

    /// <summary>
    /// Creates a folder and the folders above it that are missing
    /// </summary>
    /// <param name="path">The path</param>
    public static void CreateDirectory(string path)
    {
        var full = path.TrimEnd('/');
        if (full.Length == 0 || DirectoryExists(full))
            return;

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            CreateDirectory(parent);

        if (Syscall.mkdir(RawFileName.ToMonoForm(full), FilePermissions.ACCESSPERMS) != 0 && Stdlib.GetLastError() != Errno.EEXIST)
            throw Error(full);
    }

    /// <summary>
    /// Deletes a folder, and with <paramref name="recursive"/> all it holds. A symbolic link in it
    /// is deleted, not followed.
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="recursive"><c>true</c> to delete the content</param>
    public static void DeleteDirectory(string path, bool recursive)
    {
        var unixPath = RawFileName.ToMonoForm(path);
        if (recursive)
        {
            foreach (var e in new UnixDirectoryInfo(unixPath).GetEntries())
            {
                if (e.d_name == "." || e.d_name == "..")
                    continue;
                var child = Path.Combine(path, RawFileName.FromUnix(e.d_name));
                if (Syscall.lstat(Path.Combine(unixPath, e.d_name), out var st) == 0 && (st.st_mode & FilePermissions.S_IFMT) == FilePermissions.S_IFDIR)
                    DeleteDirectory(child, true);
                else
                    Check(Syscall.unlink(Path.Combine(unixPath, e.d_name)), child);
            }
        }
        Check(Syscall.rmdir(unixPath), path);
    }

    /// <summary>
    /// Deletes a file; a missing file is not an error, as with <see cref="File.Delete(string)"/>
    /// </summary>
    /// <param name="path">The path</param>
    public static void DeleteFile(string path)
    {
        if (Syscall.unlink(RawFileName.ToMonoForm(path)) != 0 && Stdlib.GetLastError() != Errno.ENOENT)
            throw Error(path);
    }

    /// <summary>
    /// Moves a file; the target must not exist, as with <see cref="File.Move(string, string)"/>
    /// </summary>
    /// <param name="source">The file to move</param>
    /// <param name="target">The new path</param>
    public static void Move(string source, string target)
    {
        var unixTarget = RawFileName.ToMonoForm(target);
        if (Syscall.lstat(unixTarget, out _) == 0)
            throw new IOException($"The file \"{target}\" already exists");
        Check(Stdlib.rename(RawFileName.ToMonoForm(source), unixTarget), source);
    }

    /// <summary>
    /// Opens a file with libc and wraps the descriptor in a <see cref="FileStream"/>
    /// </summary>
    private static FileStream Open(string path, OpenFlags flags, FileAccess access, FilePermissions createMode)
    {
        var fd = Syscall.open(RawFileName.ToMonoForm(path), flags | OpenFlags.O_CLOEXEC, createMode);
        if (fd < 0)
            throw Error(path);
        return new FileStream(new SafeFileHandle(fd, true), access);
    }

    /// <summary>
    /// Returns the status of a path, following a symbolic link if asked
    /// </summary>
    private static Mono.Unix.Native.Stat Stat(string path, bool follow)
    {
        var p = RawFileName.ToMonoForm(path);
        var r = follow ? Syscall.stat(p, out var st) : Syscall.lstat(p, out st);
        if (r != 0)
            throw Error(path);
        return st;
    }

    /// <summary>
    /// Returns the status of the target of a path, or of the link itself if the target is missing
    /// </summary>
    private static Mono.Unix.Native.Stat StatOrLink(string path)
    {
        var p = RawFileName.ToMonoForm(path);
        if (Syscall.stat(p, out var st) == 0 || Syscall.lstat(p, out st) == 0)
            return st;
        throw Error(path);
    }

    /// <summary>
    /// Returns <c>true</c> if the status is that of a folder
    /// </summary>
    private static bool IsDirectory(Mono.Unix.Native.Stat st)
        => (st.st_mode & FilePermissions.S_IFMT) == FilePermissions.S_IFDIR;

    /// <summary>
    /// Returns <c>true</c> if the current user may not write the file, judged as .NET does from the
    /// owner, group and other permission bits
    /// </summary>
    private static bool IsReadOnly(Mono.Unix.Native.Stat st)
    {
        var euid = Syscall.geteuid();
        if (euid == 0)
            return (st.st_mode & (FilePermissions.S_IWUSR | FilePermissions.S_IWGRP | FilePermissions.S_IWOTH)) == 0;
        if (st.st_uid == euid)
            return (st.st_mode & FilePermissions.S_IWUSR) == 0;
        if (st.st_gid == Syscall.getegid())
            return (st.st_mode & FilePermissions.S_IWGRP) == 0;
        return (st.st_mode & FilePermissions.S_IWOTH) == 0;
    }

    /// <summary>
    /// Converts a time from stat to UTC
    /// </summary>
    private static DateTime ToDateTime(long seconds, long nanoseconds)
        => DateTime.UnixEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + nanoseconds / 100);

    /// <summary>
    /// Throws if a libc call failed
    /// </summary>
    private static void Check(int result, string path)
    {
        if (result != 0)
            throw Error(path);
    }

    /// <summary>
    /// Returns the exception for the last libc error
    /// </summary>
    internal static Exception Error(string path)
    {
        var errno = Stdlib.GetLastError();
        if (errno is Errno.ENOENT or Errno.ENOTDIR)
            return NotFound(path);
        if (errno is Errno.EACCES or Errno.EPERM)
            return new UnauthorizedAccessException($"Access to the path \"{path}\" is denied ({errno})");
        return new IOException($"The operation on \"{path}\" failed: {errno}", (int)errno);
    }

    /// <summary>
    /// Returns the exception for a missing path
    /// </summary>
    private static Exception NotFound(string path)
        => new FileNotFoundException($"Could not find \"{path}\"", path);
}
