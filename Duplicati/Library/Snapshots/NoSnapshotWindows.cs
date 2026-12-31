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
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Snapshots.Windows;

namespace Duplicati.Library.Snapshots
{
    /// <summary>
    /// Handler for providing a snapshot like access to files and folders
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class NoSnapshotWindows : SnapshotBase
    {
        /// <summary>
        /// The list of folders to create snapshots of
        /// </summary>
        private readonly IEnumerable<string> m_sources;
        /// <summary>
        /// The SeBackupPrivilege token, if used
        /// </summary>
        private readonly IDisposable? m_seBackupPrivilege;

        /// <summary>
        /// A flag indicating if alternate data streams should be backed up
        /// </summary>
        private readonly bool m_enableAdsBackup;

        /// <summary>
        /// Initializes a new instance of the <see cref="NoSnapshotWindows"/> class.
        /// </summary>
        /// <param name="sources">The list of entries to create snapshots of</param>
        /// <param name="followSymlinks">A flag indicating if symlinks should be followed</param>
        /// <param name="useSeBackup">A flag indicating if the SeBackupPrivilege should be used</param>
        /// <param name="enableAdsBackup">A flag indicating if alternate data streams should be backed up</param>
        public NoSnapshotWindows(IEnumerable<string> sources, bool followSymlinks, bool useSeBackup, bool enableAdsBackup)
            : base(followSymlinks)
        {
            m_sources = sources;
            m_enableAdsBackup = enableAdsBackup;
            if (useSeBackup)
                m_seBackupPrivilege = WindowsShimLoader.NewSeBackupPrivilegeScope();
        }

        /// <summary>
        /// Returns the symlink target if the entry is a symlink, and null otherwise
        /// </summary>
        /// <param name="localPath">The file or folder to examine</param>
        /// <returns>The symlink target</returns>
        public override string? GetSymlinkTarget(string localPath)
            => SystemIO.IO_OS.GetSymlinkTarget(new PathString(localPath));

        /// <summary>
        /// Gets the attributes for the given file or folder
        /// </summary>
        /// <returns>The file attributes</returns>
        /// <param name="localPath">The file or folder to examine</param>
        public override System.IO.FileAttributes GetAttributes(string localPath)
            => SystemIO.IO_OS.GetFileAttributes(new PathString(localPath));

        /// <inheritdoc />
        public override SnapshotEntryStat? GetEntryStat(string localPath, bool isFolder)
        {
            // Folders are few, so they are read value by value as before
            if (isFolder)
                return null;

            try
            {
                var stat = SystemIOWindows.TryGetFileStat(new PathString(localPath));
                return stat == null
                    ? null
                    : new SnapshotEntryStat(stat.Value.Attributes, stat.Value.Length, stat.Value.LastWriteTimeUtc, false);
            }
            catch (Exception)
            {
                // Reading the values one by one reports the problem where it is handled
                return null;
            }
        }

        /// <summary>
        /// Returns the size of a file
        /// </summary>
        /// <param name="localPath">The full path to the file in non-snapshot format</param>
        /// <returns>The length of the file</returns>
        public override long GetFileSize(string localPath)
            => SystemIO.IO_OS.FileLength(new PathString(localPath));

        /// <summary>
        /// Gets the source folders
        /// </summary>
        public override IEnumerable<string> SourceEntries
            => m_sources;

        /// <summary>
        /// Enumerates the root source files and folders
        /// </summary>
        /// <returns>The source files and folders</returns>
        public override IEnumerable<ISourceProviderEntry> EnumerateFilesystemEntries()
        {
            foreach (var folder in m_sources.Select(SystemIOWindows.RemoveExtendedDevicePathPrefix))
            {
                if (DirectoryExists(folder) || folder.EndsWith(System.IO.Path.DirectorySeparatorChar))
                    yield return new SnapshotSourceFileEntry(this, Util.AppendDirSeparator(folder), true, true, false, null);
                else
                    yield return new SnapshotSourceFileEntry(this, folder, false, true, SystemIO.IO_OS.IsAlternateDataStream(folder), null);
            }
        }


        /// <summary>
        /// Gets the last write time of a given file in UTC
        /// </summary>
        /// <param name="localPath">The full path to the file in non-snapshot format</param>
        /// <returns>The last write time of the file</returns>
        public override DateTime GetLastWriteTimeUtc(string localPath)
            => SystemIO.IO_OS.FileGetLastWriteTimeUtc(new PathString(localPath));

        /// <summary>
        /// Gets the last write time of a given file in UTC
        /// </summary>
        /// <param name="localPath">The full path to the file in non-snapshot format</param>
        /// <returns>The last write time of the file</returns>
        public override DateTime GetCreationTimeUtc(string localPath)
            => SystemIO.IO_OS.FileGetCreationTimeUtc(new PathString(localPath));

        /// <summary>
        /// Opens a file for reading
        /// </summary>
        /// <param name="localPath">The full path to the file in non-snapshot format</param>
        /// <returns>An open filestream that can be read</returns>
        public override Stream OpenRead(string localPath)
            => SystemIO.IO_OS.FileOpenRead(new PathString(localPath));

        /// <inheritdoc/>
        public override bool DirectoryExists(string localFolderPath)
            => SystemIO.IO_OS.DirectoryExists(new PathString(localFolderPath));

        /// <inheritdoc/>
        public override bool FileExists(string localFilePath)
            => SystemIO.IO_OS.FileExists(new PathString(localFilePath));

        /// <inheritdoc />
        public override ISourceProviderEntry? GetFilesystemEntry(string path, bool isFolder)
        {
            if (m_enableAdsBackup && SystemIO.IO_OS.IsAlternateDataStream(path))
            {
                var entry = base.GetFilesystemEntry(path, false);
                if (entry != null)
                    entry = new SnapshotSourceFileEntry(this, entry.Path, false, entry.IsRootEntry, true, null);
                return entry;
            }

            return base.GetFilesystemEntry(path, isFolder);
        }

        /// <summary>
        /// Lists all files in the given folder
        /// </summary>
        /// <returns>All folders found in the folder</returns>
        /// <param name='localFolderPath'>The folder to examinate</param>
        protected override IEnumerable<string> ListFiles(string localFolderPath)
        {
            var tmp = SystemIO.IO_OS.GetFiles(new PathString(localFolderPath));
            var res = new List<string>(tmp.Length);
            foreach (var p in tmp)
                res.Add(SystemIOWindows.RemoveExtendedDevicePathPrefix(p));

            if (!m_enableAdsBackup || !SystemIO.IO_OS.SupportsAlternateDataStreams)
                return res;

            // Expand ADS for each file
            var expanded = ExpandAlternateDataStreams(res, p => SystemIO.IO_OS.EnumerateAlternateDataStreams(new PathString(p)));

            // Also include ADS on the parent folder itself
            var folderPath = localFolderPath.TrimEnd(Path.DirectorySeparatorChar);
            return expanded.Concat(SystemIO.IO_OS.EnumerateAlternateDataStreams(new PathString(folderPath)).Select(stream => folderPath + stream));
        }

        /// <summary>
        /// Lists all folders in the given folder
        /// </summary>
        /// <returns>All folders found in the folder</returns>
        /// <param name='localFolderPath'>The folder to examinate</param>
        protected override IEnumerable<string> ListFolders(string localFolderPath)
        {
            var tmp = SystemIO.IO_OS.GetDirectories(new PathString(SystemIOWindows.AddExtendedDevicePathPrefix(localFolderPath)));
            var res = new string[tmp.Length];
            for (int i = 0; i < tmp.Length; i++)
                res[i] = SystemIOWindows.RemoveExtendedDevicePathPrefix(tmp[i]);

            return res;
        }

        /// <summary>
        /// Gets the metadata for the given file or folder
        /// </summary>
        /// <returns>The metadata for the given file or folder</returns>
        /// <param name="localPath">The file or folder to examine</param>
        /// <param name="isSymlink">A flag indicating if the target is a symlink</param>
        public override Dictionary<string, string?> GetMetadata(string localPath, bool isSymlink)
            => SystemIO.IO_OS.GetMetadata(new PathString(localPath), isSymlink, FollowSymlinks)!;

        /// <inheritdoc />
        public override string ConvertToLocalPath(string snapshotPath)
        {
            return snapshotPath;
        }

        /// <inheritdoc />
        public override string ConvertToSnapshotPath(string localPath) =>
            // For Windows, ensure we don't store paths with extended device path prefixes (i.e., @"\\?\" or @"\\?\UNC\")
            SystemIOWindows.RemoveExtendedDevicePathPrefix(localPath);

        /// <inheritdoc />
        public override Task<Stream> OpenReadAsync(string localPath, CancellationToken cancellationToken)
        {
            if (m_seBackupPrivilege != null)
                return Task.FromResult(WindowsShimLoader.NewBackupDataStream(RawFileName.ToWindows(localPath)));

            return base.OpenReadAsync(localPath, cancellationToken);
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            m_seBackupPrivilege?.Dispose();
            base.Dispose(disposing);
        }
    }
}

