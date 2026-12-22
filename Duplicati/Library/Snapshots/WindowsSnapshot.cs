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
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Snapshots.Windows;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Snapshots
{
    /// <summary>
    /// This class encapsulates all access to the Windows Volume Shadow copy Services,
    /// implementing the disposable patterns to ensure correct release of resources.
    ///
    /// The class presents all files and folders with their regular filenames to the caller,
    /// and internally handles the conversion to the shadow path.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class WindowsSnapshot : SnapshotBase
    {
        /// <summary>
        /// The default snapshot provider
        /// </summary>
        public static readonly WindowsSnapshotProvider DEFAULT_WINDOWS_SNAPSHOT_PROVIDER = WindowsSnapshotProvider.Native;

        /// <summary>
        /// The default snapshot query provider
        /// </summary>
        public static readonly WindowsSnapshotProvider DEFAULT_WINDOWS_SNAPSHOT_QUERY_PROVIDER = WindowsSnapshotProvider.Native;

        /// <summary>
        /// The snapshot providers that require VC Redist to be installed
        /// </summary>
        public static readonly IReadOnlySet<WindowsSnapshotProvider> VCREDIST_PROVIDERS = new HashSet<WindowsSnapshotProvider>()
        {
            WindowsSnapshotProvider.AlphaVSS,
            WindowsSnapshotProvider.Vanara
        };

        /// <summary>
        /// The supported snapshot providers on this platform
        /// </summary>
        public static IReadOnlyList<WindowsSnapshotProvider> SUPPORTED_PROVIDERS =
            RuntimeInformation.ProcessArchitecture == Architecture.Arm
            || RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            || RuntimeInformation.ProcessArchitecture == Architecture.Armv6
            ?
            [
                WindowsSnapshotProvider.Native,
                WindowsSnapshotProvider.Wmi
            ]
            : Enum.GetValues<Snapshots.WindowsSnapshotProvider>();

        /// <summary>
        /// The provider ID of the Microsoft Software Shadow Copy provider,
        /// used as a fallback when a third-party provider does not expose the snapshot
        /// </summary>
        public static readonly Guid MS_SOFTWARE_PROVIDER_ID = new Guid("{b5946137-7b9f-4925-af80-51abd60b20d5}");

        /// <summary>
        /// The VSS error for a shadow copy that cannot be created while another one is being created
        /// </summary>
        private const int VSS_E_SNAPSHOT_SET_IN_PROGRESS = unchecked((int)0x80042316);

        /// <summary>
        /// The VSS error for a volume in a file (a mounted VHD) that is in a snapshot set with the volume that holds the file
        /// </summary>
        private const int VSS_E_NESTED_VOLUME_LIMIT = unchecked((int)0x8004232C);

        /// <summary>
        /// The time to wait before trying again, while another shadow copy is being created
        /// </summary>
        internal static TimeSpan SnapshotInProgressRetryDelay = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The tag used for logging messages
        /// </summary>
        public static readonly string LOGTAG = Logging.Log.LogTagFromType<WindowsSnapshot>();

        /// <summary>
        /// The system IO for the current platform
        /// </summary>
        private static readonly ISystemIO IO_WIN = SystemIO.IO_OS;

        /// <summary>
        /// The name of the special system folder that is excluded from backups
        /// </summary>
        private const string SYSTEM_VOLUME_INFORMATION_FOLDER = "System Volume Information";

        /// <summary>
        /// The main references to the backup controller, one for each snapshot set
        /// </summary>
        private readonly List<SnapshotManager> _snapshotManagers = [];

        /// <summary>
        /// The source folders included in the snapshot, which are the entries that are enumerated
        /// </summary>
        private readonly IReadOnlyList<string> _sourceEntries;

        /// <summary>
        /// The paths that decide which volumes are snapshotted: the sources and the extra snapshot paths
        /// </summary>
        private readonly IReadOnlyList<string> _snapshotPaths;

        /// <summary>
        /// A flag indicating if alternate data streams should be backed up
        /// </summary>
        private readonly bool _enableAdsBackup;

        /// <summary>
        /// The factory used to create the snapshot provider
        /// </summary>
        private readonly Func<WindowsSnapshotProvider, TimeSpan, Guid, ISnapshotProvider> _providerFactory;

        /// <summary>
        /// Constructs a new backup snapshot, using all the required disks
        /// </summary>
        /// <param name="sources">The sources, which are enumerated and determine which volumes to include in snapshot</param>
        /// <param name="extraSnapshotPaths">Paths that are not sources, but must be readable through the snapshot; they only determine which volumes to include</param>
        /// <param name="options">A set of commandline options</param>
        /// <param name="followSymlinks">A flag indicating if symlinks should be followed</param>
        public WindowsSnapshot(IEnumerable<string> sources, IEnumerable<string> extraSnapshotPaths, IDictionary<string, string?> options, bool followSymlinks)
            : this(sources, extraSnapshotPaths, options, followSymlinks, WindowsShimLoader.GetSnapshotProvider)
        {
        }

        /// <summary>
        /// Constructs a new backup snapshot, using all the required disks and a custom provider factory
        /// </summary>
        /// <param name="sources">The sources, which are enumerated and determine which volumes to include in snapshot</param>
        /// <param name="extraSnapshotPaths">Paths that are not sources, but must be readable through the snapshot; they only determine which volumes to include</param>
        /// <param name="options">A set of commandline options</param>
        /// <param name="followSymlinks">A flag indicating if symlinks should be followed</param>
        /// <param name="providerFactory">The factory used to create the snapshot provider</param>
        internal WindowsSnapshot(IEnumerable<string> sources, IEnumerable<string> extraSnapshotPaths, IDictionary<string, string?> options, bool followSymlinks, Func<WindowsSnapshotProvider, TimeSpan, Guid, ISnapshotProvider> providerFactory)
            : base(followSymlinks)
        {
            _providerFactory = providerFactory;
            var readOnlyOptions = options.AsReadOnly();
            _enableAdsBackup = Utility.Utility.ParseBoolOption(readOnlyOptions, "enable-ads-backup");
            // For Windows, ensure we don't store paths with extended device path prefixes (i.e., @"\\?\" or @"\\?\UNC\")
            _sourceEntries = sources.Select(SystemIOWindows.RemoveExtendedDevicePathPrefix).ToList();
            _snapshotPaths = _sourceEntries.Concat(extraSnapshotPaths.Select(SystemIOWindows.RemoveExtendedDevicePathPrefix)).ToList();

            var provider = Utility.Utility.ParseEnumOption(readOnlyOptions, "snapshot-provider", DEFAULT_WINDOWS_SNAPSHOT_PROVIDER);
            var vssTimeout = Utility.Utility.ParseTimespanOption(readOnlyOptions, "vss-timeout", SnapshotManager.DefaultMaxWaitTime);
            var useMapping = Utility.Utility.ParseBoolOption(readOnlyOptions, "vss-use-mapping");
            var providerId = Utility.Utility.ParseGuidOption(readOnlyOptions, "vss-provider-id", Guid.Empty);

            // Default to exclude the System State writer
            var excludedWriters = new Guid[] { new Guid("{e8132975-6f93-4464-a53e-1050253ae220}") };
            if (options.TryGetValue("vss-exclude-writers", out var excludedWritersString))
            {
                // An option without a value excludes no writers, as an empty value does
                excludedWriters = (excludedWritersString ?? "")
                    .Split(';')
                    .Where(x => !string.IsNullOrWhiteSpace(x) && x.Trim().Length > 0)
                    .Select(x => new Guid(x))
                    .ToArray();
            }

            try
            {
                try
                {
                    _snapshotManagers.Add(CreateSnapshotManager(provider, vssTimeout, providerId, useMapping, excludedWriters, _snapshotPaths));
                }
                catch (Exception ex) when (HasVssError(ex, VSS_E_NESTED_VOLUME_LIMIT))
                {
                    var volumes = _snapshotPaths
                        .GroupBy(x => IO_WIN.GetPathRoot(x), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (volumes.Count < 2)
                        throw;

                    Logging.Log.WriteInformationMessage(LOGTAG, "VssNestedVolumes", "The volumes {0} cannot be in the same snapshot, making a snapshot for each of them", string.Join(", ", volumes.Select(x => x.Key)));
                    foreach (var volume in volumes)
                        _snapshotManagers.Add(CreateSnapshotManager(provider, vssTimeout, providerId, useMapping, excludedWriters, volume));
                }
            }
            catch (Exception ex1)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "WindowsSnapshotCreation", ex1, "Failed to initialize windows snapshot instance");

                //In case we fail in the constructor, we do not want a snapshot to be active
                try
                {
                    Dispose();
                }
                catch (Exception ex2)
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "VSSCleanupOnError", ex2, "Failed during VSS error cleanup");
                }

                throw;
            }
        }

        /// <summary>
        /// Creates a snapshot manager and creates the snapshot.
        /// Only one shadow copy can be created at a time, so while another program is creating
        /// one, the snapshot is tried again until the VSS timeout has passed.
        /// </summary>
        /// <param name="provider">The snapshot provider implementation</param>
        /// <param name="vssTimeout">The maximum time to wait for asynchronous VSS operations</param>
        /// <param name="providerId">The VSS provider to use, or an empty GUID for automatic selection</param>
        /// <param name="useMapping">Whether to map snapshot volumes to drive letters</param>
        /// <param name="excludedWriters">The VSS writers to exclude</param>
        /// <param name="paths">The paths that decide which volumes are in the snapshot</param>
        /// <returns>The snapshot manager with an active snapshot</returns>
        private SnapshotManager CreateSnapshotManager(WindowsSnapshotProvider provider, TimeSpan vssTimeout, Guid providerId, bool useMapping, Guid[] excludedWriters, IEnumerable<string> paths)
        {
            var started = DateTime.UtcNow;
            while (true)
            {
                try
                {
                    return CreateSnapshotManagerWithFallback(provider, vssTimeout, providerId, useMapping, excludedWriters, paths);
                }
                catch (Exception ex) when (IsSnapshotSetInProgress(ex) && DateTime.UtcNow - started + SnapshotInProgressRetryDelay < vssTimeout)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "VssSnapshotSetInProgress", "Another program is creating a shadow copy, trying again in {0}", SnapshotInProgressRetryDelay);
                    System.Threading.Thread.Sleep(SnapshotInProgressRetryDelay);
                }
            }
        }

        /// <summary>
        /// Checks whether the snapshot failed because another shadow copy was being created
        /// </summary>
        /// <param name="ex">The exception from the snapshot provider</param>
        /// <returns><c>true</c> if another shadow copy was being created</returns>
        private static bool IsSnapshotSetInProgress(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if (e is Alphaleonis.Win32.Vss.VssSnapshotSetInProgressException)
                    return true;

            return HasVssError(ex, VSS_E_SNAPSHOT_SET_IN_PROGRESS);
        }

        /// <summary>
        /// Checks whether an exception is for a given VSS error
        /// </summary>
        /// <param name="ex">The exception from the snapshot provider</param>
        /// <param name="error">The VSS error</param>
        /// <returns><c>true</c> if the exception is for the error</returns>
        private static bool HasVssError(Exception ex, int error)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if (e.HResult == error)
                    return true;

            return false;
        }

        /// <summary>
        /// Creates a snapshot manager and creates the snapshot.
        /// If the snapshot device path cannot be resolved (a provider created the snapshot
        /// but did not expose a browsable shadow copy) and no provider was explicitly
        /// requested, the snapshot is retried once using the Microsoft Software Shadow
        /// Copy provider, which always exposes a device path.
        /// </summary>
        /// <param name="provider">The snapshot provider implementation</param>
        /// <param name="vssTimeout">The maximum time to wait for asynchronous VSS operations</param>
        /// <param name="providerId">The VSS provider to use, or an empty GUID for automatic selection</param>
        /// <param name="useMapping">Whether to map snapshot volumes to drive letters</param>
        /// <param name="excludedWriters">The VSS writers to exclude</param>
        /// <param name="paths">The paths that decide which volumes are in the snapshot</param>
        /// <returns>The snapshot manager with an active snapshot</returns>
        private SnapshotManager CreateSnapshotManagerWithFallback(WindowsSnapshotProvider provider, TimeSpan vssTimeout, Guid providerId, bool useMapping, Guid[] excludedWriters, IEnumerable<string> paths)
        {
            try
            {
                return CreateSnapshotManagerCore(provider, vssTimeout, providerId, useMapping, excludedWriters, paths);
            }
            catch (UserInformationException ex) when (ex.HelpID == "SnapshotDeviceEmpty" && providerId == Guid.Empty)
            {
                // A third-party provider (such as the QEMU Guest Agent VSS provider) created the
                // snapshot but did not expose a usable device path. Retry once with the Microsoft
                // Software Shadow Copy provider, which always exposes a device path.
                Logging.Log.WriteWarningMessage(LOGTAG, "VssRetryWithSystemProvider", null,
                    "The snapshot provider did not expose a usable snapshot device path; retrying with the Microsoft Software Shadow Copy provider. Set --vss-provider-id={0} to avoid this retry.", MS_SOFTWARE_PROVIDER_ID);

                return CreateSnapshotManagerCore(provider, vssTimeout, MS_SOFTWARE_PROVIDER_ID, useMapping, excludedWriters, paths);
            }
        }

        /// <summary>
        /// Creates a snapshot manager and creates the snapshot
        /// </summary>
        /// <param name="provider">The snapshot provider implementation</param>
        /// <param name="vssTimeout">The maximum time to wait for asynchronous VSS operations</param>
        /// <param name="providerId">The VSS provider to use, or an empty GUID for automatic selection</param>
        /// <param name="useMapping">Whether to map snapshot volumes to drive letters</param>
        /// <param name="excludedWriters">The VSS writers to exclude</param>
        /// <param name="paths">The paths that decide which volumes are in the snapshot</param>
        /// <returns>The snapshot manager with an active snapshot</returns>
        private SnapshotManager CreateSnapshotManagerCore(WindowsSnapshotProvider provider, TimeSpan vssTimeout, Guid providerId, bool useMapping, Guid[] excludedWriters, IEnumerable<string> paths)
        {
            var manager = new SnapshotManager(_providerFactory(provider, vssTimeout, providerId));
            try
            {
                manager.SetupWriters(null, excludedWriters);

                manager.InitShadowVolumes(paths);

                manager.MapVolumesToSnapShots();

                //If we should map the drives, we do that now and update the volumeMap
                if (useMapping)
                    manager.MapDrives();

                return manager;
            }
            catch
            {
                // Do not let a cleanup failure replace the original exception,
                // as the caller relies on it to decide whether to retry
                try
                {
                    manager.Dispose();
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "VSSCleanupOnError", ex, "Failed during VSS error cleanup");
                }

                throw;
            }
        }

        /// <summary>
        /// Checks if a given path is a "System Volume Information" folder.
        /// The folder is identified by being located at the root of a volume,
        /// having the expected name, and having the hidden and system attributes set.
        /// </summary>
        /// <param name="path">The path to check</param>
        /// <param name="attributes">The attributes of the path</param>
        /// <returns>True if the path is a "System Volume Information" folder, false otherwise</returns>
        public static bool IsSystemVolumeInformationFolder(string path, FileAttributes attributes)
        {
            // The folder must be marked as both hidden and system,
            // which is the case for the real "System Volume Information" folder,
            // but unlikely for a user-created folder
            if (!attributes.HasFlag(FileAttributes.Directory)
                || !attributes.HasFlag(FileAttributes.Hidden)
                || !attributes.HasFlag(FileAttributes.System))
                return false;

            // The folder must be located at the root of a volume
            var root = Path.GetPathRoot(path.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(root))
                return false;

            // The name of the folder must be exactly "System Volume Information"
            // and the only component after the root.
            // Note that the root does not always end with a separator,
            // such as for UNC paths, so we trim any leading separators
            var relative = path.TrimEnd(Path.DirectorySeparatorChar).Substring(root.Length).TrimStart(Path.DirectorySeparatorChar);
            return string.Equals(relative, SYSTEM_VOLUME_INFORMATION_FOLDER, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets the source folders
        /// </summary>
        public override IEnumerable<string> SourceEntries => _sourceEntries;

        /// <summary>
        /// Enumerates the root source files and folders
        /// </summary>
        /// <returns>The source files and folders</returns>
        public override IEnumerable<ISourceProviderEntry> EnumerateFilesystemEntries()
        {
            foreach (var folder in _sourceEntries)
            {
                if (folder.EndsWith(Path.DirectorySeparatorChar) || DirectoryExists(folder))
                    yield return new SnapshotSourceFileEntry(this, Util.AppendDirSeparator(folder), true, true, false);
                else
                    yield return new SnapshotSourceFileEntry(this, folder, false, true, IO_WIN.IsAlternateDataStream(folder));
            }
        }

        #region Private functions

        /// <summary>
        /// A callback function that takes a non-shadow path to a folder,
        /// and returns all folders found in a non-shadow path format.
        /// </summary>
        /// <param name="localFolderPath">The non-shadow path of the folder to list</param>
        /// <returns>A list of non-shadow paths</returns>
        protected override IEnumerable<string> ListFolders(string localFolderPath)
        {
            var spath = ConvertToSnapshotPath(localFolderPath);
            var tmp = IO_WIN.GetDirectories(new PathString(spath));
            var root = Util.AppendDirSeparator(IO_WIN.GetPathRoot(localFolderPath) ?? throw new InvalidOperationException());
            var volumePath = Util.AppendDirSeparator(ConvertToSnapshotPath(root));
            volumePath = SystemIOWindows.AddExtendedDevicePathPrefix(volumePath);

            for (var i = 0; i < tmp.Length; i++)
                tmp[i] = root + SystemIOWindows.AddExtendedDevicePathPrefix(tmp[i]).Substring(volumePath.Length);

            return tmp;
        }


        /// <summary>
        /// A callback function that takes a non-shadow path to a folder,
        /// and returns all files found in a non-shadow path format.
        /// </summary>
        /// <param name="localFolderPath">The non-shadow path of the folder to list</param>
        /// <returns>A list of non-shadow paths</returns>
        protected override IEnumerable<string> ListFiles(string localFolderPath)
        {
            var spath = ConvertToSnapshotPath(localFolderPath);
            var files = IO_WIN.GetFiles(new PathString(spath));

            // convert back to non-shadow, i.e., non-vss version
            var root = Util.AppendDirSeparator(IO_WIN.GetPathRoot(localFolderPath) ?? throw new InvalidOperationException());
            var volumePath = Util.AppendDirSeparator(ConvertToSnapshotPath(root));
            volumePath = SystemIOWindows.AddExtendedDevicePathPrefix(volumePath);

            for (var i = 0; i < files.Length; i++)
                files[i] = root + SystemIOWindows.AddExtendedDevicePathPrefix(files[i]).Substring(volumePath.Length);

            if (!_enableAdsBackup || !SystemIO.IO_OS.SupportsAlternateDataStreams)
                return files;

            // Expand ADS for each file
            var expanded = ExpandAlternateDataStreams(files, f => SystemIO.IO_OS.EnumerateAlternateDataStreams(new PathString(ConvertToSnapshotPath(f))));

            // Also include ADS on the parent folder itself
            var folderPath = localFolderPath.TrimEnd(Path.DirectorySeparatorChar);
            var folderShadowPath = ConvertToSnapshotPath(folderPath);

            return expanded.Concat(SystemIO.IO_OS.EnumerateAlternateDataStreams(new PathString(folderShadowPath)).Select(stream => folderPath + stream));
        }
        #endregion

        #region ISnapshotService Members

        /// <summary>
        /// Gets the last write time of a given file in UTC
        /// </summary>
        /// <param name="localPath">The full path to the file in non-shadow format</param>
        /// <returns>The last write time of the file</returns>
        public override DateTime GetLastWriteTimeUtc(string localPath)
        {
            var spath = ConvertToSnapshotPath(localPath);

            return IO_WIN.GetLastWriteTimeUtc(new PathString(SystemIOWindows.AddExtendedDevicePathPrefix(spath)));
        }

        /// <summary>
        /// Gets the creation of a given file in UTC
        /// </summary>
        /// <param name="localPath">The full path to the file in non-shadow format</param>
        /// <returns>The last write time of the file</returns>
        public override DateTime GetCreationTimeUtc(string localPath)
        {
            var spath = ConvertToSnapshotPath(localPath);

            return IO_WIN.GetCreationTimeUtc(new PathString(SystemIOWindows.AddExtendedDevicePathPrefix(spath)));
        }

        /// <inheritdoc />
        public override ISourceProviderEntry? GetFilesystemEntry(string path, bool isFolder)
        {
            if (_enableAdsBackup && SystemIO.IO_OS.IsAlternateDataStream(path))
            {
                var entry = base.GetFilesystemEntry(path, false);
                if (entry != null)
                    entry = new SnapshotSourceFileEntry(this, entry.Path, false, entry.IsRootEntry, true);
                return entry;
            }

            return base.GetFilesystemEntry(path, isFolder);
        }

        /// <summary>
        /// Opens a file for reading
        /// </summary>
        /// <param name="localPath">The full path to the file in non-shadow format</param>
        /// <returns>An open filestream that can be read</returns>
        public override Stream OpenRead(string localPath)
        {
            return IO_WIN.FileOpenRead(new PathString(ConvertToSnapshotPath(localPath)));
        }

        /// <summary>
        /// Returns the size of a file
        /// </summary>
        /// <param name="localPath">The full path to the file in non-snapshot format</param>
        /// <returns>The length of the file</returns>
        public override long GetFileSize(string localPath)
        {
            return IO_WIN.FileLength(new PathString(ConvertToSnapshotPath(localPath)));
        }

        /// <summary>
        /// Gets the attributes for the given file or folder
        /// </summary>
        /// <returns>The file attributes</returns>
        /// <param name="localPath">The file or folder to examine</param>
        public override FileAttributes GetAttributes(string localPath)
        {
            return IO_WIN.GetFileAttributes(new PathString(ConvertToSnapshotPath(localPath)));
        }

        /// <summary>
        /// Returns the symlink target if the entry is a symlink, and null otherwise
        /// </summary>
        /// <param name="localPath">The file or folder to examine</param>
        /// <returns>The symlink target</returns>
        public override string? GetSymlinkTarget(string localPath)
        {
            var spath = ConvertToSnapshotPath(localPath);
            return IO_WIN.GetSymlinkTarget(new PathString(spath));
        }

        /// <summary>
        /// Gets the metadata for the given file or folder
        /// </summary>
        /// <returns>The metadata for the given file or folder</returns>
        /// <param name="localPath">The file or folder to examine</param>
        /// <param name="isSymlink">A flag indicating if the target is a symlink</param>
        public override Dictionary<string, string?> GetMetadata(string localPath, bool isSymlink)
        {
            return SystemIO.IO_OS.GetMetadata(new PathString(ConvertToSnapshotPath(localPath)), isSymlink, FollowSymlinks)!;
        }

        /// <inheritdoc />
        public override bool IsSpecialFile(string localPath) => false;

        /// <inheritdoc />
        public override string? HardlinkTargetID(string localPath) => null;

        /// <inheritdoc />
        public override string ConvertToLocalPath(string snapshotPath)
        {
            if (!Path.IsPathRooted(snapshotPath))
                throw new InvalidOperationException();

            foreach (var kvp in _snapshotManagers.SelectMany(x => x.SnapshotDeviceAndVolumes))
            {
                if (snapshotPath.StartsWith(kvp.Key, Utility.Utility.ClientFilenameStringComparison))
                    return IO_WIN.PathCombine(kvp.Value, snapshotPath.Substring(kvp.Key.Length));
            }

            throw new InvalidOperationException();
        }

        /// <inheritdoc />
        public override string ConvertToSnapshotPath(string localPath)
        {
            // For Windows, ensure we don't store paths with extended device path prefixes (i.e., @"\\?\" or @"\\?\UNC\")
            localPath = SystemIOWindows.RemoveExtendedDevicePathPrefix(localPath);

            if (!Path.IsPathRooted(localPath))
                throw new InvalidOperationException();

            var root = IO_WIN.GetPathRoot(localPath) ?? throw new InvalidOperationException();
            var manager = _snapshotManagers.FirstOrDefault(x => x.HasVolume(root)) ?? throw new InvalidOperationException();
            var volumePath = manager.GetVolumeFromCache(root);

            // Note that using a simple Path.Combine() for the following code
            // can result in invalid snapshot paths; e.g., if localPath is
            // @"C:\", mappedPath would not have the required trailing
            // directory separator.
            var subPath = localPath.Substring(root.Length);
            if (!subPath.StartsWith(Util.DirectorySeparatorString, StringComparison.Ordinal))
            {
                volumePath = Util.AppendDirSeparator(volumePath, Util.DirectorySeparatorString);
            }

            var mappedPath = volumePath + subPath;
            return mappedPath;
        }

        /// <inheritdoc />
        public override bool FileExists(string localFilePath)
        {
            return IO_WIN.FileExists(new PathString(ConvertToSnapshotPath(localFilePath)));
        }

        /// <inheritdoc />
        public override bool DirectoryExists(string localFolderPath)
        {
            return IO_WIN.DirectoryExists(new PathString(ConvertToSnapshotPath(localFolderPath)));
        }

        #endregion

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var manager in _snapshotManagers)
                    manager.Dispose();
            }

            base.Dispose(disposing);
        }

    }
}
