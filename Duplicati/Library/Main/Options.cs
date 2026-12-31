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
using System.Linq;
using System.Collections.Generic;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using System.Globalization;
using System.Threading;
using Duplicati.Library.Utility.Options;
using System.Diagnostics.CodeAnalysis;
using Duplicati.Library.Snapshots;
using System.Runtime.Versioning;
using Duplicati.Library.Snapshots.MacOS;

namespace Duplicati.Library.Main
{
    /// <summary>
    /// A class for keeping all Duplicati options in one place,
    /// and provide typesafe access to the options
    /// </summary>
    public class Options
    {
        /// <summary>
        /// The default block hash algorithm
        /// </summary>
        private const string DEFAULT_BLOCK_HASH_ALGORITHM = "SHA256";

        /// <summary>
        /// The name of the option that makes a sync write each run into its own dated snapshot folder
        /// </summary>
        public const string SYNC_SNAPSHOT_FOLDERS_OPTION = "sync-snapshot-folders";

        /// <summary>
        /// The name of the option that sets how many snapshot folders a snapshot sync keeps
        /// </summary>
        public const string SYNC_KEEP_SNAPSHOTS_OPTION = "sync-keep-snapshots";

        /// <summary>
        /// The name of the option that makes a snapshot sync copy unchanged files instead of hard linking them
        /// </summary>
        public const string SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION = "sync-snapshot-disable-hardlinks";

        /// <summary>
        /// The name of the option that makes a sync delete remote files and folders that no longer exist locally
        /// </summary>
        public const string SYNC_THEN_DELETE_OPTION = "sync-then-delete";

        /// <summary>
        /// The option that limits how many folder levels below a source a sync descends
        /// </summary>
        public const string SYNC_MAX_DEPTH_OPTION = "sync-max-depth";
        /// <summary>
        /// The name of the internal option the server uses to pass the source paths of the job,
        /// joined with the path separator, so scripts see them in every operation and not only in a backup
        /// </summary>
        public const string BACKUP_SOURCES_OPTION = "backup-sources";
        /// <summary>
        /// The name of the internal option the server uses to tell which options have their value
        /// from the server-wide settings only, joined with commas. Such a value is meant for many
        /// jobs, so the warnings about options that have no effect leave it out (#1521).
        /// </summary>
        public const string OPTIONS_FROM_SERVER_SETTINGS_OPTION = "options-from-server-settings";
        /// <summary>
        /// The default file hash algorithm
        /// </summary>
        private const string DEFAULT_FILE_HASH_ALGORITHM = "SHA256";

        /// <summary>
        /// The default block size, chose to minimize hash numbers but allow smaller upload sizes.
        /// </summary>
        private const string DEFAULT_BLOCKSIZE = "1mb";

        /// <summary>
        /// The default threshold value
        /// </summary>
        private const long DEFAULT_THRESHOLD = 25;

        /// <summary>
        /// The default value for maximum number of small files
        /// </summary>
        private const long DEFAULT_SMALL_FILE_MAX_COUNT = 20;

        /// <summary>
        /// Default size of volumes
        /// </summary>
        private const string DEFAULT_VOLUME_SIZE = "50mb";

        /// <summary>
        /// Default value for keep-versions
        /// </summary>
        private const int DEFAULT_KEEP_VERSIONS = 0;

        /// <summary>
        /// The default threshold for purging log data
        /// </summary>
        private const string DEFAULT_LOG_RETENTION = "30D";

        /// <summary>
        /// The default activity timeout
        /// </summary>
        private const string DEFAULT_READ_WRITE_TIMEOUT = "30s";

        /// <summary>
        /// The default number of concurrent uploads
        /// </summary>
        private const int DEFAULT_ASYNCHRONOUS_UPLOAD_LIMIT = 4;

        /// <summary>
        /// The default number of concurrent uploads to a local folder
        /// </summary>
        private const int DEFAULT_LOCAL_ASYNCHRONOUS_UPLOAD_LIMIT = 1;

        /// <summary>
        /// The backends where throttling is disabled by default
        /// </summary>
        private const string DEFAULT_THROTTLE_DISABLED_BACKENDS = "";

        /// <summary>
        /// The default retry delay
        /// </summary>
        private const string DEFAULT_RETRY_DELAY = "10s";

        /// <summary>
        /// The default time between checks while a restore waits for volumes in archive storage;
        /// bringing them back takes hours, so there is no need to ask often
        /// </summary>
        private const string DEFAULT_UNFREEZE_CHECK_INTERVAL = "15m";

        /// <summary>
        /// The shortest time between checks while a restore waits for volumes in archive storage
        /// </summary>
        private static readonly TimeSpan MIN_UNFREEZE_CHECK_INTERVAL = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The default number of retries
        /// </summary>
        private const int DEFAULT_NUMBER_OF_RETRIES = 5;

        /// <summary>
        /// The default number of backup test samples
        /// </summary>
        private const long DEFAULT_BACKUP_TEST_SAMPLES = 1;

        /// <summary>
        /// The smallest backup test percentage that is accepted
        /// </summary>
        private const decimal MIN_BACKUP_TEST_PERCENTAGE = 0;

        /// <summary>
        /// The largest backup test percentage that is accepted
        /// </summary>
        private const decimal MAX_BACKUP_TEST_PERCENTAGE = 100;

        /// <summary>
        /// The lowest CPU intensity; a smaller value is read as this one
        /// </summary>
        private const int MIN_CPU_INTENSITY = 1;

        /// <summary>
        /// The highest CPU intensity; a larger value is read as this one
        /// </summary>
        private const int MAX_CPU_INTENSITY = 10;

        /// <summary>
        /// The smallest restore cache eviction percentage that is accepted
        /// </summary>
        private const int MIN_RESTORE_CACHE_EVICT = 0;

        /// <summary>
        /// The largest restore cache eviction percentage that is accepted
        /// </summary>
        private const int MAX_RESTORE_CACHE_EVICT = 100;

        /// <summary>
        /// The smallest restore test sample percentage that is accepted
        /// </summary>
        private const double MIN_RESTORE_TEST_SAMPLE_PERCENT = 0;

        /// <summary>
        /// The largest restore test sample percentage that is accepted
        /// </summary>
        private const double MAX_RESTORE_TEST_SAMPLE_PERCENT = 100;

        /// <summary>
        /// The smallest value of the number of versions to keep; a smaller value is read as this one
        /// </summary>
        private const int MIN_KEEP_VERSIONS = 0;

        /// <summary>
        /// The smallest value of the number of versions the retention policy keeps; a smaller value is read as this one
        /// </summary>
        private const int MIN_RETENTION_POLICY_MINIMUM_VERSIONS = 0;

        /// <summary>
        /// The smallest value of the number of retries; a smaller value is read as this one
        /// </summary>
        private const int MIN_NUMBER_OF_RETRIES = 0;

        /// <summary>
        /// The smallest value of the number of backup test samples; a smaller value is read as this one
        /// </summary>
        private const int MIN_BACKUP_TEST_SAMPLES = 0;

        /// <summary>
        /// The smallest value of the number of block hashers; a smaller value is read as this one
        /// </summary>
        private const int MIN_CONCURRENCY_BLOCK_HASHERS = 1;

        /// <summary>
        /// The smallest value of the number of compressors; a smaller value is read as this one
        /// </summary>
        private const int MIN_CONCURRENCY_COMPRESSORS = 1;

        /// <summary>
        /// The smallest value of the number of file processors; a smaller value is read as this one
        /// </summary>
        private const int MIN_CONCURRENCY_FILEPROCESSORS = 1;

        /// <summary>
        /// The smallest number of file processors, downloaders, decryptors and decompressors in a restore; it refuses a smaller value
        /// </summary>
        internal const int MIN_RESTORE_WORKERS = 1;

        /// <summary>
        /// The smallest size of the buffers in a restore; it refuses a smaller value
        /// </summary>
        internal const int MIN_RESTORE_CHANNEL_BUFFER_SIZE = 0;

        /// <summary>
        /// The smallest value of the number of sync snapshots to keep; a smaller value is read as this one
        /// </summary>
        private const int MIN_SYNC_KEEP_SNAPSHOTS = 0;

        /// <summary>
        /// The range of an option that has a smallest value but no largest one
        /// </summary>
        /// <param name="minimum">The smallest value accepted</param>
        /// <returns>The range</returns>
        private static CommandLineArgumentRange AtLeast(int minimum)
            => new(minimum.ToString(CultureInfo.InvariantCulture), null);

        /// <summary>
        /// The default snapshot policy
        /// </summary>
        private static readonly OptimizationStrategy DEFAULT_SNAPSHOT_POLICY = PermissionHelper.HasSeBackupPrivilege()
            ? OptimizationStrategy.Auto
            : OptimizationStrategy.Off;

        /// <summary>
        /// The default policy for BackupRead
        /// </summary>
        private static readonly OptimizationStrategy DEFAULT_BACKUPREAD_POLICY = OptimizationStrategy.Off;

        /// <summary>
        /// The default MacOS photos handling strategy
        /// </summary>
        private static readonly MacOSPhotosHandling DEFAULT_MACOS_PHOTOS_HANDLING = MacOSPhotosHandling.PhotosAndLibrary;

        /// <summary>
        /// The default number of compressor instances
        /// </summary>
        private static readonly int DEFAULT_COMPRESSORS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default number of file processors instances
        /// </summary>
        private static readonly int DEFAULT_FILE_PROCESSORS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default number of hasher instances
        /// </summary>
        private static readonly int DEFAULT_BLOCK_HASHERS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default threshold for warning about coming close to quota
        /// </summary>
        private const int DEFAULT_QUOTA_WARNING_THRESHOLD = 10;

        /// <summary>
        /// The default threshold for warning about changed files, where 0 gives no warning
        /// </summary>
        private const int DEFAULT_CHANGED_FILES_WARNING_THRESHOLD = 0;

        /// <summary>
        /// The default value for the maximum size of the restore cache
        /// </summary>
        private const string DEFAULT_RESTORE_CACHE_MAX = "4gb";

        /// <summary>
        /// The default value for the percentage of the restore cache to evict when full
        /// </summary>
        private const int DEFAULT_RESTORE_CACHE_EVICT = 50;

        /// <summary>
        /// The default value for the number of file processors during restore
        /// </summary>
        public static readonly int DEFAULT_RESTORE_FILE_PROCESSORS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default value for the restore volume cache hint. When empty, the cache is unlimited (disk-space-aware eviction via <see cref="RestoreVolumeCacheMinFree"/>).
        /// </summary>
        private const string DEFAULT_RESTORE_VOLUME_CACHE_HINT = "";

        /// <summary>
        /// The default minimum free disk space to maintain in the temp directory during restore (1 GB).
        /// </summary>
        private const string DEFAULT_RESTORE_VOLUME_CACHE_MIN_FREE = "1gb";

        /// <summary>
        /// The default value for the number of volume decryptors during restore
        /// </summary>
        public static readonly int DEFAULT_RESTORE_VOLUME_DECRYPTORS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default value for the number of volume decompressors during restore
        /// </summary>
        public static readonly int DEFAULT_RESTORE_VOLUME_DECOMPRESSORS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default value for the number of volume downloaders during restore
        /// </summary>
        public static readonly int DEFAULT_RESTORE_VOLUME_DOWNLOADERS = Math.Max(1, Environment.ProcessorCount / 2);

        /// <summary>
        /// The default value for the number of volume downloaders during restore from a local folder
        /// </summary>
        private const int DEFAULT_LOCAL_RESTORE_VOLUME_DOWNLOADERS = 1;

        /// <summary>
        /// The default value for the size of the channel buffers during restore
        /// </summary>
        public static readonly int DEFAULT_RESTORE_CHANNEL_BUFFER_SIZE = Environment.ProcessorCount;

        /// <summary>
        /// The default value for the long database query threshold
        /// </summary>
        private const string DEFAULT_LONG_DATABASE_QUERY_THRESHOLD = "30m";

        /// <summary>
        /// An enumeration that describes the supported strategies for an optimization
        /// </summary>
        public enum OptimizationStrategy
        {
            /// <summary>
            /// The optimization feature is created if possible, but silently ignored if it fails
            /// </summary>
            Auto,
            /// <summary>
            /// The optimization feature is created if possible, but an error is logged if it fails
            /// </summary>
            On,
            /// <summary>
            /// The optimization feature is deactivated
            /// </summary>
            Off,
            /// <summary>
            /// The optimization feature is created, and the backup is aborted if it fails
            /// </summary>
            Required
        }

        /// <summary>
        /// The possible settings for the case-sensitivity of filters
        /// </summary>
        public enum FilterCaseSensitivityMode
        {
            /// <summary>
            /// The filters follow the case-sensitivity of the client filesystem
            /// </summary>
            Default,
            /// <summary>
            /// The filters tell paths apart by their casing
            /// </summary>
            Sensitive,
            /// <summary>
            /// The filters ignore the casing of paths
            /// </summary>
            Insensitive
        }

        /// <summary>
        /// The possible settings for the symlink strategy
        /// </summary>
        public enum SymlinkStrategy
        {
            /// <summary>
            /// Store information about the symlink
            /// </summary>
            Store,

            /// <summary>
            /// Treat symlinks as normal files or folders
            /// </summary>
            Follow,

            /// <summary>
            /// Ignore all symlinks
            /// </summary>
            Ignore
        }

        /// <summary>
        /// The possible settings for the remote test strategy
        /// </summary>
        public enum RemoteTestStrategy
        {
            /// <summary>
            /// Test the remote volumes
            /// </summary>
            True = 0,

            /// <summary>
            /// Do not test the remote volumes
            /// </summary>
            False = 1,

            /// <summary>
            /// Test only the list and index volumes
            /// </summary>
            ListAndIndexes = 2,

            /// <summary>
            /// Test only the index files
            /// </summary>
            IndexesOnly = 3,

            /// <summary>
            /// Alias for IndexesOnly
            /// </summary>
            IndexOnly = 3
        }

        /// <summary>
        /// The possible settings for the hardlink strategy
        /// </summary>
        public enum HardlinkStrategy
        {
            /// <summary>
            /// Process only the first hardlink
            /// </summary>
            First,

            /// <summary>
            /// Process all hardlinks
            /// </summary>
            All,

            /// <summary>
            /// Ignore all hardlinks
            /// </summary>
            None
        }

        /// <summary>
        /// The possible settings for index file usage
        /// </summary>
        public enum IndexFileStrategy
        {
            /// <summary>
            /// Disables usage of index files
            /// </summary>
            None,

            /// <summary>
            /// Stores only block lookup information in the index files
            /// </summary>
            Lookup,

            /// <summary>
            /// Stores both block lookup and block lists in the index files
            /// </summary>
            Full

        }

        private static readonly string DEFAULT_COMPRESSED_EXTENSION_FILE = System.IO.Path.Combine(Duplicati.Library.AutoUpdater.UpdaterManager.INSTALLATIONDIR, "default_compressed_extensions.txt");

        /// <summary>
        /// The default number of files to sample in a restore test
        /// </summary>
        private const int DEFAULT_RESTORE_TEST_SAMPLE_COUNT = 10;
        /// <summary>
        /// The default percentage of the backup size to sample in a restore test
        /// </summary>
        private const string DEFAULT_RESTORE_TEST_SAMPLE_PERCENT = "5";

        /// <summary>
        /// The name of the file that holds exclusion rules for the folder it is in
        /// </summary>
        private const string DEFAULT_EXCLUSION_FILE_NAME = ".duplicati-ignore";
        /// <summary>
        /// The default rolling window for a restore test
        /// </summary>
        private const string DEFAULT_RESTORE_TEST_ROLLING_WINDOW = "30D";

        /// <summary>
        /// Lock that protects the options collection
        /// </summary>
        protected readonly object m_lock = new object();

        protected readonly Dictionary<string, string?> m_options;

        /// <summary>
        /// Lookup table for compression hints
        /// </summary>
        private Dictionary<string, CompressionHint>? m_compressionHints;

        public Options(Dictionary<string, string?> options)
        {
            m_options = new Dictionary<string, string?>(options);

            // The WMI provider used to be called Wmic, and jobs saved with that name must keep using it
            if (string.Equals(m_options.GetValueOrDefault("snapshot-provider")?.Trim(), "Wmic", StringComparison.OrdinalIgnoreCase))
                m_options["snapshot-provider"] = nameof(WindowsSnapshotProvider.Wmi);
        }

        public Dictionary<string, string?> RawOptions => m_options;

        /// <summary>
        /// Returns a list of strings that are not supported on the commandline as options, but used internally
        /// </summary>
        public static string[] InternalOptions => [
                    "main-action",
                    BACKUP_SOURCES_OPTION,
                    OPTIONS_FROM_SERVER_SETTINGS_OPTION
                ];

        /// <summary>
        /// Returns a list of options that are intentionally duplicate
        /// </summary>
        public static readonly IReadOnlySet<string> KnownDuplicates =
            AuthOptionsHelper.GetOptions().Select(x => x.Name)
            .Concat(SslOptionsHelper.GetOptions().Select(x => x.Name))
            .Concat(TimeoutOptionsHelper.GetOptions().Select(x => x.Name))
            .Concat(AuthIdOptionsHelper.GetOptions("").Select(x => x.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Options that have no effect unless another option is also set, each with the
        /// option it needs. Setting one without the other is not an error, but it does
        /// nothing, so the user is warned (#1521).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> OptionsThatNeedAnother =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["retention-policy-minimum-versions"] = "retention-policy",
                ["deleted-files"] = "changed-files",
                [SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION] = SYNC_SNAPSHOT_FOLDERS_OPTION,
                [SYNC_KEEP_SNAPSHOTS_OPTION] = SYNC_SNAPSHOT_FOLDERS_OPTION,
            };

        /// <summary>
        /// Options that have no effect when another option is set as well, each with the
        /// option that overrides it. Setting both is not an error, but the first one does
        /// nothing, so the user is warned (#1521).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> OptionsOverriddenByAnother =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["throttle-disabled-backends"] = "throttle-disabled",
                ["truncate-before-delete"] = "soft-delete-prefix",
                ["restore-sparse-files"] = "restore-preallocate-size",
            };

        /// <summary>
        /// A default backup name
        /// </summary>
        public static string DefaultBackupName => System.IO.Path.GetFileNameWithoutExtension(Library.Utility.Utility.getEntryAssembly().Location);

        /// <summary>
        /// Gets the options that are conditional based on the operating system
        /// </summary>
        /// <returns>An enumerable of command line arguments</returns>
        private IEnumerable<ICommandLineArgument> GetOSConditionalCommands()
        {
            var items = new List<ICommandLineArgument>();
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                yield return new CommandLineArgument("snapshot-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.SnapshotpolicyShort, Strings.Options.SnapshotpolicyLong, DEFAULT_SNAPSHOT_POLICY.ToString(), null, Enum.GetNames(typeof(OptimizationStrategy)));

            if (OperatingSystem.IsWindows())
            {
                yield return new CommandLineArgument("snapshot-provider", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.SnapshotproviderShort, Strings.Options.SnapshotproviderLong, WindowsSnapshot.DEFAULT_WINDOWS_SNAPSHOT_PROVIDER.ToString(), null, WindowsSnapshot.SUPPORTED_PROVIDERS.Select(x => x.ToString()).ToArray());
                yield return new CommandLineArgument("vss-provider-id", CommandLineArgument.ArgumentType.String, Strings.Options.VssprovideridShort, Strings.Options.VssprovideridLong, "");
                yield return new CommandLineArgument("vss-exclude-writers", CommandLineArgument.ArgumentType.String, Strings.Options.VssexcludewritersShort, Strings.Options.VssexcludewritersLong, "{e8132975-6f93-4464-a53e-1050253ae220}");
                yield return new CommandLineArgument("vss-use-mapping", CommandLineArgument.ArgumentType.Boolean, Strings.Options.VssusemappingShort, Strings.Options.VssusemappingLong, "false");
                yield return new CommandLineArgument("vss-timeout", CommandLineArgument.ArgumentType.Timespan, Strings.Options.VsstimeoutShort, Strings.Options.VsstimeoutLong, Snapshots.Windows.SnapshotManager.DefaultMaxWaitTime);
                yield return new CommandLineArgument("usn-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.UsnpolicyShort, Strings.Options.UsnpolicyLong, "off", null, Enum.GetNames(typeof(OptimizationStrategy)));
                yield return new CommandLineArgument("backupread-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.BackupreadpolicyShort, Strings.Options.BackupreadpolicyLong, DEFAULT_BACKUPREAD_POLICY.ToString(), null, Enum.GetNames(typeof(OptimizationStrategy)));
                yield return new CommandLineArgument("exclude-non-local-files", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ExcludenonlocalfilesShort, Strings.Options.ExcludenonlocalfilesLong, "false");
                yield return new CommandLineArgument("enable-ads-backup", CommandLineArgument.ArgumentType.Boolean, Strings.Options.EnableAdsBackupShort, Strings.Options.EnableAdsBackupLong, "false");
                yield return new CommandLineArgument("disable-ads-restore", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisableAdsRestoreShort, Strings.Options.DisableAdsRestoreLong, "false");
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                yield return new CommandLineArgument("ignore-advisory-locking", CommandLineArgument.ArgumentType.Boolean, Strings.Options.IgnoreadvisorylockingShort, Strings.Options.IgnoreadvisorylockingLong, "false");

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                yield return new CommandLineArgument("disable-backup-exclusion-xattr", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablebackupexclusionxattrShort, Strings.Options.DisablebackupexclusionxattrLong, "false");

            if (OperatingSystem.IsMacOS())
            {
                yield return new CommandLineArgument("photos-handling", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.DisablephotohandlingShort, Strings.Options.DisablephotohandlingLong, DEFAULT_MACOS_PHOTOS_HANDLING.ToString(), null, Enum.GetNames(typeof(MacOSPhotosHandling)));
                yield return new CommandLineArgument("photos-library-path", CommandLineArgument.ArgumentType.Path, Strings.Options.MacosphotoslibrarypathShort, Strings.Options.MacosphotoslibrarypathLong);
            }
        }

        private IEnumerable<ICommandLineArgument> GetDebugConditionalCommands()
        {
#if DEBUG
            yield return new CommandLineArgument("unittest-mode", CommandLineArgument.ArgumentType.Boolean, Strings.Options.UnittestmodeShort, Strings.Options.UnittestmodeLong, "false");
#endif
            yield break;
        }

        /// <summary>
        /// Gets all supported commands
        /// </summary>
        public IList<ICommandLineArgument> SupportedCommands =>
        [
            new CommandLineArgument("dblock-size", CommandLineArgument.ArgumentType.Size, Strings.Options.DblocksizeShort, Strings.Options.DblocksizeLong, DEFAULT_VOLUME_SIZE, ["remote-volume-size"]),
            new CommandLineArgument("auto-cleanup", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AutocleanupShort, Strings.Options.AutocleanupLong, "false"),
            new CommandLineArgument("auto-recreate-missing-db", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AutoRecreateMissingDbShort, Strings.Options.AutoRecreateMissingDbLong, "false"),

            new CommandLineArgument("control-files", CommandLineArgument.ArgumentType.Path, Strings.Options.ControlfilesShort, Strings.Options.ControlfilesLong),
            new CommandLineArgument("skip-file-hash-checks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SkipfilehashchecksShort, Strings.Options.SkipfilehashchecksLong, "false"),
            new CommandLineArgument("dont-read-manifests", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DontreadmanifestsShort, Strings.Options.DontreadmanifestsLong, "false"),
            new CommandLineArgument("restore-path", CommandLineArgument.ArgumentType.String, Strings.Options.RestorepathShort, Strings.Options.RestorepathLong),
            new CommandLineArgument("time", CommandLineArgument.ArgumentType.DateTime, Strings.Options.TimeShort, Strings.Options.TimeLong, "now"),
            new CommandLineArgument("version", CommandLineArgument.ArgumentType.String, Strings.Options.VersionShort, Strings.Options.VersionLong, ""),
            new CommandLineArgument("version-name", CommandLineArgument.ArgumentType.String, Strings.Options.VersionnameShort, Strings.Options.VersionnameLong, ""),
            new CommandLineArgument("all-versions", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllversionsShort, Strings.Options.AllversionsLong, "false"),
            new CommandLineArgument("list-prefix-only", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ListprefixonlyShort, Strings.Options.ListprefixonlyLong, "false"),
            new CommandLineArgument("soft-delete-prefix", CommandLineArgument.ArgumentType.String, Strings.Options.SoftdeleteprefixShort, Strings.Options.SoftdeleteprefixLong),
            new CommandLineArgument("prevent-backend-rename", CommandLineArgument.ArgumentType.Boolean, Strings.Options.PreventbackendrenameShort, Strings.Options.PreventbackendrenameLong, "false"),
            new CommandLineArgument("truncate-before-delete", CommandLineArgument.ArgumentType.Boolean, Strings.Options.TruncatebeforedeleteShort, Strings.Options.TruncatebeforedeleteLong, "false"),
            new CommandLineArgument("list-folder-contents", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ListfoldercontentsShort, Strings.Options.ListfoldercontentsLong, "false"),
            new CommandLineArgument("list-missing-from-source", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ListmissingfromsourceShort, Strings.Options.ListmissingfromsourceLong, "false"),
            new CommandLineArgument("list-sets-only", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ListsetsonlyShort, Strings.Options.ListsetsonlyLong, "false"),
            new CommandLineArgument("disable-autocreate-folder", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisableautocreatefolderShort, Strings.Options.DisableautocreatefolderLong, "false"),
            new CommandLineArgument("allow-missing-source", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowmissingsourceShort, Strings.Options.AllowmissingsourceLong, "false"),
            new CommandLineArgument("abort-if-source-missing", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AbortifsourcemissingShort, Strings.Options.AbortifsourcemissingLong, "false"),
            new CommandLineArgument("keep-missing-sources", CommandLineArgument.ArgumentType.Boolean, Strings.Options.KeepmissingsourcesShort, Strings.Options.KeepmissingsourcesLong, "false"),
            new CommandLineArgument("prevent-empty-source", CommandLineArgument.ArgumentType.Boolean, Strings.Options.PreventemptysourceShort, Strings.Options.PreventemptysourceLong, "false"),

            new CommandLineArgument("disable-filetime-check", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablefiletimecheckShort, Strings.Options.DisablefiletimecheckLong, "false"),
            new CommandLineArgument("disable-filetime-check-for", CommandLineArgument.ArgumentType.String, Strings.Options.DisablefiletimecheckforShort, Strings.Options.DisablefiletimecheckforLong),
            new CommandLineArgument("check-filetime-only", CommandLineArgument.ArgumentType.Boolean, Strings.Options.CheckfiletimeonlyShort, Strings.Options.CheckfiletimeonlyLong, "false"),
            new CommandLineArgument("always-check-metadata", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AlwayscheckmetadataShort, Strings.Options.AlwayscheckmetadataLong, "false"),
            new CommandLineArgument("disable-time-tolerance", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisabletimetoleranceShort, Strings.Options.DisabletimetoleranceLong, "false"),

            new CommandLineArgument("tempdir", CommandLineArgument.ArgumentType.Path, Strings.Options.TempdirShort, Strings.Options.TempdirLong, System.IO.Path.GetTempPath()),
            new CommandLineArgument("thread-priority", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.ThreadpriorityShort, Strings.Options.ThreadpriorityLong, "normal", null, new string[] {"highest", "high", "abovenormal", "normal", "belownormal", "low", "lowest", "idle" }, Strings.Options.ThreadpriorityDeprecated),

            new CommandLineArgument("prefix", CommandLineArgument.ArgumentType.String, Strings.Options.PrefixShort, Strings.Options.PrefixLong, "duplicati"),
            new CommandLineArgument(DynamicLoader.RemoteFilenameSuffixBackend.OptionName, CommandLineArgument.ArgumentType.String, Strings.Options.RemotefilenamesuffixShort, Strings.Options.RemotefilenamesuffixLong),

            new CommandLineArgument("passphrase", CommandLineArgument.ArgumentType.Password, Strings.Options.PassphraseShort, Strings.Options.PassphraseLong),
            new CommandLineArgument("new-passphrase", CommandLineArgument.ArgumentType.Password, Strings.Options.PassphraseShort, Strings.Options.PassphraseLong),
            new CommandLineArgument("no-encryption", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NoencryptionShort, Strings.Options.NoencryptionLong, "false"),

            new CommandLineArgument("number-of-retries", CommandLineArgument.ArgumentType.Integer, Strings.Options.NumberofretriesShort, Strings.Options.NumberofretriesLong, DEFAULT_NUMBER_OF_RETRIES.ToString())
            {
                ValueRange = AtLeast(MIN_NUMBER_OF_RETRIES)
            },
            new CommandLineArgument("retry-delay", CommandLineArgument.ArgumentType.Timespan, Strings.Options.RetrydelayShort, Strings.Options.RetrydelayLong, DEFAULT_RETRY_DELAY),
            new CommandLineArgument("retry-with-exponential-backoff", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RetrywithexponentialbackoffShort, Strings.Options.RetrywithexponentialbackoffLong, "false"),

            new CommandLineArgument("synchronous-upload", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SynchronousuploadShort, Strings.Options.SynchronousuploadLong, "false", null, null, Strings.Options.SynchronousuploadDeprecated("asynchronous-upload-limit")),
            new CommandLineArgument("asynchronous-upload-limit", CommandLineArgument.ArgumentType.Integer, Strings.Options.AsynchronousconcurrentuploadlimitShort, Strings.Options.AsynchronousconcurrentuploadlimitLong, DEFAULT_ASYNCHRONOUS_UPLOAD_LIMIT.ToString(), ["asynchronous-concurrent-upload-limit"]),
            new CommandLineArgument("asynchronous-upload-folder", CommandLineArgument.ArgumentType.Path, Strings.Options.AsynchronousuploadfolderShort, Strings.Options.AsynchronousuploadfolderLong, System.IO.Path.GetTempPath()),

            new CommandLineArgument("disable-streaming-transfers", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisableStreamingShort, Strings.Options.DisableStreamingLong, "false"),

            new CommandLineArgument("throttle-upload", CommandLineArgument.ArgumentType.Size, Strings.Options.ThrottleuploadShort, Strings.Options.ThrottleuploadLong, "0kb"),
            new CommandLineArgument("throttle-download", CommandLineArgument.ArgumentType.Size, Strings.Options.ThrottledownloadShort, Strings.Options.ThrottledownloadLong, "0kb"),
            new CommandLineArgument("throttle-upload-schedule", CommandLineArgument.ArgumentType.String, Strings.Options.ThrottleuploadscheduleShort, Strings.Options.ThrottleuploadscheduleLong("throttle-upload")),
            new CommandLineArgument("throttle-download-schedule", CommandLineArgument.ArgumentType.String, Strings.Options.ThrottledownloadscheduleShort, Strings.Options.ThrottledownloadscheduleLong("throttle-download")),
            new CommandLineArgument("throttle-upload-networks", CommandLineArgument.ArgumentType.String, Strings.Options.ThrottleuploadnetworksShort, Strings.Options.ThrottleuploadnetworksLong("throttle-upload")),
            new CommandLineArgument("throttle-download-networks", CommandLineArgument.ArgumentType.String, Strings.Options.ThrottledownloadnetworksShort, Strings.Options.ThrottledownloadnetworksLong("throttle-download")),
            new CommandLineArgument("max-upload-per-run", CommandLineArgument.ArgumentType.Size, Strings.Options.MaxUploadPerRunShort, Strings.Options.MaxUploadPerRunLong),
            new CommandLineArgument("max-backup-runtime", CommandLineArgument.ArgumentType.Timespan, Strings.Options.MaxBackupRuntimeShort, Strings.Options.MaxBackupRuntimeLong),
            new CommandLineArgument("throttle-disabled", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablethrottleShort, Strings.Options.DisablethrottleLong, "false"),
            new CommandLineArgument("throttle-disabled-backends", CommandLineArgument.ArgumentType.String, Strings.Options.DisablethrottlebackendsShort, Strings.Options.DisablethrottlebackendsLong("throttle-disabled"), DEFAULT_THROTTLE_DISABLED_BACKENDS),
            new CommandLineArgument("skip-files-larger-than", CommandLineArgument.ArgumentType.Size, Strings.Options.SkipfileslargerthanShort, Strings.Options.SkipfileslargerthanLong),
            new CommandLineArgument("skip-files-smaller-than", CommandLineArgument.ArgumentType.Size, Strings.Options.SkipfilessmallerthanShort, Strings.Options.SkipfilessmallerthanLong),
            new CommandLineArgument("skip-files-modified-before", CommandLineArgument.ArgumentType.DateTime, Strings.Options.SkipfilesmodifiedbeforeShort, Strings.Options.SkipfilesmodifiedbeforeLong),
            new CommandLineArgument("skip-files-modified-after", CommandLineArgument.ArgumentType.DateTime, Strings.Options.SkipfilesmodifiedafterShort, Strings.Options.SkipfilesmodifiedafterLong),

            new CommandLineArgument("upload-unchanged-backups", CommandLineArgument.ArgumentType.Boolean, Strings.Options.UploadUnchangedBackupsShort, Strings.Options.UploadUnchangedBackupsLong, "false"),

            new CommandLineArgument("encryption-module", CommandLineArgument.ArgumentType.String, Strings.Options.EncryptionmoduleShort, Strings.Options.EncryptionmoduleLong, "aes"),
            new CommandLineArgument("compression-module", CommandLineArgument.ArgumentType.String, Strings.Options.CompressionmoduleShort, Strings.Options.CompressionmoduleLong, "zip"),
            new CommandLineArgument("parity-module", CommandLineArgument.ArgumentType.String, Strings.Options.ParitymoduleShort, Strings.Options.ParitymoduleLong, ""),

            new CommandLineArgument("enable-module", CommandLineArgument.ArgumentType.String, Strings.Options.EnablemoduleShort, Strings.Options.EnablemoduleLong),
            new CommandLineArgument("disable-module", CommandLineArgument.ArgumentType.String, Strings.Options.DisablemoduleShort, Strings.Options.DisablemoduleLong),

            new CommandLineArgument("debug-output", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DebugoutputShort, Strings.Options.DebugoutputLong, "false"),
            new CommandLineArgument("debug-retry-errors", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DebugretryerrorsShort, Strings.Options.DebugretryerrorsLong, "false"),

            new CommandLineArgument("log-file", CommandLineArgument.ArgumentType.Path, Strings.Options.LogfileShort, Strings.Options.LogfileLong),
            new CommandLineArgument("log-file-log-level", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.LogfileloglevelShort, Strings.Options.LogfileloglevelLong, "Warning", null, Enum.GetNames(typeof(Duplicati.Library.Logging.LogMessageType))),
            new CommandLineArgument("log-file-log-filter", CommandLineArgument.ArgumentType.String, Strings.Options.LogfilelogfiltersShort, Strings.Options.LogfilelogfiltersLong(System.IO.Path.PathSeparator.ToString()), null),
            new CommandLineArgument("log-file-log-ignore", CommandLineArgument.ArgumentType.String, Strings.Options.LogfilelogignoreShort, Strings.Options.LogfilelogignoreLong(System.IO.Path.PathSeparator.ToString()), null),

            new CommandLineArgument("console-log-level", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.ConsoleloglevelShort, Strings.Options.ConsoleloglevelLong, "Warning", null, Enum.GetNames(typeof(Duplicati.Library.Logging.LogMessageType))),
            new CommandLineArgument("console-log-filter", CommandLineArgument.ArgumentType.String, Strings.Options.ConsolelogfiltersShort, Strings.Options.ConsolelogfiltersLong(System.IO.Path.PathSeparator.ToString()), null),
            new CommandLineArgument("console-log-ignore", CommandLineArgument.ArgumentType.String, Strings.Options.ConsolelogignoreShort, Strings.Options.ConsolelogignoreLong(System.IO.Path.PathSeparator.ToString()), null),

            new CommandLineArgument("log-level", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.LoglevelShort, Strings.Options.LoglevelLong, "Warning", null, Enum.GetNames(typeof(Duplicati.Library.Logging.LogMessageType)), Strings.Options.LogLevelDeprecated("log-file-log-level", "console-log-level")),
            new CommandLineArgument("suppress-warnings", CommandLineArgument.ArgumentType.String, Strings.Options.SuppresswarningsShort, Strings.Options.SuppresswarningsLong),

            new CommandLineArgument("log-http-requests", CommandLineArgument.ArgumentType.Boolean, Strings.Options.LoghttprequestsShort, Strings.Options.LoghttprequestsLong, "false"),
            new CommandLineArgument("log-socket-data", CommandLineArgument.ArgumentType.Integer, Strings.Options.LogsocketdataShort, Strings.Options.LogsocketdataLong, "-1"),

            new CommandLineArgument("profile-all-database-queries", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ProfilealldatabasequeriesShort, Strings.Options.ProfilealldatabasequeriesLong, "false"),
            new CommandLineArgument("long-database-query-threshold", CommandLineArgument.ArgumentType.Timespan, Strings.Options.LongdatabasequerythresholdShort, Strings.Options.LongdatabasequerythresholdLong, DEFAULT_LONG_DATABASE_QUERY_THRESHOLD),
            new CommandLineArgument("store-metadata-content-in-database", CommandLineArgument.ArgumentType.Boolean, Strings.Options.StoremetadatacontentindatabaseShort, Strings.Options.StoremetadatacontentindatabaseLong, "false"),
            new CommandLineArgument(FILTER_CASE_SENSITIVITY_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.Options.FiltercasesensitivityShort, Strings.Options.FiltercasesensitivityLong, nameof(FilterCaseSensitivityMode.Default).ToLowerInvariant(), null, Enum.GetNames(typeof(FilterCaseSensitivityMode)).Select(x => x.ToLowerInvariant()).ToArray()),

            new CommandLineArgument("list-verify-uploads", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ListverifyuploadsShort, Strings.Options.ListverifyuploadsLong, "false"),
            new CommandLineArgument("allow-sleep", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowsleepShort, Strings.Options.AllowsleepLong, "false"),
            new CommandLineArgument("use-background-io-priority", CommandLineArgument.ArgumentType.Boolean, Strings.Options.UsebackgroundiopriorityShort, Strings.Options.UsebackgroundiopriorityLong, "false"),
            new CommandLineArgument("no-connection-reuse", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NoconnectionreuseShort, Strings.Options.NoconnectionreuseLong, "false"),

            new CommandLineArgument("quota-size", CommandLineArgument.ArgumentType.Size, Strings.Options.QuotasizeShort, Strings.Options.QuotasizeLong),
            new CommandLineArgument("quota-warning-threshold", CommandLineArgument.ArgumentType.Integer, Strings.Options.QuotaWarningThresholdShort, Strings.Options.QuotaWarningThresholdLong, DEFAULT_QUOTA_WARNING_THRESHOLD.ToString()),
            new CommandLineArgument("changed-files-warning-threshold", CommandLineArgument.ArgumentType.Integer, Strings.Options.ChangedFilesWarningThresholdShort, Strings.Options.ChangedFilesWarningThresholdLong(Operation.BackupHandler.MIN_CHANGED_FILES_FOR_WARNING), DEFAULT_CHANGED_FILES_WARNING_THRESHOLD.ToString()),
            new CommandLineArgument("quota-disable", CommandLineArgument.ArgumentType.Boolean, Strings.Options.QuotaDisableShort, Strings.Options.QuotaDisableLong("quota-size"), "false"),

            new CommandLineArgument("symlink-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.SymlinkpolicyShort, Strings.Options.SymlinkpolicyLong("store", "ignore", "follow"), Enum.GetName(typeof(SymlinkStrategy), SymlinkStrategy.Store), null, Enum.GetNames(typeof(SymlinkStrategy))),
            new CommandLineArgument("hardlink-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.HardlinkpolicyShort, Strings.Options.HardlinkpolicyLong("first", "all", "none"), Enum.GetName(typeof(HardlinkStrategy), HardlinkStrategy.All), null, Enum.GetNames(typeof(HardlinkStrategy))),
            new CommandLineArgument("exclude-files-attributes", CommandLineArgument.ArgumentType.Flags, Strings.Options.ExcludefilesattributesShort, Strings.Options.ExcludefilesattributesLong, null, null, Common.IO.ExtendedFileAttributes.GetNames(false).ToArray()),
            new CommandLineArgument("compression-extension-file", CommandLineArgument.ArgumentType.Path, Strings.Options.CompressionextensionfileShort, Strings.Options.CompressionextensionfileLong(DEFAULT_COMPRESSED_EXTENSION_FILE), DEFAULT_COMPRESSED_EXTENSION_FILE),

            new CommandLineArgument("machine-id", CommandLineArgument.ArgumentType.String, Strings.Options.MachineidShort, Strings.Options.MachineidLong, Library.AutoUpdater.DataFolderManager.GetMachineID(probeOnly: true)),
            new CommandLineArgument("machine-name", CommandLineArgument.ArgumentType.String, Strings.Options.MachinenameShort, Strings.Options.MachinenameLong, Library.AutoUpdater.DataFolderManager.MachineName),
            new CommandLineArgument("backup-id", CommandLineArgument.ArgumentType.String, Strings.Options.BackupidShort, Strings.Options.BackupidLong, ""),
            new CommandLineArgument("backup-name", CommandLineArgument.ArgumentType.String, Strings.Options.BackupnameShort, Strings.Options.BackupnameLong, DefaultBackupName),
            new CommandLineArgument("next-scheduled-run", CommandLineArgument.ArgumentType.String, Strings.Options.NextscheduledrunShort, Strings.Options.NextscheduledrunLong),

            new CommandLineArgument("verbose", CommandLineArgument.ArgumentType.Boolean, Strings.Options.VerboseShort, Strings.Options.VerboseLong, "false", null, null, Strings.Options.VerboseDeprecated),
            new CommandLineArgument("full-result", CommandLineArgument.ArgumentType.Boolean, Strings.Options.FullresultShort, Strings.Options.FullresultLong, "false", new string[] { "full-results" }),

            new CommandLineArgument("overwrite", CommandLineArgument.ArgumentType.Boolean, Strings.Options.OverwriteShort, Strings.Options.OverwriteLong, "false"),
            new CommandLineArgument("skip-existing-files", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SkipexistingfilesShort, Strings.Options.SkipexistingfilesLong("overwrite"), "false"),

            new CommandLineArgument("dbpath", CommandLineArgument.ArgumentType.Path, Strings.Options.DbpathShort, Strings.Options.DbpathLong),
            new CommandLineArgument("blocksize", CommandLineArgument.ArgumentType.Size, Strings.Options.BlocksizeShort, Strings.Options.BlocksizeLong, DEFAULT_BLOCKSIZE),
            new CommandLineArgument("file-read-buffer-size", CommandLineArgument.ArgumentType.Size, Strings.Options.FilereadbuffersizeShort, Strings.Options.FilereadbuffersizeLong, "0kb", null, null, Strings.Options.FilereadbuffersizeDeprecated),
            new CommandLineArgument("skip-metadata", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SkipmetadataShort, Strings.Options.SkipmetadataLong, "false"),
            new CommandLineArgument("restore-permissions", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestorepermissionsShort, Strings.Options.RestorepermissionsLong, "false"),
            new CommandLineArgument("register-restored-items", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RegisterrestoreditemsShort, Strings.Options.RegisterrestoreditemsLong, "false"),
            new CommandLineArgument("skip-restore-verification", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SkiprestoreverificationShort, Strings.Options.SkiprestoreverificationLong, "false"),
            new CommandLineArgument("disable-filepath-cache", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablefilepathcacheShort, Strings.Options.DisablefilepathcacheLong, "true", null, null, Strings.Options.DisablefilepathcacheDeprecated),
            new CommandLineArgument("changed-files", CommandLineArgument.ArgumentType.Path, Strings.Options.ChangedfilesShort, Strings.Options.ChangedfilesLong),
            new CommandLineArgument("deleted-files", CommandLineArgument.ArgumentType.Path, Strings.Options.DeletedfilesShort, Strings.Options.DeletedfilesLong("changed-files")),
            new CommandLineArgument("changed-files-list", CommandLineArgument.ArgumentType.Path, Strings.Options.ChangedfileslistShort, Strings.Options.ChangedfileslistLong("changed-files")),
            new CommandLineArgument("disable-synthetic-filelist", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablesyntheticfilelistShort, Strings.Options.DisablesyntehticfilelistLong, "false"),

            new CommandLineArgument("threshold", CommandLineArgument.ArgumentType.Integer, Strings.Options.ThresholdShort, Strings.Options.ThresholdLong, DEFAULT_THRESHOLD.ToString()),
            new CommandLineArgument("index-file-policy", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.IndexfilepolicyShort, Strings.Options.IndexfilepolicyLong, IndexFileStrategy.Full.ToString(), null, Enum.GetNames(typeof(IndexFileStrategy))),
            new CommandLineArgument("no-backend-verification", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NobackendverificationShort, Strings.Options.NobackendverificationLong, "false"),
            new CommandLineArgument("case-insensitive-remote", CommandLineArgument.ArgumentType.Boolean, Strings.Options.CaseinsensitiveremoteShort, Strings.Options.CaseinsensitiveremoteLong, "false"),
            new CommandLineArgument("backup-temp-tables-on-disk", CommandLineArgument.ArgumentType.Boolean, Strings.Options.BackupTempTablesOnDiskShort, Strings.Options.BackupTempTablesOnDiskLong, "false"),
            new CommandLineArgument("backup-test-samples", CommandLineArgument.ArgumentType.Integer, Strings.Options.BackendtestsamplesShort, Strings.Options.BackendtestsamplesLong("no-backend-verification"), DEFAULT_BACKUP_TEST_SAMPLES.ToString())
            {
                ValueRange = AtLeast(MIN_BACKUP_TEST_SAMPLES)
            },
            new CommandLineArgument("backup-test-percentage", CommandLineArgument.ArgumentType.Decimal, Strings.Options.BackendtestpercentageShort, Strings.Options.BackendtestpercentageLong, "0.1")
            {
                ValueRange = new CommandLineArgumentRange(
                    MIN_BACKUP_TEST_PERCENTAGE.ToString(CultureInfo.InvariantCulture),
                    MAX_BACKUP_TEST_PERCENTAGE.ToString(CultureInfo.InvariantCulture))
            },
            new CommandLineArgument("full-remote-verification", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.FullremoteverificationShort, Strings.Options.FullremoteverificationLong("no-backend-verification"), Enum.GetName(typeof(RemoteTestStrategy), RemoteTestStrategy.False), null, Enum.GetNames(typeof(RemoteTestStrategy))),
            new CommandLineArgument("dont-replace-faulty-index-files", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ReplaceFaultyIndexFilesShort, Strings.Options.ReplaceFaultyIndexFilesLong, "false"),

            new CommandLineArgument("dry-run", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DryrunShort, Strings.Options.DryrunLong, "false", new string[] { "dryrun" }),

            new CommandLineArgument("block-hash-algorithm", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.BlockhashalgorithmShort, Strings.Options.BlockhashalgorithmLong, DEFAULT_BLOCK_HASH_ALGORITHM, null, HashFactory.GetSupportedHashes()),
            new CommandLineArgument("file-hash-algorithm", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.FilehashalgorithmShort, Strings.Options.FilehashalgorithmLong, DEFAULT_FILE_HASH_ALGORITHM, null, HashFactory.GetSupportedHashes()),

            new CommandLineArgument("no-auto-compact", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NoautocompactShort, Strings.Options.NoautocompactLong, "false"),
            new CommandLineArgument("small-file-size", CommandLineArgument.ArgumentType.Size, Strings.Options.SmallfilesizeShort, Strings.Options.SmallfilesizeLong),
            new CommandLineArgument("small-file-max-count", CommandLineArgument.ArgumentType.Integer, Strings.Options.SmallfilemaxcountShort, Strings.Options.SmallfilemaxcountLong, DEFAULT_SMALL_FILE_MAX_COUNT.ToString()),

            new CommandLineArgument("patch-with-local-blocks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.PatchwithlocalblocksShort, Strings.Options.PatchwithlocalblocksLong, "false", null, null, Strings.Options.PatchwithlocalblocksDeprecated("restore-with-local-blocks")),
            new CommandLineArgument("no-local-db", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NolocaldbShort, Strings.Options.NolocaldbLong, "false"),
            new CommandLineArgument("dont-compress-restore-paths", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DontcompressrestorepathsShort, Strings.Options.DontcompressrestorepathsLong, "false"),
            new CommandLineArgument("allow-restore-outside-target-directory", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowRestoreOutsideTargetDirectoryShort, Strings.Options.AllowRestoreOutsideTargetDirectoryLong, "false"),
            new CommandLineArgument("allow-restore-through-symlinks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowRestoreThroughSymlinksShort, Strings.Options.AllowRestoreThroughSymlinksLong, "false"),

            new CommandLineArgument("keep-versions", CommandLineArgument.ArgumentType.Integer, Strings.Options.KeepversionsShort, Strings.Options.KeepversionsLong, DEFAULT_KEEP_VERSIONS.ToString())
            {
                ValueRange = AtLeast(MIN_KEEP_VERSIONS)
            },
            new CommandLineArgument("keep-time", CommandLineArgument.ArgumentType.Timespan, Strings.Options.KeeptimeShort, Strings.Options.KeeptimeLong),
            new CommandLineArgument("keep-size", CommandLineArgument.ArgumentType.Size, Strings.Options.KeepsizeShort, Strings.Options.KeepsizeLong),
            new CommandLineArgument("keep-versions-with-label", CommandLineArgument.ArgumentType.Boolean, Strings.Options.KeepversionswithlabelShort, Strings.Options.KeepversionswithlabelLong, "false"),
            new CommandLineArgument("remote-file-lock-duration", CommandLineArgument.ArgumentType.Timespan, Strings.Options.RemotefilelockdurationShort, Strings.Options.RemotefilelockdurationLong),
            new CommandLineArgument("retention-policy", CommandLineArgument.ArgumentType.String, Strings.Options.RetentionPolicyShort, Strings.Options.RetentionPolicyLong),
            new CommandLineArgument("retention-policy-minimum-versions", CommandLineArgument.ArgumentType.Integer, Strings.Options.RetentionPolicyMinimumVersionsShort, Strings.Options.RetentionPolicyMinimumVersionsLong, "0")
            {
                ValueRange = AtLeast(MIN_RETENTION_POLICY_MINIMUM_VERSIONS)
            },
            new CommandLineArgument("retention-policy-delete-partials", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RetentionPolicyDeletePartialsShort, Strings.Options.RetentionPolicyDeletePartialsLong, "false"),
            new CommandLineArgument("upload-verification-file", CommandLineArgument.ArgumentType.Boolean, Strings.Options.UploadverificationfileShort, Strings.Options.UploadverificationfileLong, "false"),
            new CommandLineArgument("allow-passphrase-change", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowpassphrasechangeShort, Strings.Options.AllowpassphrasechangeLong, "false"),
            new CommandLineArgument("allow-unencrypted-volumes", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowunencryptedvolumesShort, Strings.Options.AllowunencryptedvolumesLong, "false"),
            new CommandLineArgument("no-local-blocks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.NolocalblocksShort, Strings.Options.NolocalblocksLong, "false", null, null, Strings.Options.NolocalblocksDeprecated("restore-with-local-blocks")),
            new CommandLineArgument("restore-with-local-blocks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestorewithlocalblocksShort, Strings.Options.RestorewithlocalblocksLong, "false"),
            new CommandLineArgument("full-block-verification", CommandLineArgument.ArgumentType.Boolean, Strings.Options.FullblockverificationShort, Strings.Options.FullblockverificationLong, "false"),
            new CommandLineArgument("allow-full-removal", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowfullremovalShort, Strings.Options.AllowfullremovalLong, "false"),

            new CommandLineArgument("log-retention", CommandLineArgument.ArgumentType.Timespan, Strings.Options.LogretentionShort, Strings.Options.LogretentionLong, DEFAULT_LOG_RETENTION),

            new CommandLineArgument("repair-only-paths", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RepaironlypathsShort, Strings.Options.RepaironlypathsLong, "false"),
            new CommandLineArgument("repair-force-block-use", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RepairforceblockuseShort, Strings.Options.RepairforceblockuseLong, "false"),
            new CommandLineArgument("repair-ignore-outdated-database", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RepairignoreoutdateddatabaseShort, Strings.Options.RepairignoreoutdateddatabaseLong, "false"),
            new CommandLineArgument("force-locale", CommandLineArgument.ArgumentType.String, Strings.Options.ForcelocaleShort, Strings.Options.ForcelocaleLong),
            new CommandLineArgument("force-actual-date", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ForceActualDateShort, Strings.Options.ForceActualDateLong, "false"),

            new CommandLineArgument("concurrency-max-threads", CommandLineArgument.ArgumentType.Integer, Strings.Options.ConcurrencymaxthreadsShort, Strings.Options.ConcurrencymaxthreadsLong, "0"),
            new CommandLineArgument("concurrency-block-hashers", CommandLineArgument.ArgumentType.Integer, Strings.Options.ConcurrencyblockhashersShort, Strings.Options.ConcurrencyblockhashersLong, DEFAULT_BLOCK_HASHERS.ToString())
            {
                ValueRange = AtLeast(MIN_CONCURRENCY_BLOCK_HASHERS)
            },
            new CommandLineArgument("concurrency-compressors", CommandLineArgument.ArgumentType.Integer, Strings.Options.ConcurrencycompressorsShort, Strings.Options.ConcurrencycompressorsLong, DEFAULT_COMPRESSORS.ToString())
            {
                ValueRange = AtLeast(MIN_CONCURRENCY_COMPRESSORS)
            },
            new CommandLineArgument("concurrency-fileprocessors", CommandLineArgument.ArgumentType.Integer, Strings.Options.ConcurrencyfileprocessorsShort, Strings.Options.ConcurrencyfileprocessorsLong, DEFAULT_FILE_PROCESSORS.ToString())
            {
                ValueRange = AtLeast(MIN_CONCURRENCY_FILEPROCESSORS)
            },

            new CommandLineArgument("auto-vacuum", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AutoVacuumShort, Strings.Options.AutoVacuumLong, "false"),
            new CommandLineArgument("disable-file-scanner", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablefilescannerShort, Strings.Options.DisablefilescannerLong, "false"),
            new CommandLineArgument("disable-filelist-consistency-checks", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablefilelistconsistencychecksShort, Strings.Options.DisablefilelistconsistencychecksLong, "false"),

            new CommandLineArgument("exclude-empty-folders", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ExcludeemptyfoldersShort, Strings.Options.ExcludeemptyfoldersLong, "false"),
            new CommandLineArgument("one-file-system", CommandLineArgument.ArgumentType.Boolean, Strings.Options.OnefilesystemShort, Strings.Options.OnefilesystemLong, "false"),
            new CommandLineArgument("include-kernel-file-systems", CommandLineArgument.ArgumentType.Boolean, Strings.Options.IncludekernelfilesystemsShort, Strings.Options.IncludekernelfilesystemsLong, "false"),
            new CommandLineArgument("ignore-filenames", CommandLineArgument.ArgumentType.Path, Strings.Options.IgnorefilenamesShort, Strings.Options.IgnorefilenamesLong, "CACHEDIR.TAG"),
            new CommandLineArgument("exclusion-file-name", CommandLineArgument.ArgumentType.String, Strings.Options.ExclusionfilenameShort, Strings.Options.ExclusionfilenameLong, DEFAULT_EXCLUSION_FILE_NAME),
            new CommandLineArgument("restore-symlink-metadata", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoresymlinkmetadataShort, Strings.Options.RestoresymlinkmetadataLong, "false"),
            new CommandLineArgument("rebuild-missing-dblock-files", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RebuildmissingdblockfilesShort, Strings.Options.RebuildmissingdblockfilesLong, "false"),
            new CommandLineArgument("disable-partial-dblock-recovery", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisablePartialDblockRecoveryShort, Strings.Options.DisablePartialDblockRecoveryLong, "false"),
            new CommandLineArgument("disable-replace-missing-metadata", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisableReplaceMissingMetadataShort, Strings.Options.DisableReplaceMissingMetadataLong, "false"),
            new CommandLineArgument("purge-damaged-volumes", CommandLineArgument.ArgumentType.Boolean, Strings.Options.PurgeDamagedVolumesShort, Strings.Options.PurgeDamagedVolumesLong, "false"),
            new CommandLineArgument("reduced-purge-statistics", CommandLineArgument.ArgumentType.Boolean, Strings.Options.ReducedPurgeStatisticsShort, Strings.Options.ReducedPurgeStatisticsLong, "false"),
            new CommandLineArgument("repair-refresh-lock-info", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RepairRefreshLockInfoShort, Strings.Options.RepairRefreshLockInfoLong, "false"),
            new CommandLineArgument("refresh-lock-info-complete", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RefreshLockInfoCompleteShort, Strings.Options.RefreshLockInfoCompleteLong, "false"),

            new CommandLineArgument("auto-compact-interval", CommandLineArgument.ArgumentType.Timespan, Strings.Options.AutoCompactIntervalShort, Strings.Options.AutoCompactIntervalLong, "0m"),
            new CommandLineArgument("auto-vacuum-interval", CommandLineArgument.ArgumentType.Timespan, Strings.Options.AutoVacuumIntervalShort, Strings.Options.AutoVacuumIntervalLong, "0m"),
            new CommandLineArgument("perform-restore-test-after", CommandLineArgument.ArgumentType.Timespan, Strings.Options.PerformRestoreTestAfterShort, Strings.Options.PerformRestoreTestAfterLong, "0s"),

            new CommandLineArgument("secret-provider", CommandLineArgument.ArgumentType.Password, Strings.Options.SecretProviderShort, Strings.Options.SecretProviderLong(Library.AutoUpdater.PackageHelper.GetExecutableName(AutoUpdater.PackageHelper.NamedExecutable.SecretTool))),
            new CommandLineArgument("secret-provider-pattern", CommandLineArgument.ArgumentType.String, Strings.Options.SecretProviderPatternShort, Strings.Options.SecretProviderPatternLong, SecretProviderHelper.DEFAULT_PATTERN),
            new CommandLineArgument("secret-provider-cache", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.SecretProviderCacheShort, Strings.Options.SecretProviderCacheLong, Enum.GetName(SecretProviderHelper.CachingLevel.None), null, Enum.GetNames(typeof(SecretProviderHelper.CachingLevel))),
            new CommandLineArgument(SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.Options.DisableSecretProviderShort, Strings.Options.DisableSecretProviderLong, Enum.GetName(SecretProviderHelper.DisableSecretProviderMode.None), null, Enum.GetNames(typeof(SecretProviderHelper.DisableSecretProviderMode))),
            new CommandLineArgument("cpu-intensity", CommandLineArgument.ArgumentType.Integer, Strings.Options.CPUIntensityShort, Strings.Options.CPUIntensityLong, "10", null, ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10"])
            {
                ValueRange = new CommandLineArgumentRange(
                    MIN_CPU_INTENSITY.ToString(CultureInfo.InvariantCulture),
                    MAX_CPU_INTENSITY.ToString(CultureInfo.InvariantCulture))
            },

            new CommandLineArgument("remote-sync-json-config", CommandLineArgument.ArgumentType.String, Strings.Options.RemoteSyncJsonConfigShort, Strings.Options.RemoteSyncJsonConfigLong),

            new CommandLineArgument("restore-cache-max", CommandLineArgument.ArgumentType.Size, Strings.Options.RestoreCacheMaxShort, Strings.Options.RestoreCacheMaxLong, DEFAULT_RESTORE_CACHE_MAX),
            new CommandLineArgument("restore-cache-evict", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreCacheEvictShort, Strings.Options.RestoreCacheEvictLong, DEFAULT_RESTORE_CACHE_EVICT.ToString())
            {
                ValueRange = new CommandLineArgumentRange(
                    MIN_RESTORE_CACHE_EVICT.ToString(CultureInfo.InvariantCulture),
                    MAX_RESTORE_CACHE_EVICT.ToString(CultureInfo.InvariantCulture))
            },
            new CommandLineArgument("restore-file-processors", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreFileprocessorsShort, Strings.Options.RestoreFileprocessorsLong, DEFAULT_RESTORE_FILE_PROCESSORS.ToString())
            {
                ValueRange = AtLeast(MIN_RESTORE_WORKERS)
            },
            new CommandLineArgument("restore-all-files", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.RestoreAllFilesShort, Strings.Options.RestoreAllFilesLong("restore-path"), nameof(RestoreAllFilesMode.False), null, Enum.GetNames(typeof(RestoreAllFilesMode))),
            new CommandLineArgument("restore-legacy", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreLegacyShort, Strings.Options.RestoreLegacyLong, "false"),
            new CommandLineArgument(RESTORE_EXACT_TIME_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreExactTimeShort, Strings.Options.RestoreExactTimeLong("time"), "false"),
            new CommandLineArgument("disable-fast-direct-restore", CommandLineArgument.ArgumentType.Boolean, Strings.Options.DisableFastDirectRestoreShort, Strings.Options.DisableFastDirectRestoreLong, "false"),
            new CommandLineArgument("restore-files-modified-after", CommandLineArgument.ArgumentType.DateTime, Strings.Options.RestoreFilesModifiedAfterShort, Strings.Options.RestoreFilesModifiedAfterLong),
            new CommandLineArgument("restore-preallocate-size", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestorePreallocateSizeShort, Strings.Options.RestorePreallocateSizeLong, "false"),
            new CommandLineArgument("restore-sparse-files", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreSparseFilesShort, Strings.Options.RestoreSparseFilesLong, "false"),
            new CommandLineArgument("restore-temp-tables-on-disk", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreTempTablesOnDiskShort, Strings.Options.RestoreTempTablesOnDiskLong, "false"),
            new CommandLineArgument("unfreeze", CommandLineArgument.ArgumentType.Boolean, Strings.Options.UnfreezeShort, Strings.Options.UnfreezeLong, "false"),
            new CommandLineArgument("unfreeze-check-interval", CommandLineArgument.ArgumentType.Timespan, Strings.Options.UnfreezeCheckIntervalShort, Strings.Options.UnfreezeCheckIntervalLong, DEFAULT_UNFREEZE_CHECK_INTERVAL),
            new CommandLineArgument("restore-volume-cache-hint", CommandLineArgument.ArgumentType.Size, Strings.Options.RestoreVolumeCacheHintShort, Strings.Options.RestoreVolumeCacheHintLong, DEFAULT_RESTORE_VOLUME_CACHE_HINT),
            new CommandLineArgument("restore-volume-cache-min-free", CommandLineArgument.ArgumentType.Size, Strings.Options.RestoreVolumeCacheMinFreeShort, Strings.Options.RestoreVolumeCacheMinFreeLong, DEFAULT_RESTORE_VOLUME_CACHE_MIN_FREE),
            new CommandLineArgument("restore-volume-decompressors", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreVolumeDecompressorsShort, Strings.Options.RestoreVolumeDecompressorsLong, DEFAULT_RESTORE_VOLUME_DECOMPRESSORS.ToString())
            {
                ValueRange = AtLeast(MIN_RESTORE_WORKERS)
            },
            new CommandLineArgument("restore-volume-decryptors", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreVolumeDecryptorsShort, Strings.Options.RestoreVolumeDecryptorsLong, DEFAULT_RESTORE_VOLUME_DECRYPTORS.ToString())
            {
                ValueRange = AtLeast(MIN_RESTORE_WORKERS)
            },
            new CommandLineArgument("restore-volume-downloaders", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreVolumeDownloadersShort, Strings.Options.RestoreVolumeDownloadersLong, DEFAULT_RESTORE_VOLUME_DOWNLOADERS.ToString())
            {
                ValueRange = AtLeast(MIN_RESTORE_WORKERS)
            },
            new CommandLineArgument("restore-channel-buffer-size", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreChannelBufferSizeShort, Strings.Options.RestoreChannelBufferSizeLong, DEFAULT_RESTORE_CHANNEL_BUFFER_SIZE.ToString())
            {
                ValueRange = AtLeast(MIN_RESTORE_CHANNEL_BUFFER_SIZE)
            },
            new CommandLineArgument("internal-profiling", CommandLineArgument.ArgumentType.Boolean, Strings.Options.InternalProfilingShort, Strings.Options.InternalProfilingLong, "false"),
            new CommandLineArgument("ignore-update-if-version-exists", CommandLineArgument.ArgumentType.Boolean, Strings.Options.IgnoreUpdateIfVersionExistsShort, Strings.Options.IgnoreUpdateIfVersionExistsLong, "false"),

            new CommandLineArgument("allow-paths-in-log-messages", CommandLineArgument.ArgumentType.Boolean, Strings.Options.AllowPathsInLogMessagesShort, Strings.Options.AllowPathsInLogMessagesLong, "false"),
            new CommandLineArgument(Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING, CommandLineArgument.ArgumentType.Boolean, Strings.Options.ReducedReportingShort, Strings.Options.ReducedReportingLong, "false"),

            new CommandLineArgument("sync-recheck", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncRecheckShort, Strings.Options.SyncRecheckLong, "false"),
            new CommandLineArgument(SYNC_THEN_DELETE_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncThenDeleteShort, Strings.Options.SyncThenDeleteLong, "false"),
            new CommandLineArgument("sync-verify-hash", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncVerifyHashShort, Strings.Options.SyncVerifyHashLong, "false"),
            new CommandLineArgument("sync-keep-modification-time", CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncKeepModificationTimeShort, Strings.Options.SyncKeepModificationTimeLong, "false"),
            new CommandLineArgument("sync-remote-state", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.SyncRemoteStateShort, Strings.Options.SyncRemoteStateLong, Enum.GetName(typeof(SyncRemoteState), SyncRemoteState.UseRemoteState), null, Enum.GetNames(typeof(SyncRemoteState))),
            new CommandLineArgument(SYNC_SNAPSHOT_FOLDERS_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncSnapshotFoldersShort, Strings.Options.SyncSnapshotFoldersLong(SYNC_THEN_DELETE_OPTION, SYNC_KEEP_SNAPSHOTS_OPTION, SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION), "false"),
            new CommandLineArgument(SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.Options.SyncSnapshotDisableHardlinksShort, Strings.Options.SyncSnapshotDisableHardlinksLong(SYNC_SNAPSHOT_FOLDERS_OPTION), "false"),
            new CommandLineArgument(SYNC_KEEP_SNAPSHOTS_OPTION, CommandLineArgument.ArgumentType.Integer, Strings.Options.SyncKeepSnapshotsShort, Strings.Options.SyncKeepSnapshotsLong(SYNC_SNAPSHOT_FOLDERS_OPTION), "0")
            {
                ValueRange = AtLeast(MIN_SYNC_KEEP_SNAPSHOTS)
            },
            new CommandLineArgument(SYNC_MAX_DEPTH_OPTION, CommandLineArgument.ArgumentType.Integer, Strings.Options.SyncMaxDepthShort, Strings.Options.SyncMaxDepthLong),

            new CommandLineArgument("restore-test-mode", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.RestoreTestModeShort, Strings.Options.RestoreTestModeLong("restore-test-sample-count", "restore-test-sample-percent", "restore-test-rolling-window"), Enum.GetName(typeof(RestoreTestMode), RestoreTestMode.RandomFiles), null, Enum.GetNames(typeof(RestoreTestMode))),
            new CommandLineArgument("restore-test-sample-count", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreTestSampleCountShort, Strings.Options.RestoreTestSampleCountLong, DEFAULT_RESTORE_TEST_SAMPLE_COUNT.ToString()),
            new CommandLineArgument("restore-test-sample-percent", CommandLineArgument.ArgumentType.Decimal, Strings.Options.RestoreTestSamplePercentShort, Strings.Options.RestoreTestSamplePercentLong, DEFAULT_RESTORE_TEST_SAMPLE_PERCENT)
            {
                ValueRange = new CommandLineArgumentRange(
                    MIN_RESTORE_TEST_SAMPLE_PERCENT.ToString(CultureInfo.InvariantCulture),
                    MAX_RESTORE_TEST_SAMPLE_PERCENT.ToString(CultureInfo.InvariantCulture))
            },
            new CommandLineArgument("restore-test-rolling-window", CommandLineArgument.ArgumentType.Timespan, Strings.Options.RestoreTestRollingWindowShort, Strings.Options.RestoreTestRollingWindowLong, DEFAULT_RESTORE_TEST_ROLLING_WINDOW),
            new CommandLineArgument("restore-test-version", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreTestVersionShort, Strings.Options.RestoreTestVersionLong("version"), "0"),
            new CommandLineArgument("restore-test-recreate-database", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreTestRecreateDatabaseShort, Strings.Options.RestoreTestRecreateDatabaseLong, "false"),
            new CommandLineArgument("restore-test-diskimage", CommandLineArgument.ArgumentType.Enumeration, Strings.Options.RestoreTestDiskImageShort, Strings.Options.RestoreTestDiskImageLong, Enum.GetName(typeof(RestoreTestDiskImageMode), RestoreTestDiskImageMode.Structure), null, Enum.GetNames(typeof(RestoreTestDiskImageMode))),
            new CommandLineArgument("restore-test-compare-source", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreTestCompareSourceShort, Strings.Options.RestoreTestCompareSourceLong, "false"),
            new CommandLineArgument("restore-test-verify-metadata", CommandLineArgument.ArgumentType.Boolean, Strings.Options.RestoreTestVerifyMetadataShort, Strings.Options.RestoreTestVerifyMetadataLong, "false"),
            new CommandLineArgument("restore-test-max-download-size", CommandLineArgument.ArgumentType.Size, Strings.Options.RestoreTestMaxDownloadSizeShort, Strings.Options.RestoreTestMaxDownloadSizeLong),
            new CommandLineArgument("restore-test-max-runtime", CommandLineArgument.ArgumentType.Timespan, Strings.Options.RestoreTestMaxRuntimeShort, Strings.Options.RestoreTestMaxRuntimeLong),
            new CommandLineArgument("restore-test-temp-path", CommandLineArgument.ArgumentType.Path, Strings.Options.RestoreTestTempPathShort, Strings.Options.RestoreTestTempPathLong("tempdir")),
            new CommandLineArgument("restore-test-seed", CommandLineArgument.ArgumentType.Integer, Strings.Options.RestoreTestSeedShort, Strings.Options.RestoreTestSeedLong),
            new CommandLineArgument("restore-test-include", CommandLineArgument.ArgumentType.String, Strings.Options.RestoreTestIncludeShort, Strings.Options.RestoreTestIncludeLong(System.IO.Path.PathSeparator.ToString())),
            new CommandLineArgument("restore-test-exclude", CommandLineArgument.ArgumentType.String, Strings.Options.RestoreTestExcludeShort, Strings.Options.RestoreTestExcludeLong(System.IO.Path.PathSeparator.ToString())),

            .. GetOSConditionalCommands(),
            .. GetDebugConditionalCommands(),
        ];

        /// <summary>
        /// Gets or sets the current main action of the instance
        /// </summary>
        public OperationMode MainAction
        {
            get
            {
                var value = m_options.GetValueOrDefault("main-action");
                return string.IsNullOrEmpty(value)
                    ? ((OperationMode)(-1))
                    : (OperationMode)Enum.Parse(typeof(OperationMode), value);
            }
            set { m_options["main-action"] = value.ToString(); }
        }

        /// <summary>
        /// Gets the size of each volume in bytes
        /// </summary>
        public long VolumeSize
        {
            get
            {
                var volsize = GetString("dblock-size", DEFAULT_VOLUME_SIZE);
#if DEBUG
                return Math.Max(1024 * 10, ParseSize("dblock-size", volsize, "mb"));
#else
                return Math.Max(1024 * 1024, ParseSize("dblock-size", volsize, "mb"));
#endif
            }
        }

        /// <summary>
        /// Gets the maximum size of a single file
        /// </summary>
        public long SkipFilesLargerThan
        {
            get
            {
                var value = m_options.GetValueOrDefault("skip-files-larger-than");
                return string.IsNullOrWhiteSpace(value)
                    ? long.MaxValue
                    : ParseSize("skip-files-larger-than", value, "mb");
            }
        }

        /// <summary>
        /// Gets the size a file must reach to be backed up, or 0 to not skip small files
        /// </summary>
        public long SkipFilesSmallerThan
        {
            get
            {
                var value = m_options.GetValueOrDefault("skip-files-smaller-than");
                return string.IsNullOrWhiteSpace(value)
                    ? 0
                    : ParseSize("skip-files-smaller-than", value, "mb");
            }
        }

        /// <summary>
        /// Gets the time before which a file must have been modified to be skipped, in UTC, or <c>null</c> to not skip by time
        /// </summary>
        public DateTime? SkipFilesModifiedBefore => GetModifiedTimeLimit("skip-files-modified-before");

        /// <summary>
        /// Gets the time after which a file must have been modified to be skipped, in UTC, or <c>null</c> to not skip by time
        /// </summary>
        public DateTime? SkipFilesModifiedAfter => GetModifiedTimeLimit("skip-files-modified-after");

        /// <summary>
        /// Gets the time a file must have been modified at or after to be restored, in UTC, or <c>null</c> to restore files regardless of their modification time
        /// </summary>
        public DateTime? RestoreFilesModifiedAfter => GetModifiedTimeLimit("restore-files-modified-after");

        /// <summary>
        /// Gets a value indicating if a modification time limit is given relative to now, such as 1W,
        /// so it moves with every run and a file can cross it without being changed
        /// </summary>
        public bool HasMovingModifiedTimeLimit
            => IsMovingTimeLimit("skip-files-modified-before") || IsMovingTimeLimit("skip-files-modified-after");

        /// <summary>
        /// Checks if a point in time depends on when it is read
        /// </summary>
        /// <param name="name">The name of the option</param>
        /// <returns><c>true</c> if the option is set to a time relative to now</returns>
        private bool IsMovingTimeLimit(string name)
        {
            var value = m_options.GetValueOrDefault(name);
            if (string.IsNullOrWhiteSpace(value))
                return false;

            // "now" is read as the current time, whatever the base time is
            if (string.Equals(value.Trim(), "now", StringComparison.OrdinalIgnoreCase))
                return true;

            // A date is the same from any base time, an interval or a number of seconds is not
            var start = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Local);
            return ParseTime(name, value, start, true) != ParseTime(name, value, start.AddDays(1), true);
        }

        /// <summary>
        /// Reads a point in time, where an interval such as 1W counts back from now
        /// </summary>
        /// <param name="name">The name of the option</param>
        /// <returns>The time in UTC, or <c>null</c> if the option is not set</returns>
        private DateTime? GetModifiedTimeLimit(string name)
        {
            var value = m_options.GetValueOrDefault(name);
            return string.IsNullOrWhiteSpace(value)
                ? null
                : ParseTime(name, value, DateTime.Now, true).ToUniversalTime();
        }

        /// <summary>
        /// A value indicating if orphan files are deleted automatically
        /// </summary>
        public bool AutoCleanup => GetBool("auto-cleanup");

        /// <summary>
        /// Gets a value indicating if a backup recreates a missing local database from the destination first
        /// </summary>
        public bool AutoRecreateMissingDb => GetBool("auto-recreate-missing-db");

        /// <summary>
        /// A value indicating if we are running in unittest mode
        /// </summary>
        public bool UnittestMode => GetBool("unittest-mode");


        /// <summary>
        /// Gets a list of files to add to the signature volumes
        /// </summary>
        public string? ControlFiles => m_options.GetValueOrDefault("control-files");

        /// <summary>
        /// A value indicating if file hash checks are skipped
        /// </summary>
        public bool SkipFileHashChecks => GetBool("skip-file-hash-checks");

        /// <summary>
        /// A value indicating if the manifest files are not read
        /// </summary>
        public bool DontReadManifests => GetBool("dont-read-manifests");

        /// <summary>
        /// Gets the backup that should be restored
        /// </summary>
        public DateTime Time
        {
            get
            {
                var value = m_options.GetValueOrDefault("time");
                return string.IsNullOrEmpty(value)
                    ? new DateTime(0, DateTimeKind.Utc)
                    : ParseTime("time", value, DateTime.Now, false);
            }
        }

        /// <summary>
        /// Gets the versions the restore or list operation is limited to
        /// </summary>
        public long[]? Version
        {
            get
            {
                m_options.TryGetValue("version", out var v);
                if (string.IsNullOrEmpty(v))
                    return null;

                var res = new List<long>();
                foreach (var n in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    // A single number is read as a range that starts and ends with it
                    var parts = n.Split('-');
                    if (parts.Length > 2 || !TryParseVersion(parts[0], out var first) || !TryParseVersion(parts[^1], out var last))
                        throw new UserInformationException(Strings.Options.InvalidVersionError(n, "version"), "InvalidVersion");

                    if (first > last)
                        (first, last) = (last, first);

                    // Each version is kept in memory, so a mistyped range must not fill it
                    if (last - first >= MAX_SELECTED_VERSIONS - res.Count)
                        throw new UserInformationException(Strings.Options.TooManyVersionsError(n, "version", MAX_SELECTED_VERSIONS), "TooManyVersions");

                    for (var i = first; i <= last; i++)
                        res.Add(i);
                }

                return res.ToArray();
            }
        }

        /// <summary>
        /// The most versions that can be selected with the version option
        /// </summary>
        private const int MAX_SELECTED_VERSIONS = 1_000_000;

        /// <summary>
        /// Reads the number of a version
        /// </summary>
        /// <param name="value">The text to read</param>
        /// <param name="version">The number of the version</param>
        /// <returns><c>true</c> if the text is the number of a version, <c>false</c> otherwise</returns>
        private static bool TryParseVersion(string value, out long version)
            => long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out version);

        /// <summary>
        /// A value indicating if all versions are listed
        /// </summary>
        public bool AllVersions => GetBool("all-versions");

        /// <summary>
        /// Gets the label to assign to the backup version, or null if no label is set
        /// </summary>
        public string? VersionName => GetString("version-name", null);

        /// <summary>
        /// A value indicating if only the largest common prefix is returned
        /// </summary>
        public bool ListPrefixOnly => GetBool("list-prefix-only");

        /// <summary>
        /// A value indicating if only folder contents are returned
        /// </summary>
        public bool ListFolderContents => GetBool("list-folder-contents");

        /// <summary>
        /// A value indicating if a list of files only has the files that are not at their path on this machine
        /// </summary>
        public bool ListMissingFromSource => GetBool("list-missing-from-source");

        /// <summary>
        /// A value indicating that only filesets are returned
        /// </summary>
        public bool ListSetsOnly => GetBool("list-sets-only");

        /// <summary>
        /// A value indicating if file time checks are skipped
        /// </summary>
        public bool DisableFiletimeCheck => GetBool("disable-filetime-check");

        /// <summary>
        /// The files that are scanned for changes even when their timestamp, size and metadata are unchanged
        /// </summary>
        public IFilter DisableFiletimeCheckFor
            => new FilterExpression(m_options.GetValueOrDefault("disable-filetime-check-for")?.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        /// <summary>
        /// A value indicating if only the file timestamp is checked (ignoring metadata and file size) when deciding to scan a file
        /// </summary>
        public bool CheckFiletimeOnly => GetBool("check-filetime-only");

        /// <summary>
        /// A value indicating if the metadata is read and compared for files whose timestamp and size are unchanged
        /// </summary>
        public bool AlwaysCheckMetadata => GetBool("always-check-metadata");

        /// <summary>
        /// A value indicating if USN numbers are used to get list of changed files
        /// </summary>
        //public bool DisableUSNDiffCheck { get { return GetBool("disable-usn-diff-check"); } }

        /// <summary>
        /// A value indicating if time tolerance is disabled
        /// </summary>
        public bool DisableTimeTolerance => GetBool("disable-time-tolerance");

        /// <summary>
        /// Gets a value indicating whether a temporary folder has been specified
        /// </summary>
        public bool HasTempDir => m_options.ContainsKey("tempdir") && !string.IsNullOrEmpty(m_options["tempdir"]);

        /// <summary>
        /// Gets the folder where temporary files are stored
        /// </summary>
        public string TempDir => GetString("tempdir", TempFolder.SystemTempPath);

        /// <summary>
        /// Gets a value indicating whether the user has forced the locale
        /// </summary>
        public bool HasForcedLocale => m_options.ContainsKey("force-locale");

        /// <summary>
        /// Gets the forced locale for the current user
        /// </summary>
        public CultureInfo ForcedLocale
        {
            get
            {
                if (!m_options.ContainsKey("force-locale"))
                    return CultureInfo.CurrentCulture;

                var localestring = m_options["force-locale"];
                if (string.IsNullOrWhiteSpace(localestring))
                    return CultureInfo.InvariantCulture;

                return new CultureInfo(localestring);
            }
        }

        /// <summary>
        /// A value indicating if missing folders should be created automatically
        /// </summary>
        public bool AutocreateFolders => !GetBool("disable-autocreate-folder");

        /// <summary>
        /// Gets the backup prefix
        /// </summary>
        public string Prefix => GetString("prefix", "duplicati");

        /// <summary>
        /// Gets the number of old backups to keep
        /// </summary>
        public int KeepVersions => Math.Max(MIN_KEEP_VERSIONS, GetInt("keep-versions", DEFAULT_KEEP_VERSIONS));

        /// <summary>
        /// Gets a value indicating if the versions with a label are kept by the options that remove old versions
        /// </summary>
        public bool KeepVersionsWithLabel => GetBool("keep-versions-with-label");

        /// <summary>
        /// Gets the largest space the backup should take at the destination, or zero for no limit
        /// </summary>
        public long KeepSize
        {
            get
            {
                var value = m_options.GetValueOrDefault("keep-size");
                return string.IsNullOrEmpty(value) ? 0 : Math.Max(0, ParseSize("keep-size", value, "mb"));
            }
        }

        /// <summary>
        /// Gets the timelimit for removal
        /// </summary>
        public DateTime KeepTime
        {
            get
            {
                m_options.TryGetValue("keep-time", out var v);

                if (string.IsNullOrEmpty(v))
                    return new DateTime(0);

                var tolerance =
                    this.DisableTimeTolerance ?
                    TimeSpan.FromSeconds(0) :
                    TimeSpan.FromSeconds(Math.Min(ParseDuration("keep-time", v).TotalSeconds / 100, 60.0 * 60.0));

                return ParseTime("keep-time", v, DateTime.Now, true) - tolerance;
            }
        }

        /// <summary>
        /// Gets the configured object lock duration for uploaded files, if specified
        /// </summary>
        public TimeSpan? RemoteFileLockDuration
        {
            get
            {
                m_options.TryGetValue("remote-file-lock-duration", out var value);

                if (string.IsNullOrWhiteSpace(value))
                    return null;

                return ParseDuration("remote-file-lock-duration", value);
            }
        }

        /// <summary>
        /// Gets the minimum number of full versions the retention policy must leave; 0 disables the minimum
        /// </summary>
        public int RetentionPolicyMinimumVersions => Math.Max(MIN_RETENTION_POLICY_MINIMUM_VERSIONS, GetInt("retention-policy-minimum-versions", 0));

        /// <summary>
        /// Gets a value indicating if the retention policy deletes the partial backups that have a full backup before and after them
        /// </summary>
        public bool RetentionPolicyDeletePartials => GetBool("retention-policy-delete-partials");

        /// <summary>
        /// Gets the time frames and intervals for the retention policy
        /// </summary>
        public List<RetentionPolicyValue> RetentionPolicy
        {
            get
            {
                m_options.TryGetValue("retention-policy", out var v);
                return ParseRetentionPolicy(v);
            }
        }

        /// <summary>
        /// Parses a retention policy value, such as "7D:1D,4W:1W", into its timeframe-interval-pairs
        /// </summary>
        /// <param name="value">The value of the retention-policy option</param>
        /// <returns>The pairs, or an empty list when there is no value</returns>
        public static List<RetentionPolicyValue> ParseRetentionPolicy(string? value)
        {
            var retentionPolicyConfig = new List<RetentionPolicyValue>();
            if (string.IsNullOrEmpty(value))
                return retentionPolicyConfig;

            var periodIntervalStrings = value.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var periodIntervalString in periodIntervalStrings)
                retentionPolicyConfig.Add(RetentionPolicyValue.CreateFromString(periodIntervalString));

            return retentionPolicyConfig;
        }

        /// <summary>
        /// Characters in a <c>backup-id</c> or <c>machine-id</c> that are known to cause trouble downstream.
        /// The ids are joined with underscores and commas by the console and split on semicolons in option
        /// lists; they are quoted in reports, templates and command lines; they are used as path segments and
        /// query values in the console's URLs; and they are placed in templates that give percent signs,
        /// braces and brackets a meaning. Whitespace and control characters are checked separately.
        /// </summary>
        public static readonly IReadOnlySet<char> ProblematicIdentifierCharacters = new HashSet<char>
        {
            // Separators
            '_', ',', ';', ':', '|',
            // Quoting and wildcards
            '\'', '"', '`', '*', '?',
            // Addressing and URLs
            '@', '/', '\\', '#', '%', '&', '+', '=',
            // Template and markup delimiters
            '<', '>', '{', '}', '[', ']', '^', '~', '$', '!'
        };

        /// <summary>
        /// Whether a character in an identifier option is known to cause trouble
        /// </summary>
        public static bool IsProblematicIdentifierCharacter(char c)
            => ProblematicIdentifierCharacters.Contains(c) || char.IsWhiteSpace(c) || char.IsControl(c);

        /// <summary>
        /// Finds the characters in an identifier option that are known to cause trouble
        /// </summary>
        /// <param name="value">The identifier value</param>
        /// <returns>The distinct problematic characters, in the order they appear; empty if the value is fine</returns>
        public static IReadOnlyList<char> GetProblematicIdentifierCharacters(string? value)
            => string.IsNullOrEmpty(value)
                ? []
                : value.Where(IsProblematicIdentifierCharacter).Distinct().ToList();

        /// <summary>
        /// Describes a problematic character for a message, naming the ones that cannot be seen
        /// </summary>
        public static string DescribeIdentifierCharacter(char c)
            => c switch
            {
                ' ' => "space",
                '\t' => "tab",
                _ when char.IsWhiteSpace(c) || char.IsControl(c) => $"U+{(int)c:X4}",
                _ => $"'{c}'"
            };

        /// <summary>
        /// Checks that no interval of a retention policy is bigger than the timeframe it is in
        /// </summary>
        /// <param name="retentionPolicy">The parsed retention policy</param>
        public static void ValidateRetentionPolicy(IEnumerable<RetentionPolicyValue> retentionPolicy)
        {
            foreach (var configEntry in retentionPolicy)
            {
                if (!configEntry.IsKeepAllVersions() && !configEntry.IsUnlimtedTimeframe() &&
                    configEntry.Interval >= configEntry.Timeframe)
                {
                    throw new UserInformationException("An interval cannot be bigger than the timeframe it is in", "IntervalCannotBeBiggerThanTimeFrame");
                }
            }
        }

        /// <summary>
        /// Gets the encryption passphrase
        /// </summary>
        public string? Passphrase => GetString("passphrase", null);

        /// <summary>
        /// Gets the new encryption passphrase
        /// </summary>
        public string? NewPassphrase => GetString("new-passphrase", null);

        /// <summary>
        /// A value indicating if backups are not encrypted
        /// </summary>
        public bool NoEncryption => GetBool("no-encryption");

        /// <summary>
        /// Gets the module used for encryption
        /// </summary>
        public string? EncryptionModule => NoEncryption ? null : DynamicLoader.EncryptionLoader.GetCanonicalKey(GetString("encryption-module", "aes"));

        /// <summary>
        /// Gets the module used for compression
        /// </summary>
        public string CompressionModule => DynamicLoader.CompressionLoader.GetCanonicalKey(GetString("compression-module", "zip"));

        /// <summary>
        /// Gets the module used for parity, or null if parity is disabled.
        /// Parity is opt-in: it is disabled unless a parity module is explicitly selected.
        /// </summary>
        public string? ParityModule
        {
            get
            {
                var module = GetString("parity-module", "");
                return string.IsNullOrEmpty(module) ? null : DynamicLoader.ParityLoader.GetCanonicalKey(module);
            }
        }

        /// <summary>
        /// Gets the number of time to retry transmission if it fails
        /// </summary>
        public int NumberOfRetries => Math.Max(MIN_NUMBER_OF_RETRIES, GetInt("number-of-retries", DEFAULT_NUMBER_OF_RETRIES));

        /// <summary>
        /// A value indicating if system is allowed to enter sleep power states during backup/restore
        /// </summary>
        public bool AllowSleep => GetBool("allow-sleep");

        /// <summary>
        /// A value indicating if system should use the low-priority IO during backup/restore
        /// </summary>
        public bool UseBackgroundIOPriority => GetBool("use-background-io-priority");

        /// <summary>
        /// A value indicating if use of the streaming interface is disallowed
        /// </summary>
        public bool DisableStreamingTransfers => GetBool("disable-streaming-transfers");

        /// <summary>
        /// The maximum time to allow inactivity before a connection is closed.
        /// Returns <c>Timeout.Infinite</c> if disabled.
        /// </summary>
        public int ReadWriteTimeout
        {
            get
            {
                var ts = GetDuration("read-write-timeout", DEFAULT_READ_WRITE_TIMEOUT);
                return ts.Ticks <= 0 ? Timeout.Infinite : (int)ts.TotalMilliseconds;
            }
        }

        /// <summary>
        /// Gets the delay period to retry uploads
        /// </summary>
        public TimeSpan RetryDelay => GetDuration("retry-delay", DEFAULT_RETRY_DELAY);

        /// <summary>
        /// Gets whether exponential backoff is enabled
        /// </summary>
        public bool RetryWithExponentialBackoff => GetBool("retry-with-exponential-backoff");

        /// <summary>
        /// Gets the max upload speed in bytes pr. second
        /// </summary>
        public long MaxUploadPrSecond
        {
            get
            {
                lock (m_lock)
                    return GetSize("throttle-upload", "kb", "0b");
            }
            set
            {
                lock (m_lock)
                    m_options["throttle-upload"] = value <= 0 ? "" : $"{value}b";
            }
        }

        /// <summary>
        /// Gets the number of bytes a backup may upload before it stops after the current file, or zero for no limit
        /// </summary>
        public long MaxUploadPerRun
        {
            get
            {
                var value = m_options.GetValueOrDefault("max-upload-per-run");
                return string.IsNullOrWhiteSpace(value) ? 0 : Math.Max(0, ParseSize("max-upload-per-run", value, "mb"));
            }
        }

        /// <summary>
        /// Gets how long a backup may run before it stops after the current file, or <see cref="TimeSpan.Zero"/> for no limit
        /// </summary>
        public TimeSpan MaxBackupRuntime
        {
            get
            {
                var value = GetDuration("max-backup-runtime", "0");
                return value < TimeSpan.Zero ? TimeSpan.Zero : value;
            }
        }

        /// <summary>
        /// Gets or sets the max download speed in bytes pr. second
        /// </summary>
        public long MaxDownloadPrSecond
        {
            get
            {
                lock (m_lock)
                    return GetSize("throttle-download", "kb", "0b");
            }
            set
            {
                lock (m_lock)
                    m_options["throttle-download"] = value <= 0 ? "" : $"{value}b";
            }
        }

        /// <summary>
        /// The upload limits for times of the day, as written in the option
        /// </summary>
        public string? ThrottleUploadSchedule => m_options.GetValueOrDefault("throttle-upload-schedule");

        /// <summary>
        /// The download limits for times of the day, as written in the option
        /// </summary>
        public string? ThrottleDownloadSchedule => m_options.GetValueOrDefault("throttle-download-schedule");

        /// <summary>
        /// The upload limits for networks, as written in the option
        /// </summary>
        public string? ThrottleUploadNetworks => m_options.GetValueOrDefault("throttle-upload-networks");

        /// <summary>
        /// The download limits for networks, as written in the option
        /// </summary>
        public string? ThrottleDownloadNetworks => m_options.GetValueOrDefault("throttle-download-networks");

        /// <summary>
        /// A value indicating if the throttling is disabled
        /// </summary>
        public bool DisableThrottle => GetBool("throttle-disabled");

        /// <summary>
        /// The backends where the throttling is disabled
        /// </summary>
        public HashSet<string> ThrottleDisabledBackends
            => GetString("throttle-disabled-backends", DEFAULT_THROTTLE_DISABLED_BACKENDS)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();

        /// <summary>
        /// A value indicating if the last fileset is allowed to be removed
        /// </summary>
        public bool AllowFullRemoval => GetBool("allow-full-removal");

        /// <summary>
        /// A value indicating if debug output is enabled
        /// </summary>
        public bool DebugOutput => GetBool("debug-output");

        /// <summary>
        /// A value indicating if unchanged backups are uploaded
        /// </summary>
        public bool UploadUnchangedBackups => GetBool("upload-unchanged-backups");

        /// <summary>
        /// Gets a list of modules that should be loaded
        /// </summary>
        public string[] EnableModules
            => m_options.GetValueOrDefault("enable-module")?.ToLower(CultureInfo.InvariantCulture).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        /// <summary>
        /// Gets a list of modules that should not be loaded
        /// </summary>
        public string[] DisableModules
            => m_options.GetValueOrDefault("disable-module")?.ToLower(CultureInfo.InvariantCulture).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        /// <summary>
        /// Gets the snapshot strategy to use
        /// </summary>
        public OptimizationStrategy SnapShotStrategy => GetEnum("snapshot-policy", DEFAULT_SNAPSHOT_POLICY);

        /// <summary>
        /// Gets the snapshot strategy to use
        /// </summary>
        [SupportedOSPlatform("windows")]
        public WindowsSnapshotProvider SnapShotProvider
            => GetEnum("snapshot-provider", WindowsSnapshot.DEFAULT_WINDOWS_SNAPSHOT_PROVIDER);

        /// <summary>
        /// Gets the BackupRead strategy to use
        /// </summary>
        public OptimizationStrategy BackupReadStrategy => GetEnum("backupread-policy", DEFAULT_BACKUPREAD_POLICY);

        /// <summary>
        /// Gets a flag indicating if advisory locking should be ignored
        /// </summary>
        public bool IgnoreAdvisoryLocking => GetBool("ignore-advisory-locking");

        /// <summary>
        /// Gets the symlink strategy to use
        /// </summary>
        public SymlinkStrategy SymlinkPolicy
            => GetEnum("symlink-policy", SymlinkStrategy.Store);

        /// <summary>
        /// Gets the hardlink strategy to use
        /// </summary>
        public HardlinkStrategy HardlinkPolicy
            => GetEnum("hardlink-policy", HardlinkStrategy.All);

        /// <summary>
        /// Gets the update sequence number (USN) strategy to use
        /// </summary>
        public OptimizationStrategy UsnStrategy
            => GetEnum("usn-policy", OptimizationStrategy.Off);

        /// <summary>
        /// Gets the number of concurrent volume uploads allowed. Zero for unlimited.
        /// </summary>
        public int AsynchronousConcurrentUploadLimit
            => GetInt("asynchronous-upload-limit", GetInt("asynchronous-concurrent-upload-limit", DEFAULT_ASYNCHRONOUS_UPLOAD_LIMIT));

        /// <summary>
        /// Gets the number of concurrent volume uploads allowed to the given destination. A local folder
        /// is often an external hard disk, which is slow when several volumes are written to it at once,
        /// so it gets one upload at a time unless a limit is given (#4808).
        /// </summary>
        /// <param name="backendUrl">The URL of the destination</param>
        /// <returns>The number of concurrent uploads</returns>
        public int GetAsynchronousConcurrentUploadLimit(string backendUrl)
        {
            if (m_options.ContainsKey("asynchronous-upload-limit") || m_options.ContainsKey("asynchronous-concurrent-upload-limit"))
                return AsynchronousConcurrentUploadLimit;

            string? scheme = null;
            try
            {
                scheme = new Library.Utility.RelaxedUri(backendUrl).Scheme;
            }
            catch
            {
                // An invalid URL is reported when the backend is loaded
            }

            return string.Equals(scheme, "file", StringComparison.OrdinalIgnoreCase)
                ? DEFAULT_LOCAL_ASYNCHRONOUS_UPLOAD_LIMIT
                : DEFAULT_ASYNCHRONOUS_UPLOAD_LIMIT;
        }

        /// <summary>
        /// Gets the temporary folder to use for asynchronous transfers
        /// </summary>
        public string AsynchronousUploadFolder => GetString("asynchronous-upload-folder", TempDir);

        /// <summary>
        /// Gets the logfile filename
        /// </summary>
        public string? Logfile => m_options.GetValueOrDefault("log-file");

        /// <summary>
        /// Gets the log-file detail level
        /// </summary>
        public Duplicati.Library.Logging.LogMessageType LogFileLoglevel
        {
            get
            {
                if (!m_options.TryGetValue("log-file-log-level", out var value))
                    value = null;

                if (string.IsNullOrWhiteSpace(value))
                    if (!m_options.TryGetValue("log-level", out value))
                        value = null;

                foreach (string s in Enum.GetNames(typeof(Duplicati.Library.Logging.LogMessageType)))
                    if (s.Equals(value, StringComparison.OrdinalIgnoreCase))
                        return (Duplicati.Library.Logging.LogMessageType)Enum.Parse(typeof(Duplicati.Library.Logging.LogMessageType), s);

                if (Dryrun)
                    return Duplicati.Library.Logging.LogMessageType.DryRun;
                else
                    return Duplicati.Library.Logging.LogMessageType.Warning;
            }
        }

        /// <summary>
        /// Gets the filter used to suppress warning messages.
        /// </summary>
        public HashSet<string>? SuppressWarningsFilter
            => m_options.GetValueOrDefault("suppress-warnings")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)?.ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A value indicating if HTTP requests should be logged
        /// </summary>
        public bool LogHttpRequests => GetBool("log-http-requests");

        /// <summary>
        /// Gets the number of bytes of socket data to include in logs, -1 disables logging
        /// </summary>
        public int LogSocketData => GetInt("log-socket-data", -1);

        /// <summary>
        /// Gets the filter used for log-file messages.
        /// </summary>
        /// <value>The log file filter.</value>
        public IFilter? LogFileLogFilter
            => FilterExpression.Combine(
                new FilterExpression(m_options.GetValueOrDefault("log-file-log-ignore")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)?.Select(x => $"*-{x}"), false, Library.Utility.Utility.IsFSCaseSensitive),
                FilterExpression.ParseLogFilter(m_options.GetValueOrDefault("log-file-log-filter"))
            );

        /// <summary>
        /// Gets the filter used for console messages.
        /// </summary>
        /// <value>The log file filter.</value>
        public IFilter? ConsoleLogFilter
            => FilterExpression.Combine(
                new FilterExpression(m_options.GetValueOrDefault("console-log-ignore")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)?.Select(x => $"*-{x}"), false, Library.Utility.Utility.IsFSCaseSensitive),
                FilterExpression.ParseLogFilter(m_options.GetValueOrDefault("console-log-filter"))
            );

        /// <summary>
        /// Gets the console log detail level
        /// </summary>
        public Duplicati.Library.Logging.LogMessageType ConsoleLoglevel
        {
            get
            {
                if (!m_options.TryGetValue("console-log-level", out var value))
                    value = null;

                if (string.IsNullOrWhiteSpace(value))
                    if (!m_options.TryGetValue("log-level", out value))
                        value = null;

                foreach (string s in Enum.GetNames(typeof(Duplicati.Library.Logging.LogMessageType)))
                    if (s.Equals(value, StringComparison.OrdinalIgnoreCase))
                        return (Duplicati.Library.Logging.LogMessageType)Enum.Parse(typeof(Duplicati.Library.Logging.LogMessageType), s);

                if (Dryrun)
                    return Duplicati.Library.Logging.LogMessageType.DryRun;
                else
                    return Duplicati.Library.Logging.LogMessageType.Warning;
            }
        }

        /// <summary>
        /// A value indicating if all database queries should be logged
        /// </summary>
        public bool ProfileAllDatabaseQueries => GetBool("profile-all-database-queries");

        /// <summary>
        /// Gets the threshold for a database query to be considered slow
        /// </summary>
        public TimeSpan SlowQueryThreshold => GetDuration("long-database-query-threshold", DEFAULT_LONG_DATABASE_QUERY_THRESHOLD);

        /// <summary>
        /// A value indicating if metadata content should be stored in the database
        /// </summary>
        public bool StoreMetadataContentInDatabase => GetBool("store-metadata-content-in-database");

        /// <summary>
        /// The name of the option that sets the case-sensitivity of filters
        /// </summary>
        public const string FILTER_CASE_SENSITIVITY_OPTION = "filter-case-sensitivity";

        /// <summary>
        /// Gets the case-sensitivity setting for filters
        /// </summary>
        public FilterCaseSensitivityMode FilterCaseSensitivity
            => m_options.TryGetValue(FILTER_CASE_SENSITIVITY_OPTION, out var value) && Enum.TryParse<FilterCaseSensitivityMode>(value, true, out var mode)
                ? mode
                : FilterCaseSensitivityMode.Default;

        /// <summary>
        /// Gets a value indicating if filters tell paths apart by their casing.
        /// Unless the option is set, this follows the case-sensitivity of the client filesystem.
        /// </summary>
        public bool FilterCaseSensitive
            => FilterCaseSensitivity switch
            {
                FilterCaseSensitivityMode.Sensitive => true,
                FilterCaseSensitivityMode.Insensitive => false,
                _ => Library.Utility.Utility.IsFSCaseSensitive
            };

        /// <summary>
        /// Gets the attribute filter used to exclude files and folders.
        /// </summary>
        public System.IO.FileAttributes FileAttributeFilter
        {
            get
            {
                var result = Common.IO.ExtendedFileAttributes.Parse(m_options.GetValueOrDefault("exclude-files-attributes"));
                var excludeNonLocalFiles = GetBool("exclude-non-local-files");
                if (excludeNonLocalFiles)
                    result |= Common.IO.ExtendedFileAttributes.NonLocalAttributes;
                return result;
            }
        }

        /// <summary>
        /// A value indicating if server uploads are verified by listing the folder contents
        /// </summary>
        public bool ListVerifyUploads => GetBool("list-verify-uploads");

        /// <summary>
        /// A value indicating if connections cannot be re-used
        /// </summary>
        public bool NoConnectionReuse => GetBool("no-connection-reuse");

        /// <summary>
        /// A value indicating if the returned value should not be truncated
        /// </summary>
        public bool FullResult => GetBool("full-result");

        /// <summary>
        /// A value indicating restored files overwrite existing ones
        /// </summary>
        public bool Overwrite => GetBool("overwrite");

        /// <summary>
        /// A value indicating that a restore leaves the files that already exist in the target as they are
        /// </summary>
        public bool SkipExistingFiles => GetBool("skip-existing-files");

        /// <summary>
        /// Gets the total size in bytes that the backup should use, returns -1 if there is no upper limit
        /// </summary>
        public long QuotaSize
        {
            get
            {
                var value = m_options.GetValueOrDefault("quota-size");
                return string.IsNullOrEmpty(value) ? -1 : ParseSize("quota-size", value, "mb");
            }
        }

        /// <summary>
        /// Gets the threshold at which a quota warning should be generated.
        /// </summary>
        /// <remarks>
        /// This is treated as a percentage, where a warning is given when the amount of free space is less than this percentage of the backup size.
        /// </remarks>
        public int QuotaWarningThreshold
            => GetInt("quota-warning-threshold", DEFAULT_QUOTA_WARNING_THRESHOLD);

        /// <summary>
        /// Gets the percentage of the files in the previous complete version that can be changed or deleted
        /// before a backup gives a warning, or 0 for no warning
        /// </summary>
        /// <exception cref="UserInformationException">The value is not a percentage</exception>
        public int ChangedFilesWarningThreshold
        {
            get
            {
                var value = GetInt("changed-files-warning-threshold", DEFAULT_CHANGED_FILES_WARNING_THRESHOLD);
                if (value < 0 || value > 100)
                    throw new UserInformationException(Strings.Options.ChangedFilesWarningThresholdInvalid("changed-files-warning-threshold", value), "InvalidChangedFilesWarningThreshold");
                return value;
            }
        }

        /// <summary>
        /// Gets a flag indicating that backup quota reported by the backend should be ignored
        /// </summary>
        /// This is necessary because in some cases the backend might report a wrong quota (especially with some Linux mounts).
        public bool QuotaDisable => GetBool("quota-disable");

        /// <summary>
        /// Gets the soft delete prefix
        /// </summary>
        public string? SoftDeletePrefix => GetString("soft-delete-prefix", null);

        /// <summary>
        /// Gets a flag indicating if the backend rename operation should be avoided
        /// </summary>
        public bool PreventBackendRename => GetBool("prevent-backend-rename");

        /// <summary>
        /// Gets a flag indicating if a file that fails to delete should be truncated and the delete retried
        /// </summary>
        public bool TruncateBeforeDelete => GetBool("truncate-before-delete");

        /// <summary>
        /// Gets the display name of the backup
        /// </summary>
        public string BackupName
        {
            get => GetString("backup-name", DefaultBackupName);
            set => m_options["backup-name"] = value;
        }

        /// <summary>
        /// Gets the path to the database
        /// </summary>
        public string? Dbpath
        {
            get => m_options.GetValueOrDefault("dbpath", null);
            set => m_options["dbpath"] = value;
        }

        /// <summary>
        /// Gets a value indicating whether a blocksize has been specified
        /// </summary>
        public bool HasBlocksize => !string.IsNullOrEmpty(m_options.GetValueOrDefault("blocksize"));

        /// <summary>
        /// Gets the size of file-blocks
        /// </summary>
        public int Blocksize
        {
            get
            {
                var blocksize = GetSize("blocksize", "kb", DEFAULT_BLOCKSIZE);
                if (blocksize > int.MaxValue || blocksize < 1024)
                    throw new UserInformationException(Strings.Options.BlocksizeOutOfRangeError(1024, int.MaxValue), "InvalidOptionValue");

                return (int)blocksize;
            }
        }

        /// <summary>
        /// Cache for the block hash size value, to avoid creating new hash instances just to get the size
        /// </summary>
        private KeyValuePair<string, int> m_cachedBlockHashSize;

        /// <summary>
        /// Gets the size of the blockhash in bytes.
        /// </summary>
        /// <value>The size of the blockhash.</value>
        public int BlockhashSize
        {
            get
            {
                if (m_cachedBlockHashSize.Key != BlockHashAlgorithm)
                    m_cachedBlockHashSize = new KeyValuePair<string, int>(BlockHashAlgorithm, HashFactory.HashSizeBytes(BlockHashAlgorithm));

                return m_cachedBlockHashSize.Value;
            }
        }

        /// <summary>
        /// Gets a flag indicating if metadata for files and folders should be ignored
        /// </summary>
        public bool SkipMetadata => GetBool("skip-metadata");

        /// <summary>
        /// Gets a flag indicating if empty folders should be ignored
        /// </summary>
        public bool ExcludeEmptyFolders => GetBool("exclude-empty-folders");

        /// <summary>
        /// Gets a flag indicating if folders where another file system is mounted should be left out
        /// </summary>
        public bool OneFileSystem => GetBool("one-file-system");

        /// <summary>
        /// Gets a flag indicating if the folders where the Linux kernel shows its state as files are backed up
        /// </summary>
        public bool IncludeKernelFileSystems => GetBool("include-kernel-file-systems");

        /// <summary>
        /// Gets a flag indicating if backup exclusion extended attributes should be ignored
        /// </summary>
        public bool DisableBackupExclusionXattr =>
            OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()
                ? GetBool("disable-backup-exclusion-xattr")
                : true; // Windows does not support xattrs, so disable looking for them

        /// <summary>
        /// Gets a flag indicating if during restores metadata should be applied to the symlink target.
        /// Setting this to true can result in errors if the target no longer exists.
        /// </summary>
        public bool RestoreSymlinkMetadata => GetBool("restore-symlink-metadata");

        /// <summary>
        /// Gets a flag indicating if permissions should be restored
        /// </summary>
        public bool RestorePermissions => GetBool("restore-permissions");

        /// <summary>
        /// Gets a flag indicating if restored items (e.g. Hyper-V virtual machines) are registered with their application after the restore
        /// </summary>
        public bool RegisterRestoredItems => GetBool("register-restored-items");


        /// <summary>
        /// Gets a flag indicating if file hashes are checked after a restore
        /// </summary>
        public bool PerformRestoredFileVerification => !GetBool("skip-restore-verification");

        /// <summary>
        /// Gets a flag indicating if synthetic filelist generation is disabled
        /// </summary>
        public bool DisableSyntheticFilelist => GetBool("disable-synthetic-filelist");

        /// <summary>
        /// Gets the compact threshold
        /// </summary>
        public long Threshold => GetLong("threshold", DEFAULT_THRESHOLD);

        /// <summary>
        /// Gets the size of small volumes
        /// </summary>
        public long SmallFileSize => GetSize("small-file-size", "mb", $"{this.VolumeSize / 5}b");

        /// <summary>
        /// Gets the maximum number of small volumes
        /// </summary>
        public long SmallFileMaxCount => GetLong("small-file-max-count", DEFAULT_SMALL_FILE_MAX_COUNT);

        /// <summary>
        /// List of files to check for changes
        /// </summary>
        public string[]? ChangedFilelist => m_options.GetValueOrDefault("changed-files")?.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>
        /// List of files to mark as deleted
        /// </summary>
        public string[]? DeletedFilelist => m_options.GetValueOrDefault("deleted-files")?.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>
        /// Explains why these options make a change list unusable, or returns null. The server
        /// asks this before it starts a file watcher, and the engine before it uses a list.
        /// </summary>
        /// <returns>The reason, or null</returns>
        public string? GetChangeListUnsupportedReason()
        {
            // The emitted entries are not in tree order, so empty folders cannot be told apart
            if (ExcludeEmptyFolders)
                return "empty folders are excluded";
            // Removing one hard link changes whether another is backed up, which the list does not name
            if (HardlinkPolicy != HardlinkStrategy.All)
                return "the hardlink policy is not \"all\"";
            // A list names paths, but a followed symlink brings in a tree the list does not cover
            if (SymlinkPolicy == SymlinkStrategy.Follow)
                return "symlinks are followed";
            // Alternate data streams are stored as entries of their own, which the list does not name
            if (EnableAdsBackup)
                return "alternate data streams are backed up";
            // The change journal decides what is copied from the previous fileset itself
            if (UsnStrategy != OptimizationStrategy.Off)
                return "the USN change journal is in use";
            return null;
        }

        /// <summary>
        /// Gets the path to a file listing the paths that changed since the previous backup, or null if not set
        /// </summary>
        public string? ChangedFilesList
        {
            get
            {
                var value = m_options.GetValueOrDefault("changed-files-list");
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        /// <summary>
        /// List of filenames that are used to exclude a folder
        /// </summary>
        public string[]? IgnoreFilenames
        {
            get
            {
                if (!m_options.TryGetValue("ignore-filenames", out var v))
                    v = "CACHEDIR.TAG";
                if (string.IsNullOrEmpty(v))
                    return null;

                return v.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            }
        }

        /// <summary>
        /// The name of the file that holds exclusion rules for the folder it is in, or null if such files are not read
        /// </summary>
        public string? ExclusionFileName
        {
            get
            {
                if (!m_options.TryGetValue("exclusion-file-name", out var v))
                    v = DEFAULT_EXCLUSION_FILE_NAME;
                return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            }
        }
        /// <summary>
        /// Alternate restore path
        /// </summary>
        public string? Restorepath => m_options.GetValueOrDefault("restore-path");

        /// <summary>
        /// Gets the <c>--restore-all-files</c> mode controlling multi-version restore behavior.
        /// When set to <see cref="RestoreAllFilesMode.True"/> or <see cref="RestoreAllFilesMode.Unique"/>,
        /// every targeted version is restored into its own timestamp-named subfolder below
        /// <see cref="Restorepath"/>. <see cref="RestoreAllFilesMode.False"/> performs a normal
        /// single-version restore.
        /// </summary>
        public RestoreAllFilesMode RestoreAllFiles => GetEnum("restore-all-files", RestoreAllFilesMode.False);

        /// <summary>
        /// Gets the index file usage method
        /// </summary>
        public IndexFileStrategy IndexfilePolicy => GetEnum("index-file-policy", IndexFileStrategy.Full);

        /// <summary>
        /// Gets a flag indicating if the check for files on the remote storage should be omitted
        /// </summary>
        public bool NoBackendverification => GetBool("no-backend-verification");

        /// <summary>
        /// Gets a value indicating whether remote filenames should be matched case-insensitively.
        /// </summary>
        public bool CaseInsensitiveRemote => GetBool("case-insensitive-remote");

        /// <summary>
        /// Gets the percentage of samples to test during a backup operation
        /// </summary>
        public decimal BackupTestPercentage
        {
            get
            {
                m_options.TryGetValue("backup-test-percentage", out var s);
                if (string.IsNullOrEmpty(s))
                    return 0.1m;

                decimal percentage;
                try
                {
                    percentage = decimal.Parse(s, CultureInfo.InvariantCulture);
                }
                catch (Exception ex)
                {
                    throw new UserInformationException(Strings.Options.InvalidPercentageError(s, "backup-test-percentage"), "InvalidOptionValue", ex);
                }

                if ((percentage < MIN_BACKUP_TEST_PERCENTAGE) || (percentage > MAX_BACKUP_TEST_PERCENTAGE))
                {
                    throw new UserInformationException(Strings.Options.InvalidPercentageError(s, "backup-test-percentage"), "InvalidOptionValue");
                }

                return percentage;
            }
        }

        /// <summary>
        /// Whether SQLite should keep the temporary tables of a backup on disk.
        /// </summary>
        public bool BackupTempTablesOnDisk => GetBool("backup-temp-tables-on-disk");

        /// <summary>
        /// Gets the number of samples to test during a backup operation
        /// </summary>
        public long BackupTestSampleCount => Math.Max(MIN_BACKUP_TEST_SAMPLES, GetLong("backup-test-samples", DEFAULT_BACKUP_TEST_SAMPLES));

        /// <summary>
        /// Gets a flag indicating if compacting should not be done automatically
        /// </summary>
        public bool NoAutoCompact => GetBool("no-auto-compact");

        /// <summary>
        /// Gets the minimum time that must elapse after last compaction before running next automatic compaction
        /// </summary>
        public TimeSpan AutoCompactInterval => GetDuration("auto-compact-interval", "0s");

        /// <summary>
        /// Gets a flag indicating if missing source elements should be ignored
        /// </summary>
        public bool AllowMissingSource => GetBool("allow-missing-source");
        /// <summary>
        /// Gets a flag indicating if missing source elements should cause backups to fail
        /// </summary>
        public bool AbortIfSourceMissing => GetBool("abort-if-source-missing");
        /// <summary>
        /// Gets a flag indicating if empty source elements should cause backups to fail
        /// </summary>
        public bool PreventEmptySource => GetBool("prevent-empty-source");

        /// <summary>
        /// Gets a flag indicating if the files of a missing source are kept as they were in the previous version
        /// </summary>
        public bool KeepMissingSources => GetBool("keep-missing-sources");

        /// <summary>
        /// Gets a value indicating if a verification file should be uploaded after changing the remote store
        /// </summary>
        public bool UploadVerificationFile => GetBool("upload-verification-file");

        /// <summary>
        /// Gets a value indicating if a passphrase change is allowed
        /// </summary>
        public bool AllowPassphraseChange => GetBool("allow-passphrase-change");

        /// <summary>
        /// Gets a value indicating if unencrypted remote volumes are accepted when the backup uses encryption
        /// </summary>
        public bool AllowUnencryptedVolumes => GetBool("allow-unencrypted-volumes");

        /// <summary>
        /// Gets a flag indicating if the current operation should merely output the changes
        /// </summary>
        public bool Dryrun => GetBool("dry-run") || GetBool("dryrun");

        /// <summary>
        /// Gets a value indicating if the remote verification is deep
        /// </summary>
        public RemoteTestStrategy FullRemoteVerification => GetEnum("full-remote-verification", RemoteTestStrategy.True);

        /// <summary>
        /// Gets a value indicating if defective index files should be replaced
        /// </summary>
        public bool ReplaceFaultyIndexFiles => !GetBool("dont-replace-faulty-index-files");

        /// <summary>
        /// The block hash algorithm to use
        /// </summary>
        public string BlockHashAlgorithm => GetString("block-hash-algorithm", DEFAULT_BLOCK_HASH_ALGORITHM);

        /// <summary>
        /// The file hash algorithm to use
        /// </summary>
        public string FileHashAlgorithm => GetString("file-hash-algorithm", DEFAULT_FILE_HASH_ALGORITHM);

        /// <summary>
        /// Gets a value indicating whether local blocks usage should be used for restore.
        /// </summary>
        /// <value><c>true</c> if local blocks are used for restore; otherwise, <c>false</c>.</value>
        public bool UseLocalBlocks => GetBool("restore-with-local-blocks");

        /// <summary>
        /// Gets a flag indicating if the local database should not be used
        /// </summary>
        /// <value><c>true</c> if no local db is used; otherwise, <c>false</c>.</value>
        public bool NoLocalDb => GetBool("no-local-db");

        /// <summary>
        /// Gets a flag indicating if the restored file paths should keep their full folder structure instead of being compressed to the shortest common path
        /// </summary>
        /// <value><c>true</c> if restore paths are not compressed; otherwise, <c>false</c>.</value>
        public bool DontCompressRestorePaths => GetBool("dont-compress-restore-paths");

        /// <summary>
        /// Gets a value indicating whether to allow restore outside target directory.
        /// </summary>
        public bool AllowRestoreOutsideTargetDirectory => GetBool("allow-restore-outside-target-directory");

        /// <summary>
        /// Gets a value indicating whether a restore to the original location writes through a symbolic
        /// link that is in the place of something the backup has as a folder or a file.
        /// </summary>
        public bool AllowRestoreThroughSymlinks => GetBool("allow-restore-through-symlinks");

        /// <summary>
        /// Gets a flag indicating if block hashes are checked before being applied
        /// </summary>
        /// <value><c>true</c> if block hashes are checked; otherwise, <c>false</c>.</value>
        public bool FullBlockVerification => GetBool("full-block-verification");

        /// <summary>
        /// Gets a flag indicating if the repair process will only restore paths
        /// </summary>
        /// <value><c>true</c> if only paths are restored; otherwise, <c>false</c>.</value>
        public bool RepairOnlyPaths => GetBool("repair-only-paths");

        /// <summary>
        /// Gets a flag indicating if the repair process will ignore outdated database
        /// </summary>
        /// <value><c>true</c> if repair process will ignore outdated database; otherwise, <c>false</c>.</value>
        public bool RepairIgnoreOutdatedDatabase => GetBool("repair-ignore-outdated-database");

        /// <summary>
        /// Gets a flag indicating if the repair process will always use blocks
        /// </summary>
        /// <value><c>true</c> if repair process always use blocks; otherwise, <c>false</c>.</value>
        public bool RepairForceBlockUse => GetBool("repair-force-block-use");

        /// <summary>
        /// Gets a flag indicating if the repair process should refresh lock information from the backend
        /// </summary>
        /// <value><c>true</c> if repair process should refresh lock information; otherwise, <c>false</c>.</value>
        public bool RepairRefreshLockInfo => GetBool("repair-refresh-lock-info");

        /// <summary>
        /// Gets a flag indicating if the repair process should refresh lock information for all volumes
        /// </summary>
        public bool RefreshLockInfoComplete => GetBool("refresh-lock-info-complete");

        /// <summary>
        /// Gets a flag indicating whether the VACUUM operation should ever be run automatically.
        /// </summary>
        public bool AutoVacuum => GetBool("auto-vacuum");

        /// <summary>
        /// Gets a value indicating whether reports leaving the machine are reduced to log message ids (reduced reporting)
        /// </summary>
        public bool ReducedReporting => GetBool(Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING);

        /// <summary>
        /// Gets the minimum time that must elapse after last vacuum before running next automatic vacuum
        /// </summary>
        public TimeSpan AutoVacuumInterval => GetDuration("auto-vacuum-interval", "0s");

        /// <summary>
        /// Gets the minimum time between restore tests run after a backup, or zero to never run one
        /// </summary>
        public TimeSpan PerformRestoreTestAfter => GetDuration("perform-restore-test-after", "0s");

        /// <summary>
        /// Gets a flag indicating if the local filescanner should be disabled
        /// </summary>
        /// <value><c>true</c> if the filescanner should be disabled; otherwise, <c>false</c>.</value>
        public bool DisableFileScanner => GetBool("disable-file-scanner");

        /// <summary>
        /// Gets a flag indicating if the filelist consistency checks should be disabled
        /// </summary>
        /// <value><c>true</c> if the filelist consistency checks should be disabled; otherwise, <c>false</c>.</value>
        public bool DisableFilelistConsistencyChecks => GetBool("disable-filelist-consistency-checks");

        /// <summary>
        /// Gets a value indicating if missing dblock files are attempted created
        /// </summary>
        public bool RebuildMissingDblockFiles => GetBool("rebuild-missing-dblock-files");

        /// <summary>
        /// Gets a value indicating if partial dblock recovery is disabled
        /// </summary>
        public bool DisablePartialDblockRecovery => GetBool("disable-partial-dblock-recovery");

        /// <summary>
        /// Gets a value indicating if missing metadata is replaced with empty content on purge-broken-files
        /// </summary>
        public bool DisableReplaceMissingMetadata => GetBool("disable-replace-missing-metadata");

        /// <summary>
        /// Gets a value indicating if purge-broken-files also treats block volumes that fail the size or hash check as missing
        /// </summary>
        public bool PurgeDamagedVolumes => GetBool("purge-damaged-volumes");

        /// <summary>
        /// Gets a value indicating if the purge-broken-files command should skip calculating the size of the removed files
        /// </summary>
        public bool ReducedPurgeStatistics => GetBool("reduced-purge-statistics");

        /// <summary>
        /// Gets the threshold for when log data should be cleaned
        /// </summary>
        public DateTime LogRetention
        {
            get
            {
                var value = GetString("log-retention", DEFAULT_LOG_RETENTION);
                return ParseTime("log-retention", value, DateTime.Now, true);
            }
        }

        /// <summary>
        /// Gets the number of concurrent threads
        /// </summary>
        public int ConcurrencyMaxThreads => GetInt("concurrency-max-threads", 0);

        /// <summary>
        /// Gets the number of concurrent block hashers
        /// </summary>
        public int ConcurrencyBlockHashers => Math.Max(MIN_CONCURRENCY_BLOCK_HASHERS, GetInt("concurrency-block-hashers", DEFAULT_BLOCK_HASHERS));

        /// <summary>
        /// Gets the number of concurrent block hashers
        /// </summary>
        public int ConcurrencyCompressors => Math.Max(MIN_CONCURRENCY_COMPRESSORS, GetInt("concurrency-compressors", DEFAULT_COMPRESSORS));

        /// <summary>
        /// Gets the number of concurrent file processors
        /// </summary>
        public int ConcurrencyFileprocessors => Math.Max(MIN_CONCURRENCY_FILEPROCESSORS, GetInt("concurrency-fileprocessors", DEFAULT_FILE_PROCESSORS));

        /// <summary>
        /// Gets a lookup table with compression hints, the key is the file extension with the leading period
        /// </summary>
        public IDictionary<string, CompressionHint> CompressionHints
        {
            get
            {
                if (m_compressionHints == null)
                {
                    var hints = new Dictionary<string, CompressionHint>(StringComparer.OrdinalIgnoreCase); // Ignore file system case sensitivity, since file extensions case rarely indicates type

                    var file = GetString("compression-extension-file", DEFAULT_COMPRESSED_EXTENSION_FILE);
                    if (!string.IsNullOrEmpty(file) && System.IO.File.Exists(file))
                        foreach (var _line in Library.Utility.Utility.ReadFileWithDefaultEncoding(file).Split('\n'))
                        {
                            var line = _line.Trim();
                            var lix = line.IndexOf(' ');
                            if (lix > 0)
                                line = line.Substring(0, lix);
                            if (line.Length >= 2 && line[0] == '.')
                                hints[line] = CompressionHint.Noncompressible;
                        }

                    //Don't try again, if the file does not exist
                    m_compressionHints = hints;
                }

                return m_compressionHints;
            }
        }

        /// <summary>
        /// Gets the CPU intensity level indicating target CPU utilization. 1 is the lowest, 10 is the highest. Default is 10.
        /// </summary>
        public int CPUIntensity => Math.Max(MIN_CPU_INTENSITY, Math.Min(MAX_CPU_INTENSITY, GetInt("cpu-intensity", 10)));

        /// <summary>
        /// Gets a compression hint from a filename
        /// </summary>
        /// <param name="filename">The filename to get the hint for</param>
        /// <returns>The compression hint</returns>
        public CompressionHint GetCompressionHintFromFilename(string filename)
        {
            if (!CompressionHints.TryGetValue(System.IO.Path.GetExtension(filename), out var h))
                return CompressionHint.Default;
            return h;
        }


        protected readonly List<IGenericModule> m_loadedModules = new();

        /// <summary>
        /// Gets a list of loaded modules, in their activation order
        /// </summary>
        public IEnumerable<IGenericModule> LoadedModules => m_loadedModules
            .OrderByDescending(x => (x as IGenericPriorityModule)?.Priority ?? 0);

        /// <summary>
        /// Adds a loaded module to the list of loaded modules.
        /// </summary>
        /// <param name="module">The module to add</param>
        public void AddLoadedModule(IGenericModule module)
        {
            if (module == null)
                throw new ArgumentNullException(nameof(module));
            m_loadedModules.Add(module);
        }

        /// <summary>
        /// Clears the list of loaded modules.
        /// </summary>
        public void ClearLoadedModules()
        {
            m_loadedModules.Clear();
        }

        /// <summary>
        /// Helper method to extract boolean values.
        /// If the option is not present, it it's value is false.
        /// If the option is present it's value is true, unless the option's value is false, off or 0
        /// </summary>
        /// <param name="name">The name of the option to read</param>
        /// <returns>The interpreted value of the option</returns>
        private bool GetBool(string name)
            => Library.Utility.Utility.ParseBoolOption(m_options, name);

        /// <summary>
        /// Helper method to extract string values.
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        [return: NotNullIfNotNull("default")]
        private string? GetString(string name, string? @default)
        {
            var value = m_options.GetValueOrDefault(name);
            return string.IsNullOrEmpty(value) ? @default : value;
        }

        /// <summary>
        /// Helper method to extract integer values.
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        private int GetInt(string name, int @default)
            => Library.Utility.Utility.ParseIntOption(m_options, name, @default);

        /// <summary>
        /// Helper method to extract long values.
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        private long GetLong(string name, long @default)
            => Library.Utility.Utility.ParseLongOption(m_options, name, @default);

        /// <summary>
        /// Helper method to extract enum values.
        /// </summary>
        /// <typeparam name="T">The enum type</typeparam>
        /// <param name="name">The option name</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        private T GetEnum<T>(string name, T @default) where T : struct, Enum
            => Library.Utility.Utility.ParseEnumOption(m_options, name, @default);

        /// <summary>
        /// Helper method to extract size values.
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="unit">The default unit</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        private long GetSize(string name, string unit, string @default)
            {
            var value = m_options.GetValueOrDefault(name);
            return ParseSize(name, string.IsNullOrWhiteSpace(value) ? @default : value, unit);
        }

        /// <summary>
        /// Helper method to extract durations.
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="default">The default value</param>
        /// <returns>The value of the option, or the default value if the option is not present or empty</returns>
        private TimeSpan GetDuration(string name, string @default)
        {
            var value = m_options.GetValueOrDefault(name);
            return ParseDuration(name, string.IsNullOrWhiteSpace(value) ? @default : value);
        }

        /// <summary>
        /// Reads a size, and names the option if the value is not valid
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="value">The value to read</param>
        /// <param name="unit">The unit if the value has none</param>
        /// <returns>The size in bytes</returns>
        private static long ParseSize(string name, string value, string unit)
            => ParseValue(() => Library.Utility.Sizeparser.ParseSize(value, unit), () => Strings.Options.InvalidSizeError(value, name));

        /// <summary>
        /// Reads a duration, and names the option if the value is not valid
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="value">The value to read</param>
        /// <returns>The duration</returns>
        private static TimeSpan ParseDuration(string name, string value)
            => ParseValue(() => Library.Utility.Timeparser.ParseTimeSpan(value), () => Strings.Options.InvalidDurationError(value, name));

        /// <summary>
        /// Reads a point in time, and names the option if the value is not valid
        /// </summary>
        /// <param name="name">The option name</param>
        /// <param name="value">The value to read</param>
        /// <param name="offset">The time that a duration is counted from</param>
        /// <param name="negate">Whether a duration counts back in time</param>
        /// <returns>The time</returns>
        private static DateTime ParseTime(string name, string value, DateTime offset, bool negate)
            => ParseValue(() => Library.Utility.Timeparser.ParseTimeInterval(value, offset, negate), () => Strings.Options.InvalidTimeError(value, name));

        /// <summary>
        /// Runs a parser, and replaces its error with one that is meant for the user
        /// </summary>
        /// <param name="parse">The parser</param>
        /// <param name="message">The message if the parser fails</param>
        /// <returns>The parsed value</returns>
        private static T ParseValue<T>(Func<T> parse, Func<string> message)
        {
            try
            {
                return parse();
            }
            catch (Exception ex)
            {
                throw new UserInformationException(message(), "InvalidOptionValue", ex);
            }
        }

        public string? RemoteSyncJsonConfig => GetString("remote-sync-json-config", null);

        /// <summary>
        /// Gets the maximum number of data blocks to keep in the cache. If set to 0, the cache is effictively disabled, but some is still kept for bookkeeping.
        /// </summary>
        public long RestoreCacheMax
        {
            get
            {
                var max_cache = GetSize("restore-cache-max", "mb", DEFAULT_RESTORE_CACHE_MAX);
                if (max_cache > 0 && max_cache < Blocksize)
                    throw new UserInformationException(Strings.Options.RestoreCacheMaxTooSmallError(max_cache, Blocksize), "InvalidOptionValue");

                return max_cache / Blocksize;
            }
        }

        /// <summary>
        /// Gets the ratio of cache entries to evict when the cache is full
        /// </summary>
        public float RestoreCacheEvict
        {
            get
            {
                m_options.TryGetValue("restore-cache-evict", out var s);
                if (string.IsNullOrEmpty(s))
                    return DEFAULT_RESTORE_CACHE_EVICT / 100f;

                int percentage;
                try
                {
                    percentage = int.Parse(s, CultureInfo.InvariantCulture);
                }
                catch (Exception ex)
                {
                    throw new UserInformationException(Strings.Options.InvalidPercentageError(s, "restore-cache-evict"), "InvalidOptionValue", ex);
                }

                if ((percentage < MIN_RESTORE_CACHE_EVICT) || (percentage > MAX_RESTORE_CACHE_EVICT))
                {
                    throw new UserInformationException(Strings.Options.InvalidPercentageError(s, "restore-cache-evict"), "InvalidOptionValue");
                }

                return percentage / 100f;
            }
        }

        /// <summary>
        /// Gets the number of file processors to use in the restore process
        /// </summary>
        public int RestoreFileProcessors => GetInt("restore-file-processors", DEFAULT_RESTORE_FILE_PROCESSORS);

        /// <summary>
        /// Gets whether to use the legacy restore method
        /// </summary>
        public bool RestoreLegacy => GetBool("restore-legacy");

        /// <summary>
        /// The name of the option that restores only from the backup made at exactly the given time.
        /// </summary>
        public const string RESTORE_EXACT_TIME_OPTION = "restore-exact-time";

        /// <summary>
        /// Gets a value indicating if a restore uses only the backup made at exactly the given time.
        /// </summary>
        public bool RestoreExactTime => GetBool(RESTORE_EXACT_TIME_OPTION);

        /// <summary>
        /// Gets whether a restore without a local database builds its temporary database
        /// with a recreate, instead of with only the blocks of the files being restored
        /// </summary>
        public bool DisableFastDirectRestore => GetBool("disable-fast-direct-restore");

        /// <summary>
        /// Gets whether a restore keeps its temporary tables in a file instead of in memory
        /// </summary>
        public bool RestoreTempTablesOnDisk => GetBool("restore-temp-tables-on-disk");

        /// <summary>
        /// Gets the sampling mode used by the restore test operation
        /// </summary>
        public RestoreTestMode RestoreTestMode => GetEnum("restore-test-mode", RestoreTestMode.RandomFiles);

        /// <summary>
        /// Gets the number of files to sample in the restore test
        /// </summary>
        public int RestoreTestSampleCount => GetInt("restore-test-sample-count", DEFAULT_RESTORE_TEST_SAMPLE_COUNT);

        /// <summary>
        /// Gets the percentage of the backup size to sample in the restore test
        /// </summary>
        public double RestoreTestSamplePercent
        {
            get
            {
                var value = GetString("restore-test-sample-percent", DEFAULT_RESTORE_TEST_SAMPLE_PERCENT);
                if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var percent) || percent < MIN_RESTORE_TEST_SAMPLE_PERCENT || percent > MAX_RESTORE_TEST_SAMPLE_PERCENT)
                    throw new UserInformationException(Strings.Options.RestoreTestInvalidPercentError(value), "RestoreTestInvalidPercent");
                return percent;
            }
        }

        /// <summary>
        /// Gets the window in which every file should be verified in rolling mode
        /// </summary>
        public TimeSpan RestoreTestRollingWindow => GetDuration("restore-test-rolling-window", DEFAULT_RESTORE_TEST_ROLLING_WINDOW);

        /// <summary>
        /// Gets the backup version to test, where 0 is the newest, or null if the option is not set
        /// </summary>
        public long? RestoreTestVersion
        {
            get
            {
                var value = GetString("restore-test-version", null);
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                if (!long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 0)
                    throw new UserInformationException(Strings.Options.RestoreTestInvalidVersionError(value), "RestoreTestInvalidVersion");
                return version;
            }
        }

        /// <summary>
        /// Gets whether the restore test recreates the database from the remote destination
        /// </summary>
        public bool RestoreTestRecreateDatabase => GetBool("restore-test-recreate-database");

        /// <summary>
        /// Gets whether the restore test compares restored files with the live source
        /// </summary>
        public bool RestoreTestCompareSource => GetBool("restore-test-compare-source");

        /// <summary>
        /// Gets how the restore test checks the disk images in the tested version
        /// </summary>
        public RestoreTestDiskImageMode RestoreTestDiskImage => GetEnum("restore-test-diskimage", RestoreTestDiskImageMode.Structure);

        /// <summary>
        /// Gets whether the restore test verifies restored metadata
        /// </summary>
        public bool RestoreTestVerifyMetadata => GetBool("restore-test-verify-metadata");

        /// <summary>
        /// Gets the maximum number of bytes the restore test may download, or 0 for unlimited
        /// </summary>
        public long RestoreTestMaxDownloadSize => GetSize("restore-test-max-download-size", "mb", "0");

        /// <summary>
        /// Gets the maximum runtime of the restore test, or <see cref="TimeSpan.Zero"/> for unlimited
        /// </summary>
        public TimeSpan RestoreTestMaxRuntime => GetDuration("restore-test-max-runtime", "0");

        /// <summary>
        /// Gets the folder used for scratch files by the restore test, or null to use the temporary folder
        /// </summary>
        public string? RestoreTestTempPath => GetString("restore-test-temp-path", null);

        /// <summary>
        /// Gets the seed used for sample selection in the restore test, or null for a random seed
        /// </summary>
        public int? RestoreTestSeed
        {
            get
            {
                var value = GetString("restore-test-seed", null);
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seed))
                    throw new UserInformationException(Strings.Options.RestoreTestInvalidSeedError(value), "RestoreTestInvalidSeed");
                return seed;
            }
        }

        /// <summary>
        /// Gets the include filters that limit the restore test candidates
        /// </summary>
        public string[] RestoreTestInclude => SplitFilterOption("restore-test-include");

        /// <summary>
        /// Gets the exclude filters that limit the restore test candidates
        /// </summary>
        public string[] RestoreTestExclude => SplitFilterOption("restore-test-exclude");

        /// <summary>
        /// Splits a filter option on the path separator
        /// </summary>
        /// <param name="name">The option name</param>
        /// <returns>The filter entries</returns>
        private string[] SplitFilterOption(string name)
        {
            var value = GetString(name, null);
            if (string.IsNullOrWhiteSpace(value))
                return [];
            return value.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// Gets whether to preallocate files during restore
        /// </summary>
        public bool RestorePreAllocate => GetBool("restore-preallocate-size");

        /// <summary>
        /// Gets whether to leave the blocks with only zeros as holes in restored files
        /// </summary>
        public bool RestoreSparseFiles => GetBool("restore-sparse-files");

        /// <summary>
        /// Gets whether to handle MacOS Photo Libraries specially
        /// </summary>
        public MacOSPhotosHandling HandleMacOSPhotoLibrary => GetEnum("photos-handling", DEFAULT_MACOS_PHOTOS_HANDLING);

        /// <summary>
        /// Gets the path to the MacOS Photos Library
        /// </summary>
        public string? MacOSPhotoLibraryPath => GetString("photos-library-path", null);

        /// <summary>
        /// Gets whether a restore first brings back the remote volumes it reads from archive storage,
        /// and waits until they can be read
        /// </summary>
        public bool Unfreeze => GetBool("unfreeze");

        /// <summary>
        /// Gets how long a restore with --unfreeze waits between checks of the remote volumes
        /// </summary>
        public TimeSpan UnfreezeCheckInterval
        {
            get
            {
                var value = GetDuration("unfreeze-check-interval", DEFAULT_UNFREEZE_CHECK_INTERVAL);
                return value < MIN_UNFREEZE_CHECK_INTERVAL ? MIN_UNFREEZE_CHECK_INTERVAL : value;
            }
        }

        /// <summary>
        /// Gets the maximum size of the restore volume cache in bytes.
        /// Returns -1 when unset (unlimited/disk-space-aware mode), 0 to disable caching, or a positive byte count for a hard cap.
        /// </summary>
        public long RestoreVolumeCacheHint
        {
            get
            {
                m_options.TryGetValue("restore-volume-cache-hint", out var s);

                if (string.IsNullOrEmpty(s))
                    return -1L; // Unlimited: disk-space-aware eviction bounded by RestoreVolumeCacheMinFree

                return GetSize("restore-volume-cache-hint", "mb", $"{VolumeSize * 100}b");
            }
        }

        /// <summary>
        /// Gets the minimum free disk space (in bytes) to maintain in the temp directory during restore.
        /// Only used when <see cref="RestoreVolumeCacheHint"/> returns -1 (unlimited mode).
        /// </summary>
        public long RestoreVolumeCacheMinFree
            => GetSize("restore-volume-cache-min-free", "gb", DEFAULT_RESTORE_VOLUME_CACHE_MIN_FREE);

        /// <summary>
        /// Gets the number of volume decryptors to use in the restore process
        /// </summary>
        public int RestoreVolumeDecryptors => GetInt("restore-volume-decryptors", DEFAULT_RESTORE_VOLUME_DECRYPTORS);

        /// <summary>
        /// Gets the number of volume decompressors to use in the restore process
        /// </summary>
        public int RestoreVolumeDecompressors => GetInt("restore-volume-decompressors", DEFAULT_RESTORE_VOLUME_DECOMPRESSORS);

        /// <summary>
        /// Gets the number of volume downloaders to use in the restore process
        /// </summary>
        public int RestoreVolumeDownloaders => GetInt("restore-volume-downloaders", DEFAULT_RESTORE_VOLUME_DOWNLOADERS);

        /// <summary>
        /// Gets the number of volume downloaders to use when restoring from the given destination. A local
        /// folder is often an external hard disk, which is slow when several volumes are read from it at once,
        /// so it gets one downloader unless a number is given (#6829).
        /// </summary>
        /// <param name="backendUrl">The URL of the destination, or null if it is not known</param>
        /// <returns>The number of volume downloaders</returns>
        public int GetRestoreVolumeDownloaders(string? backendUrl)
        {
            if (backendUrl == null || m_options.ContainsKey("restore-volume-downloaders"))
                return RestoreVolumeDownloaders;

            string? scheme = null;
            try
            {
                scheme = new Library.Utility.RelaxedUri(backendUrl).Scheme;
            }
            catch
            {
                // An invalid URL is reported when the backend is loaded
            }

            return string.Equals(scheme, "file", StringComparison.OrdinalIgnoreCase)
                ? DEFAULT_LOCAL_RESTORE_VOLUME_DOWNLOADERS
                : RestoreVolumeDownloaders;
        }

        /// <summary>
        /// Gets the size of the buffer used for the restore channel
        /// </summary>
        public int RestoreChannelBufferSize => GetInt("restore-channel-buffer-size", DEFAULT_RESTORE_CHANNEL_BUFFER_SIZE);

        /// <summary>
        /// Gets a value indicating whether NTFS alternate data streams should be backed up
        /// </summary>
        public bool EnableAdsBackup => GetBool("enable-ads-backup");

        /// <summary>
        /// Gets a value indicating whether NTFS alternate data streams should be skipped during restore
        /// </summary>
        public bool DisableAdsRestore => GetBool("disable-ads-restore");

        /// <summary>
        /// Toggles whether internal profiling is enabled and should be logged.
        /// </summary>
        public bool InternalProfiling => GetBool("internal-profiling");

        /// <summary>
        /// Ignores the update if the version already exists in the database.
        /// </summary>
        public bool IgnoreUpdateIfVersionExists
            => GetBool("ignore-update-if-version-exists");

        /// <summary>
        /// Forces a full remote listing to rebuild the local sync cache.
        /// </summary>
        public bool SyncRecheck => GetBool("sync-recheck");

        /// <summary>
        /// Deletes files and folders on the remote that no longer exist locally.
        /// </summary>
        public bool SyncThenDelete => GetBool(SYNC_THEN_DELETE_OPTION);

        /// <summary>
        /// Verifies file content using SHA-256 hashes when size and time match.
        /// </summary>
        public bool SyncVerifyHash => GetBool("sync-verify-hash");

        /// <summary>
        /// Records the modification time of the local files on the uploaded files, where the destination supports it.
        /// </summary>
        public bool SyncKeepModificationTime => GetBool("sync-keep-modification-time");

        /// <summary>
        /// Controls how the sync operation determines the remote state of each folder:
        /// enumerate the remote destination, consult the local database, or upload
        /// blindly. See <see cref="SyncRemoteState"/> for the trade-offs.
        /// </summary>
        public SyncRemoteState SyncRemoteState => GetEnum("sync-remote-state", SyncRemoteState.UseRemoteState);

        /// <summary>
        /// Writes each sync run into its own dated snapshot folder below the destination
        /// instead of mirroring into the destination root.
        /// </summary>
        public bool SyncSnapshotFolders => GetBool(SYNC_SNAPSHOT_FOLDERS_OPTION);

        /// <summary>
        /// The number of snapshot folders a snapshot sync keeps; zero keeps all of them.
        /// </summary>
        public int SyncKeepSnapshots => Math.Max(MIN_SYNC_KEEP_SNAPSHOTS, GetInt(SYNC_KEEP_SNAPSHOTS_OPTION, 0));

        /// <summary>
        /// The number of folder levels below a source that a sync descends: zero syncs
        /// only the files directly in the source folder. <c>null</c> when there is no limit.
        /// </summary>
        public int? SyncMaxDepth
        {
            get
            {
                var value = GetString(SYNC_MAX_DEPTH_OPTION, null);
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var depth) || depth < 0)
                    throw new UserInformationException($"The value \"{value}\" is not valid for --{SYNC_MAX_DEPTH_OPTION}; use zero or a positive number", "InvalidSyncMaxDepth");
                return depth;
            }
        }

        /// <summary>
        /// Makes a snapshot sync copy unchanged files into each snapshot instead of hard
        /// linking them from the previous snapshot.
        /// </summary>
        public bool SyncSnapshotDisableHardlinks => GetBool(SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION);

        /// <summary>
        /// Class for handling a single RetentionPolicy timeframe-interval-pair
        /// </summary>
        public class RetentionPolicyValue
        {
            public readonly TimeSpan Timeframe;
            public readonly TimeSpan Interval;

            public RetentionPolicyValue(TimeSpan timeframe, TimeSpan interval)
            {
                if (timeframe < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(timeframe), string.Format("The timeframe cannot be negative: '{0}'", timeframe));
                }
                if (interval < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(interval), string.Format("The interval cannot be negative: '{0}'", interval));
                }

                this.Timeframe = timeframe;
                this.Interval = interval;
            }

            /// <summary>
            /// Returns whether this is an unlimited timeframe or not
            /// </summary>
            /// <returns></returns>
            public Boolean IsUnlimtedTimeframe()
            {
                // Timeframes equal or bigger than the maximum TimeSpan effectively represent an unlimited timeframe
                return Timeframe >= TimeSpan.MaxValue;
            }

            /// <summary>
            /// Returns whether all versions in this timeframe should be kept or not
            /// </summary>
            /// <returns></returns>
            public Boolean IsKeepAllVersions()
            {
                /// Intervals between two versions that are equal or smaller than zero effectivly result in
                /// all versions in that timeframe being kept.
                return Interval <= TimeSpan.Zero;
            }

            public override string ToString()
            {
                return (IsUnlimtedTimeframe() ? "Unlimited" : Timeframe.ToString()) + " / " + (IsKeepAllVersions() ? "Keep all" : Interval.ToString());
            }

            /// <summary>
            /// Parses a string representation of a timeframe-interval-pair and returns a RetentionPolicyValue object
            /// </summary>
            /// <returns></returns>
            public static RetentionPolicyValue CreateFromString(string rententionPolicyValueString)
            {
                var periodInterval = rententionPolicyValueString.Split(':', StringSplitOptions.TrimEntries);

                // Each retention policy entry must be a timeframe and an interval separated by
                // a single colon (e.g. "7D:1D"). Guard against malformed values so a user typo
                // produces a clear error instead of an IndexOutOfRangeException (when the colon
                // is missing) or silently dropping extra segments (when there are too many).
                if (periodInterval.Length != 2)
                {
                    throw new UserInformationException(Strings.Options.RetentionPolicyInvalidValue(rententionPolicyValueString), "RetentionPolicyInvalidValue");
                }

                TimeSpan timeframe;
                // Timeframe "U" (= Unlimited) means: For unlimited time keep one version every X interval.
                // So the timeframe has to span the maximum time possible.
                if (String.Equals(periodInterval[0], "U", StringComparison.OrdinalIgnoreCase))
                {
                    timeframe = TimeSpan.MaxValue;
                }
                else
                {
                    timeframe = ParseDuration("retention-policy", periodInterval[0]);
                }

                TimeSpan interval;
                // Interval "U" (= Unlimited) means: For period X keep all versions.
                // So the interval between two versions has to be zero.
                if (String.Equals(periodInterval[1], "U", StringComparison.OrdinalIgnoreCase))
                {
                    interval = TimeSpan.Zero;
                }
                else
                {
                    interval = ParseDuration("retention-policy", periodInterval[1]);
                }

                return new RetentionPolicyValue(timeframe, interval);
            }
        }
    }
}
