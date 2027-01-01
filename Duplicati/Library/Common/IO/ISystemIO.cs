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
using System.Collections.Generic;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Common.IO
{
    /// <summary>
    /// Interface for wrapping System.IO operations.
    /// </summary>
    public interface ISystemIO
    {
        IFileEntry DirectoryEntry(PathString path);
        IFileEntry DirectoryEntry(DirectoryInfo dirInfo);
        void DirectoryCreate(PathString path);
        void DirectoryDelete(PathString path, bool recursive);
        bool DirectoryExists(PathString path);
        void DirectoryMove(PathString sourceDirName, PathString destDirName);
        void DirectorySetLastWriteTimeUtc(PathString path, DateTime time);
        void DirectorySetCreationTimeUtc(PathString path, DateTime time);

        IFileEntry FileEntry(PathString path);
        IFileEntry FileEntry(FileInfo fileInfo);
        void FileMove(PathString source, PathString target);
        /// <summary>
        /// Creates a hard link at <paramref name="newPath"/> that shares the content of the
        /// existing file <paramref name="existingPath"/>.
        /// </summary>
        /// <param name="existingPath">The existing file</param>
        /// <param name="newPath">The path of the link to create; it must not exist</param>
        /// <exception cref="HardLinkNotSupportedException">The filesystem cannot create a hard link between the two paths</exception>
        void FileCreateHardLink(PathString existingPath, PathString newPath);
        void FileDelete(PathString path);
        void FileCopy(PathString source, PathString target, bool overwrite);
        void FileSetLastWriteTimeUtc(PathString path, DateTime time);
        void FileSetCreationTimeUtc(PathString path, DateTime time);
        DateTime FileGetLastWriteTimeUtc(PathString path);
        DateTime FileGetCreationTimeUtc(PathString path);
        bool FileExists(PathString path);
        long FileLength(PathString path);
        FileStream FileOpenRead(PathString path);
        FileStream FileOpenReadWrite(PathString path);
        FileStream FileOpenWrite(PathString path);
        FileStream FileCreate(PathString path);
        FileAttributes GetFileAttributes(PathString path);
        void SetFileAttributes(PathString path, FileAttributes attributes);
        void CreateSymlink(PathString symlinkfile, PathString target, bool asDir);
        string? GetSymlinkTarget(PathString path);
        string? PathGetDirectoryName(string path);
        string PathGetFileName(string path);
        string PathGetExtension(string path);
        string PathChangeExtension(string path, string? extension);
        string PathCombine(params string[] paths);
        string PathGetFullPath(string path);
        string? GetPathRoot(string path);
        string[] GetDirectories(PathString path);
        string[] GetFiles(PathString path);
        string[] GetFiles(PathString path, string searchPattern);
        DateTime GetCreationTimeUtc(PathString path);
        DateTime GetLastWriteTimeUtc(PathString path);
        IEnumerable<string> EnumerateFileSystemEntries(PathString path);
        IEnumerable<string> EnumerateFiles(PathString path);
        IEnumerable<string> EnumerateFiles(PathString path, string searchPattern, SearchOption searchOption);
        IEnumerable<string> EnumerateDirectories(PathString path);

        // Enumerate FileEntries of files and directories
        // This is more efficient than enumerating file names when metadata is needed
        IEnumerable<IFileEntry> EnumerateFileEntries(PathString path);

        void SetMetadata(PathString path, Dictionary<string, string> metdata, bool restorePermissions);
        Dictionary<string, string> GetMetadata(PathString path, bool isSymlink, bool followSymlink);
        /// <summary>
        /// Restricts access to the file so only the current user and privileged system principals retain access
        /// (on Windows: full control for the current user, SYSTEM and Administrators with inheritance disabled;
        /// on POSIX: owner-only 0600 permissions).
        /// </summary>
        /// <param name="path">The file to set permissions on.</param>
        void FileSetPermissionUserRWOnly(PathString path);
        /// <summary>
        /// Opens a file for reading and writing, and creates it if it is not there, with access for the
        /// current user only (on Windows also SYSTEM and Administrators). A file that is there already is
        /// given the same permissions before it is returned. This is for a file that holds data before it
        /// has the permissions it is to end with, and for temporary files.
        /// On a filesystem without permissions the file is opened as it is.
        /// </summary>
        /// <param name="path">The file to open.</param>
        /// <param name="mustCreate"><c>true</c> to fail if there is a file at the path, so a file that another user has put there is not used.</param>
        /// <param name="limitError"><c>null</c> if the file has the limited permissions, otherwise why they could not be set.</param>
        /// <returns>The stream, which is not shared.</returns>
        FileStream FileOpenReadWriteOwnerOnly(PathString path, bool mustCreate, out Exception? limitError);
        /// <summary>
        /// Gives a file the permissions that a new file gets
        /// (on Windows: the permissions inherited from its folder; on POSIX: 0666 less the umask,
        /// which leaves out a default ACL on its folder).
        /// This undoes <see cref="FileOpenReadWriteOwnerOnly"/> for a file that is complete.
        /// A symbolic link is left as it is.
        /// </summary>
        /// <param name="path">The file to set permissions on.</param>
        void FileSetPermissionDefault(PathString path);
        /// <summary>
        /// Restricts access to the directory so only the current user and privileged system principals retain access
        /// (on Windows: full control for the current user, SYSTEM and Administrators with inheritance disabled;
        /// on POSIX: owner-only 0700 permissions).
        /// </summary>
        /// <param name="path">The directory to set permissions on.</param>
        /// <param name="excludeCurrentUser">Do not accept the current user as part of the security check</param>
        void DirectorySetPermissionUserRWOnly(PathString path, bool excludeCurrentUser);

        /// <summary>
        /// Checks whether the directory has the restricted permissions for the current user,
        /// i.e. the same permissions that <see cref="DirectorySetPermissionUserRWOnly"/> would apply.
        /// </summary>
        /// <param name="path">The directory to check permissions on.</param>
        /// <param name="excludeCurrentUser">Do not accept the current user as part of the security check</param>
        /// <param name="detail">A human-readable description of why the check failed, if it did; otherwise <see cref="string.Empty"/>.</param>
        /// <returns><c>true</c> if the directory has the expected permissions; otherwise <c>false</c>.</returns>
        bool DirectoryHasPermissionUserRWOnly(PathString path, bool excludeCurrentUser, out string detail);

        /// <summary>
        /// Gets a value indicating whether the operating system supports alternate data streams.
        /// </summary>
        bool SupportsAlternateDataStreams { get; }

        /// <summary>
        /// Enumerates the alternate data streams for a file (Windows-only).
        /// </summary>
        /// <param name="path">The path to the file.</param>
        /// <returns>An enumerable of stream names (e.g., ":streamname").</returns>
        IEnumerable<string> EnumerateAlternateDataStreams(PathString path);

        /// <summary>
        /// Determines whether the specified path is an alternate data stream.
        /// </summary>
        /// <param name="path">The path to check.</param>
        /// <returns>True if the path is an alternate data stream; otherwise, false.</returns>
        bool IsAlternateDataStream(string path);

        /// <summary>
        /// Returns the parent file or folder path of an alternate data stream path.
        /// For a path such as <c>C:\file.txt:stream</c> this returns <c>C:\file.txt</c>.
        /// If the path is not an alternate data stream, the path is returned unchanged.
        /// </summary>
        /// <param name="path">The alternate data stream path.</param>
        /// <returns>The parent file or folder path.</returns>
        string GetAlternateDataStreamParent(string path);
    }

}

