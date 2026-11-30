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
using Duplicati.Library.Interface;
using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.Main.Strings
{
    internal static class Controller
    {
        public static string TemporarySpaceLowered(string folder, string free, string volumeSize, int compressors, int uploads, int newCompressors, int newUploads) { return LC.L(@"The temporary folder {0} has {1} free, which is too little for {3} compressors and {4} uploads of {2} volumes at once. This backup runs with {5} compressors and {6} uploads instead, which can be slower.", folder, free, volumeSize, compressors, uploads, newCompressors, newUploads); }
        public static string TemporarySpaceTooSmall(string folder, string free, string needed, int compressors, int uploads, string compressorsOption, string uploadsOption, string tempdirOption, string volumeSizeOption) { return LC.L(@"The temporary folder {0} has {1} free, but {3} compressors and {4} uploads can need {2}, so the backup may fail when the folder fills up. Lower --{5} or --{6}, choose a larger folder with --{7}, or use smaller volumes with --{8}.", folder, free, needed, compressors, uploads, compressorsOption, uploadsOption, tempdirOption, volumeSizeOption); }
        public static string HashMismatchError(string filename, string recordedhash, string actualhash) { return LC.L(@"Hash mismatch on file ""{0}"", recorded hash: {1}, actual hash {2}", filename, recordedhash, actualhash); }
        public static string DownloadedFileSizeError(string filename, long actualsize, long expectedsize) { return LC.L(@"The file {0} was downloaded and had size {1} but the size was expected to be {2}", filename, actualsize, expectedsize); }
        public static string DeprecatedOptionUsedWarning(string optionname, string message) { return LC.L(@"The option --{0} has been deprecated: {1}", optionname, message); }
        public static string ScriptChangedOptions(string optionnames) { return LC.L(@"The script run before the operation set the options {0}", optionnames); }
        public static string ScriptChangedRemoteUrl(string url) { return LC.L(@"The script run before the operation changed the remote URL to {0}", url); }
        public static string ScriptChangedLocalPath(string paths) { return LC.L(@"The script run before the operation changed the source paths to {0}", paths); }
        public static string DuplicateOptionNameWarning(string optionname) { return LC.L(@"The option --{0} exists more than once. Please report this to the developers", optionname); }
        public static string WrongDefaultBooleanOptionWarning(string optionname) { return LC.L(@"The option --{0} is a boolean option with a default value of true. Please report this to the developers", optionname); }
        public static string NoSourceFoldersError { get { return LC.L(@"No source folders specified for backup"); } }
        public static string SourceIsMissingError(string foldername) { return LC.L(@"Backup aborted since the source path {0} does not exist. Please verify that the source path exists, or remove the source path from the backup configuration, or unset the abort-if-source-missing option.", foldername); }
        public static string SourceIsMissingWarning(string foldername) { return LC.L(@"The source path {0} does not exist, skipping", foldername); }
        public static string NoSourcesError => LC.L(@"No valid source folders found, aborting backup as it would be empty");
        public static string SourceUnauthorizedError(string foldername) { return LC.L(@"Unauthorized to access source folder {0}, aborting backup", foldername); }
        public static string SourceUnreadableError(string foldername, string message) { return LC.L(@"Backup aborted since the source folder {0} could not be read: {1}. Please verify that the folder and the drive it is on are available, or set the allow-missing-source option to run the backup without it.", foldername, message); }
        public static string UnsupportedOptionDisabledModuleWarning(string optionname, string modulename) { return LC.L(@"The option --{0} is not supported because the module {1} is not currently loaded", optionname, modulename); }
        public static string UnsupportedOptionWarning(string optionname) { return LC.L(@"The supplied option --{0} is not supported and will be ignored", optionname); }
        public static string UnsupportedOptionError(string optionname) { return LC.L(@"The supplied option --{0} is not supported. Check the spelling, or remove the option.", optionname); }
        public static string UnsupportedOptionDisabledModuleError(string optionname, string modulename) { return LC.L(@"The supplied option --{0} is not supported because the module {1} is not currently loaded. Load the module, or remove the option.", optionname, modulename); }
        public static string StartingOperationMessage(OperationMode operationname) { return LC.L(@"The operation {0} has started", operationname); }
        public static string CompletedOperationMessage(OperationMode operationname) { return LC.L(@"The operation {0} has completed", operationname); }
        public static string FailedOperationMessage(OperationMode operationname) { return LC.L(@"The operation {0} has failed", operationname); }
        public static string InvalidPathError(string path, string message) { return LC.L(@"Invalid path: ""{0}"" ({1})", path, message); }
        public static string SourceFolderEmptyError(string foldername) { return LC.L(@"The source folder {0} is empty, aborting backup", foldername); }
        public static string FailedForceLocaleError(string exMsg) { return LC.L(@"Failed to apply 'force-locale' setting. Please try to update .NET-Framework. Exception was: ""{0}"" ", exMsg); }
        public static string SourceVolumeNameInvalidError(string filename) { return LC.L(@"The source {0} uses an invalid volume name, aborting backup", filename); }
        public static string SourceVolumeNameNotFoundError(string filename, Guid volumeGuid) { return LC.L(@"The source {0} is on volume {1}, which could not be found, aborting backup", filename, volumeGuid); }
        public static string BackendNotSupportedHttpError => LC.L(@"The backend url cannot start with {0} or {1}. If you intend to use a webdav backend, please use a url starting with {2}", "http://", "https://", "webdav://");
        public static string BackendNotSupportedError(string protocol, string supported) { return LC.L(@"The backend protocol {0} is not supported. Please use one of the following protocols: {1}", protocol, supported); }
    }

    internal static class Options
    {
        public static string AutocleanupLong { get { return LC.L(@"If a backup is interrupted there will likely be partial files present on the backend. Using this option, {AppName} will automatically remove such files when encountered."); } }
        public static string AutocleanupShort { get { return LC.L(@"Remove unused files"); } }
        public static string PrefixLong { get { return LC.L(@"A string used to prefix the filenames of the remote volumes, can be used to store multiple backups in the same remote folder. The prefix cannot contain a hyphen (-), but can contain all other characters allowed by the remote storage."); } }
        public static string PrefixShort { get { return LC.L(@"Remote filename prefix"); } }
        public static string RemotefilenamesuffixLong { get { return LC.L(@"A string appended to the name of each file on the remote storage, for storage that only accepts some file types. For example, with "".bin"" a volume is stored as ""duplicati-b<hash>.dblock.zip.aes.bin"". Files without the suffix are not seen, so use the same value to restore, repair or recreate the database, and set it only on a new backup or after renaming the existing files."); } }
        public static string RemotefilenamesuffixShort { get { return LC.L(@"Remote filename suffix"); } }
        public static string DisablefiletimecheckLong { get { return LC.L(@"The operating system keeps track of the last time a file was written. Using this information, {AppName} can quickly determine if the file has been modified. If some application deliberately modifies this information, {AppName} won't work correctly unless this option is set."); } }
        public static string DisablefiletimecheckShort { get { return LC.L(@"Disable checks based on file time"); } }
        public static string DisablefiletimecheckforLong { get { return LC.L(@"Use this option to scan only some files for changes on every backup, as --disable-filetime-check does for all files. This is meant for files that change without updating their timestamp or size, such as encrypted file containers. The value is one or more filter expressions, separated by the path separator ({0}), for example *.vc or *.hc.", System.IO.Path.PathSeparator); } }
        public static string DisablefiletimecheckforShort { get { return LC.L(@"Disable checks based on file time for some files"); } }
        public static string RestorepathLong { get { return LC.L(@"By default, files will be restored in the source folders. Use this option to restore to another folder."); } }
        public static string RestorepathShort { get { return LC.L(@"Restore to another folder"); } }
        public static string AllowsleepLong { get { return LC.L(@"Allow system to enter sleep power modes for inactivity during backup/restore operations"); } }
        public static string AllowsleepShort { get { return LC.L(@"Toggle system sleep mode"); } }
        public static string ThrottledownloadLong { get { return LC.L(@"By setting this value you can limit how much bandwidth {AppName} consumes for downloads. Setting this limit can make the backups take longer, but will make {AppName} less intrusive."); } }
        public static string ThrottledownloadShort { get { return LC.L(@"Max number of kilobytes to download pr. second"); } }
        public static string MaxUploadPerRunShort { get { return LC.L(@"Stop a backup after it has uploaded this much"); } }
        public static string MaxUploadPerRunLong { get { return LC.L(@"Use this option to limit how much a backup uploads, for a destination that limits the transfers per day or per month. When the uploads of a backup reach this size, the backup stops after the current file, as if it was stopped by the user, and the files it did not reach are backed up by the next run. The volumes that are being made or uploaded are finished, so a backup can upload somewhat more than this. A value without a unit is in megabytes. The default is no limit."); } }
        public static string MaxUploadPerRunReached(string limit, string uploaded) { return LC.L(@"The backup has uploaded {1}, which reaches the limit set with --max-upload-per-run ({0}), so it stops after the current file. The files it did not reach are backed up by the next run.", limit, uploaded); }
        public static string MaxBackupRuntimeShort { get { return LC.L(@"Stop a backup after it has run this long"); } }
        public static string MaxBackupRuntimeLong { get { return LC.L(@"Use this option to limit how long a backup runs, so a large backup, such as the first one, does not keep the backups queued after it from running. When a backup has run this long, it stops after the current file, as if it was stopped by the user, and the files it did not reach are backed up by the next run. The volumes that are being made or uploaded are finished, so a backup can run somewhat longer than this. A value without a unit is in seconds. The default is no limit."); } }
        public static string MaxBackupRuntimeReached(string limit) { return LC.L(@"The backup has run for the time set with --max-backup-runtime ({0}), so it stops after the current file. The files it did not reach are backed up by the next run.", limit); }
        public static string ThrottleuploadLong { get { return LC.L(@"By setting this value you can limit how much bandwidth {AppName} consumes for uploads. Setting this limit can make the backups take longer, but will make {AppName} less intrusive."); } }
        public static string ThrottleuploadShort { get { return LC.L(@"Max number of kilobytes to upload pr. second"); } }
        public static string DisablethrottleLong { get { return LC.L(@"Disable the throttling of upload and download speeds for this task. If there is a throttle set, it will be ignored when running this task."); } }
        public static string DisablethrottleShort { get { return LC.L(@"Disable throttling"); } }
        public static string DisablethrottlebackendsLong(string option) { return LC.L(@"Disable the throttling of upload and download speeds for specific backends. If there is a throttle set, it will be ignored when running this task, if the backend is one of the specified backends. Multiple backends can be specified with a comma separator. This option has no effect if there is no throttle or if --{0} is set", option); }
        public static string DisablethrottlebackendsShort { get { return LC.L(@"Disable throttling for specific backends"); } }
        public static string NoencryptionLong { get { return LC.L(@"If you store the backups on a local disk, and prefer that they are kept unencrypted, you can turn of encryption completely by using this switch."); } }
        public static string NoencryptionShort { get { return LC.L(@"Disable encryption"); } }
        public static string NumberofretriesLong { get { return LC.L(@"If an upload or download fails, {AppName} will retry a number of times before failing. Use this to handle unstable network connections better."); } }
        public static string NumberofretriesShort { get { return LC.L(@"Number of times to retry a failed transmission"); } }
        public static string PassphraseLong { get { return LC.L(@"Supply a passphrase that {AppName} will use to encrypt the backup volumes, making them unreadable without the passphrase. This variable can also be supplied through the environment variable PASSPHRASE."); } }
        public static string PassphraseShort { get { return LC.L(@"Passphrase used to encrypt backups"); } }
        public static string TimeLong { get { return LC.L(@"By default, {AppName} will list and restore files from the most recent backup. Use this option to select another item. You may use relative times, like ""-2M"" for a backup from two months ago."); } }
        public static string TimeShort { get { return LC.L(@"The time to list/restore files"); } }
        public static string VersionLong { get { return LC.L(@"By default, {AppName} will list and restore files from the most recent backup. Use this option to select another item. You may enter multiple values separated with comma, and ranges using -, e.g. ""0,2-4,7"" ."); } }
        public static string VersionShort { get { return LC.L(@"The version to list/restore files"); } }
        public static string VersionnameLong { get { return LC.L(@"Use this option to assign a human-readable label to a backup version. When running a backup, the label is recorded in the local database and stored with the backup. When updating a version label, the label is stored in the local database and included in the next backup."); } }
        public static string VersionnameShort { get { return LC.L(@"A label to assign to the backup version"); } }
        public static string AllversionsLong { get { return LC.L(@"When searching for files, only the most recent backup is searched. Use this option to show all previous versions too."); } }
        public static string AllversionsShort { get { return LC.L(@"Show all versions"); } }
        public static string ListprefixonlyLong { get { return LC.L(@"When searching for files, all matching files are returned. Use this option to return only the largest common prefix path."); } }
        public static string ListprefixonlyShort { get { return LC.L(@"Show largest prefix"); } }
        public static string SoftdeleteprefixLong { get { return LC.L(@"Use this option to rename files instead of deleting them. The value is the prefix to add to the filename. If the backend supports renaming, the file is renamed. Otherwise, the file is downloaded, re-uploaded with the new name, and then deleted. If the prefix contains a folder separator, the target folder must exist."); } }
        public static string SoftdeleteprefixShort { get { return LC.L(@"Prefix for soft-deleted files"); } }
        public static string PreventbackendrenameLong { get { return LC.L(@"Use this option to prevent the backend from renaming files, even if the backend supports it. This will force the soft-delete operation to download, re-upload with the new name, and then delete the original file."); } }
        public static string PreventbackendrenameShort { get { return LC.L(@"Prevent backend rename"); } }
        public static string TruncatebeforedeleteLong { get { return LC.L(@"Use this option if deleting a remote file can fail because the destination is full, as can happen with copy-on-write file systems such as ZFS or Btrfs. If a delete fails, the file is first overwritten with an empty file to free up space, and the delete is then tried again. This option has no effect if --soft-delete-prefix is set."); } }
        public static string TruncatebeforedeleteShort { get { return LC.L(@"Truncate files that fail to delete"); } }
        public static string ListfoldercontentsLong { get { return LC.L(@"When searching for files, all matching files are returned. Use this option to return only the entries found in the folder specified as filter."); } }
        public static string ListfoldercontentsShort { get { return LC.L(@"Show folder contents"); } }
        public static string ListmissingfromsourceLong { get { return LC.L(@"Use this option to list only the files that are no longer at their path on this machine, such as files that were deleted or moved since they were backed up. Folders are not listed, and a file that cannot be seen from here, such as one on a share that is not connected, is listed as missing. Combine it with --all-versions to find such files in every version."); } }
        public static string ListmissingfromsourceShort { get { return LC.L(@"List only the files that are not in the source"); } }
        public static string RetrydelayLong { get { return LC.L(@"After a failed transmission, {AppName} will wait a short period before attempting again. This is useful if the network drops out occasionally during transmissions."); } }
        public static string RetrydelayShort { get { return LC.L(@"Time to wait between retries"); } }
        public static string RetrywithexponentialbackoffLong { get { return LC.L(@"After a failed transmission, {AppName} will wait a short period before attempting again. This period is controlled by the retry-delay option. Use this option to double that period after each consecutive failure."); } }
        public static string RetrywithexponentialbackoffShort { get { return LC.L(@"Exponential backoff for backend errors"); } }
        public static string ControlfilesLong { get { return LC.L(@"Use this option to attach extra files to the newly uploaded filelists. The argument is a path to the file to include. Multiple files can be supplied using the path separator (""{0}"")", System.IO.Path.PathSeparator); } }
        public static string ControlfilesShort { get { return LC.L(@"Set control files"); } }
        public static string SkipfilehashchecksLong { get { return LC.L(@"If the hash for the volume does not match, {AppName} will refuse to use the backup. Activate this option to allow {AppName} to proceed anyway."); } }
        public static string SkipfilehashchecksShort { get { return LC.L(@"Skip hash checks"); } }
        public static string SkipfileslargerthanLong { get { return LC.L(@"This option allows you to exclude files that are larger than the given value. Use this to prevent backups becoming extremely large. When restoring, files larger than this value are not restored."); } }
        public static string SkipfileslargerthanShort { get { return LC.L(@"Limit the size of files being backed up or restored"); } }
        public static string SkipfilessmallerthanLong { get { return LC.L(@"This option allows you to exclude files that are smaller than the given value, such as 1kb. A file of exactly this size is backed up. Folders and file metadata are not affected, and the option does not change what is restored."); } }
        public static string SkipfilessmallerthanShort { get { return LC.L(@"Skip files smaller than a size"); } }
        public static string SkipfilesmodifiedbeforeLong { get { return LC.L(@"Use this option to back up only the files modified after a point in time. Files last modified before it are skipped, and are not in the new version. The value can be a date, such as 2026-01-01, or an interval back from now, such as 1M. An interval cannot be combined with --changed-files or a source that tracks its own changes."); } }
        public static string SkipfilesmodifiedbeforeShort { get { return LC.L(@"Skip files modified before a point in time"); } }
        public static string SkipfilesmodifiedafterLong { get { return LC.L(@"Use this option to back up only the files that have not changed for a while. Files last modified after the given point in time are skipped, and are not in the new version. The value can be a date, such as 2026-01-01, or an interval back from now, such as 1W. An interval cannot be combined with --changed-files or a source that tracks its own changes."); } }
        public static string SkipfilesmodifiedafterShort { get { return LC.L(@"Skip files modified after a point in time"); } }
        public static string TempdirLong { get { return LC.L(@"Use this option to supply an alternative folder for temporary storage. By default the system default temporary folder is used. Note that also SQLite will put temporary files in this temporary folder."); } }
        public static string TempdirShort { get { return LC.L(@"Temporary storage folder"); } }
        public static string ThreadpriorityDeprecated { get { return LC.L(@"The option --thread-priority has no effect, use the operating system controls to set the process priority"); } }
        public static string ThreadpriorityLong { get { return LC.L(@"Select another thread priority for the process. Use this to set {AppName} to be more or less CPU intensive."); } }
        public static string ThreadpriorityShort { get { return LC.L(@"Thread priority"); } }
        public static string DblocksizeLong { get { return LC.L(@"This option can change the maximum size of dblock files. Changing the size can be useful if the backend has a limit on the size of each individual file."); } }
        public static string DblocksizeShort { get { return LC.L(@"Limit the size of the volumes"); } }
        public static string DisableStreamingLong { get { return LC.L(@"Use this option to disallow usage of the streaming interface, which means that transfer progress bars will not show, and bandwidth throttle settings will be ignored."); } }
        public static string DisableStreamingShort { get { return LC.L(@"Disable use of the streaming transfer method"); } }
        public static string ReadWriteTimeoutShort { get { return LC.L(@"Set the read/write timeout for the connection"); } }
        public static string ReadWriteTimeoutLong { get { return LC.L(@"The read/write timeout is the maximum amount of time to wait for any activity during a transfer. If no activity is detected for this period, the connection is considered broken and the transfer is aborted. Set to 0s to disabled"); } }
        public static string DontreadmanifestsLong { get { return LC.L(@"Use this option to make sure the contents of the manifest file are not read. This also implies that file hashes are not checked either. Use only for disaster recovery."); } }
        public static string DontreadmanifestsShort { get { return LC.L(@"Disable manifests verification"); } }
        public static string CompressionmoduleLong { get { return LC.L(@"{AppName} supports pluggable compression modules. Use this option to select a module to use for compression. This is only applied when creating new volumes, when reading an existing file, the filename is used to select the compression module."); } }
        public static string CompressionmoduleShort { get { return LC.L(@"Select what module to use for compression"); } }
        public static string EncryptionmoduleLong { get { return LC.L(@"{AppName} supports pluggable encryption modules. Use this option to select a module to use for encryption. This is only applied when creating new volumes, when reading an existing file, the filename is used to select the encryption module."); } }
        public static string EncryptionmoduleShort { get { return LC.L(@"Select what module to use for encryption"); } }
        public static string ParitymoduleLong { get { return LC.L(@"{AppName} supports pluggable parity modules that create error-correction data for remote volumes, allowing damaged volumes to be repaired on download. Parity is opt-in: it is disabled unless this option selects a module. Each module has its own options (for example, the redundancy level); see the parity module help for details."); } }
        public static string ParitymoduleShort { get { return LC.L(@"Select what module to use for parity"); } }
        public static string DisablemoduleLong { get { return LC.L(@"Supply one or more module names, separated by commas to unload them."); } }
        public static string DisablemoduleShort { get { return LC.L(@"Disable one or more modules"); } }
        public static string EnablemoduleLong { get { return LC.L(@"Supply one or more module names, separated by commas to load them."); } }
        public static string EnablemoduleShort { get { return LC.L(@"Enable one or more modules"); } }
        public static string SnapshotpolicyLong { get { return LC.L(@"This setting controls the usage of snapshots, which allows {AppName} to backup files that are locked by other programs. If this is set to ""off"", {AppName} will not attempt to create a disk snapshot. Setting this to ""auto"" makes {AppName} attempt to create a snapshot, and fail silently if that was not allowed or supported (note that the OS may still log system warnings). A setting of ""on"" will also make {AppName} attempt to create a snapshot, but will produce a warning message in the log if it fails. Setting it to ""required"" will make {AppName} abort the backup if the snapshot creation fails. On windows this uses the Volume Shadow Copy Services (VSS) and requires administrative privileges. On Linux this uses Logical Volume Management (LVM) and requires root privileges. On macOS this uses Apple File System (APFS) snapshots and requires root privileges."); } }
        public static string SnapshotpolicyShort { get { return LC.L(@"Control the use of disk snapshots"); } }
        public static string SnapshotproviderLong { get { return LC.L(@"The snapshot provider implementation for Windows. The Native provider is the default, and calls the Windows VSS API directly without anything extra installed. The WMI provider creates the snapshot without asking the VSS writers to flush their data, so it has fewer features. The Vanara provider (experimental) and the AlphaVSS provider (legacy) require the VC++ Redist to be installed. On ARM versions of Windows, only the Native and WMI providers are available."); } }
        public static string SnapshotproviderShort { get { return LC.L(@"The snapshot provider implementation to use"); } }
        public static string VssprovideridLong { get { return LC.L(@"The GUID of the VSS provider to use for creating snapshots. By default Windows chooses a provider automatically, preferring hardware and third-party software providers over the Microsoft system provider. If a registered third-party provider (such as the QEMU Guest Agent VSS Provider) claims the volume but does not expose a usable snapshot, set this to the Microsoft Software Shadow Copy provider GUID {0} to force the system provider. Use ""vssadmin list providers"" to see the registered providers.", "{b5946137-7b9f-4925-af80-51abd60b20d5}"); } }
        public static string VssprovideridShort { get { return LC.L(@"The VSS provider to use (Windows only)"); } }
        public static string AsynchronousuploadfolderLong { get { return LC.L(@"The pre-generated volumes will be placed into the temporary folder by default. This option can set a different folder for placing the temporary volumes. Despite the name, this also works for synchronous runs."); } }
        public static string AsynchronousuploadfolderShort { get { return LC.L(@"The path where ready volumes are placed until uploaded"); } }
        public static string AsynchronousconcurrentuploadlimitLong { get { return LC.L(@"When performing asynchronous uploads, the maximum number of concurrent uploads allowed. Set to zero to disable the limit. When this option is not set and the destination is a local folder, which is often an external hard disk, one volume is uploaded at a time."); } }
        public static string AsynchronousconcurrentuploadlimitShort { get { return LC.L(@"The number of concurrent uploads allowed"); } }
        public static string DebugoutputLong { get { return LC.L(@"Activate this option to make some error messages more verbose, which may help you track down a particular issue."); } }
        public static string DebugoutputShort { get { return LC.L(@"Enable debugging output"); } }
        public static string LogfileLong { get { return LC.L(@"Log information to the file specified."); } }
        public static string LogfileShort { get { return LC.L(@"Log internal information to a file"); } }
        public static string LoglevelLong { get { return LC.L(@"Specify the amount of log information to write into the file specified by the option --{0}.", "log-file"); } }
        public static string LoglevelShort { get { return LC.L(@"Log information level"); } }
        public static string LogLevelDeprecated(string option1, string option2) { return LC.L("Use the options --{0} and --{1} instead.", option1, option2); }
        public static string SuppresswarningsLong { get { return LC.L(@"Suppress warnings and log them as information instead. Use this if you need to silence specific warnings. This option accepts a comma separated list of warning IDs."); } }
        public static string SuppresswarningsShort { get { return LC.L(@"Suppress specific warnings"); } }
        public static string LoghttprequestsLong { get { return LC.L(@"Enable logging of HTTP request diagnostics. Messages are logged at the {0} level, so make sure the log outputs at that level.", Logging.LogMessageType.Verbose); } }
        public static string LoghttprequestsShort { get { return LC.L(@"Log HTTP requests"); } }
        public static string LogsocketdataLong { get { return LC.L(@"Enable logging of socket data. A value of 0 logs only event messages, a positive value includes that many bytes of data. Use -1 to disable. Messages are logged at the {0} level, so make sure the log outputs at that level.", Logging.LogMessageType.Verbose); } }
        public static string LogsocketdataShort { get { return LC.L(@"Log socket data"); } }
        public static string DisableautocreatefolderLong { get { return LC.L(@"If {AppName} detects that the target folder is missing, it will create it automatically. Activate this option to prevent automatic folder creation."); } }
        public static string DisableautocreatefolderShort { get { return LC.L(@"Disable automatic folder creation"); } }
        public static string VssexcludewritersLong { get { return LC.L(@"Use this option to exclude faulty writers from a snapshot. This is equivalent to the -wx flag of the vshadow.exe tool, except that it only accepts writer class GUIDs, and not component names or instance GUIDs. Multiple GUIDs must be separated with a semicolon, and most forms of GUIDs are allowed, including with and without curly braces."); } }
        public static string VssexcludewritersShort { get { return LC.L(@"A semicolon separated list of guids of VSS writers to exclude (Windows only)"); } }
        public static string UsnpolicyLong { get { return LC.L(@"This setting controls the usage of NTFS USN numbers, which allows {AppName} to obtain a list of files and folders much faster. If this is set to ""off"", {AppName} will not attempt to use USN. Setting this to ""auto"" makes {AppName} attempt to use USN, and fail silently if that was not allowed or supported. A setting of ""on"" will also make {AppName} attempt to use USN, but will produce a warning message in the log if it fails. Setting it to ""required"" will make {AppName} abort the backup if the USN journal cannot be used, for example because it is not supported or not allowed. With any setting other than ""off"", {AppName} scans the folders instead of using the journal when the journal does not have what this backup needs: on the first backup, after the journal was recreated or its oldest records were removed, after the sources or filters changed, or when a change in the journal cannot be traced to a path. This feature requires administrative privileges."); } }
        public static string UsnpolicyShort { get { return LC.L(@"Control the use of NTFS Update Sequence Numbers"); } }
        public static string BackupreadpolicyLong { get { return LC.L(@"When reading files, {AppName} can use the Windows BackupRead API to read files that are locked by other applications. This is useful for files that are in use, but requires administrative privileges. If this option is enabled, {AppName} will use the BackupRead API to read files if not snapshots are used. Setting this to ""auto"" will attempt to use it, but fail silently if there are insufficient permissions. Setting it to ""on"" wil also attempt to use BackupRead, but produces a warning if it is not possible. Setting it to ""required"" will make {AppName} abort the backup if it fails. This feature requires administrative privileges."); } }
        public static string BackupreadpolicyShort { get { return LC.L(@"Use BackupRead API to read files"); } }
        public static string IgnoreadvisorylockingShort { get { return LC.L(@"Ignore advisory locking"); } }
        public static string IgnoreadvisorylockingLong { get { return LC.L(@"When reading files {AppName} can skip files that are marked locked by another application to ensure consistency. This flag can disable the check and perform optimistic reads of locked files."); } }
        public static string DisablebackupexclusionxattrShort { get { return LC.L(@"Ignore backup exclusion attributes"); } }
        public static string DisablebackupexclusionxattrLong { get { return LC.L(@"By default, {AppName} will skip files marked with backup exclusion extended attributes, such as the macOS com.apple.backupd flag or a Linux duplicati.exclude marker. Enable this option to ignore any extended attributes."); } }
        public static string DisabletimetoleranceLong { get { return LC.L(@"When matching timestamps, {AppName} will adjust the times by a small fraction to ensure that minor time differences do not cause unexpected updates. If the option --{0} is set to keep a week of backups, and the backup is made the same time each week, it is possible that the clock drifts slightly, such that full week has just passed, causing {AppName} to delete the older backup earlier than expected. To avoid this, {AppName} inserts a 1% tolerance (max 1 hour). The same tolerance is applied to the intervals of --{1}. Use this option to disable the tolerance, and use strict time checking.", "keep-time", "retention-policy"); } }
        public static string DisabletimetoleranceShort { get { return LC.L(@"Deactivate tolerance when comparing times"); } }
        public static string ListverifyuploadsLong { get { return LC.L(@"Use this option to verify uploads by listing contents. A backend that can look up a single file, such as S3 with a HEAD request, reads the metadata of the uploaded file instead."); } }
        public static string ListverifyuploadsShort { get { return LC.L(@"Verify uploads by listing contents"); } }
        public static string SynchronousuploadLong { get { return LC.L(@"Disables uploading multiple files concurrently to preserve bandwith. This will have the same effect as setting --asynchronous-upload-limit=1 but additionally wait for related uploads. The volume that is being created is not counted in the upload limit."); } }
        public static string SynchronousuploadShort { get { return LC.L(@"Upload files synchronously"); } }
        public static string SynchronousuploadDeprecated(string alternativeOptionName) { return LC.L(@"The option --{0} is no longer used and has been deprecated. To limit how many uploads run at once, set the option --{1}.", "synchronous-upload", alternativeOptionName); }
        public static string NoconnectionreuseLong { get { return LC.L(@"{AppName} will attempt to perform multiple operations on a single connection, as this avoids repeated login attempts, and thus speeds up the process. Use this option to ensure that each operation is performed on a seperate connection."); } }
        public static string NoconnectionreuseShort { get { return LC.L(@"Do not re-use connections"); } }
        public static string DebugretryerrorsLong { get { return LC.L(@"When an error occurs, {AppName} will silently retry, and only report the number of retries. Enable this option to have the error messages displayed when a retry is performed."); } }
        public static string DebugretryerrorsShort { get { return LC.L(@"Show error messages when a retry is performed"); } }
        public static string UploadUnchangedBackupsLong { get { return LC.L(@"If no files have changed, {AppName} will not upload a backup set. If the backup data is used to verify that a backup was executed, this option will make {AppName} upload a backupset even if it is empty."); } }
        public static string UploadUnchangedBackupsShort { get { return LC.L(@"Upload empty backup files"); } }
        public static string QuotasizeLong { get { return LC.L(@"Set a limit to the amount of storage used on the backend (by this backup). This is in addition to the full backend quota, if available. Note: Backups will continue past the quota. This only creates warnings and error messages."); } }
        public static string QuotasizeShort { get { return LC.L(@"Limit storage use"); } }
        public static string QuotaWarningThresholdLong { get { return LC.L(@"Set a threshold for when to warn about the backend quota being nearly exceeded. It is given as a percentage, and a warning is generated if the amount of available quota is less than this percentage of the total backup size. If the backend does not report the quota information, this value will be ignored."); } }
        public static string QuotaWarningThresholdShort { get { return LC.L(@"Threshold for warning about low quota"); } }
        public static string QuotaDisableLong(string optionname) { return LC.L(@"Disable the quota reported by the backend. The option --{0} can still be used to set a manual quota", optionname); }
        public static string QuotaDisableShort { get { return LC.L(@"Disable backend quota"); } }
        public static string SymlinkpolicyLong(string store, string ignore, string follow) { return LC.L(@"Use this option to handle symlinks differently. The ""{0}"" option will simply record a symlink with its name and destination, and a restore will recreate the symlink as a link. Use the option ""{1}"" to ignore all symlinks and not store any information about them. The option ""{2}"" will cause the symlinked target to be backed up and restored as a normal file with the symlink name. Early versions of Duplicati did not support this option and behaved as if ""{2}"" was specified.", store, ignore, follow); }
        public static string SymlinkpolicyShort { get { return LC.L(@"Symlink handling"); } }
        public static string HardlinkpolicyLong(string first, string all, string none) { return LC.L(@"Use this option to handle hardlinks (only works on Linux/OSX). The ""{0}"" option will record a hardlink ID for each hardlink to avoid storing hardlinked paths multiple times. The option ""{1}"" will ignore hardlink information, and treat each hardlink as a unique path. The option ""{2}"" will ignore all hardlinks with more than one link.", first, all, none); }
        public static string HardlinkpolicyShort { get { return LC.L(@"Hardlink handling"); } }
        public static string ExcludefilesattributesLong { get { return LC.L(@"Use this option to exclude files with certain attributes. Use a comma separated list of attribute names to specify more than one."); } }
        public static string ExcludefilesattributesShort { get { return LC.L(@"Exclude files by attribute"); } }
        public static string ExcludenonlocalfilesShort { get { return LC.L(@"Exclude non-local files"); } }
        public static string ExcludenonlocalfilesLong { get { return LC.L(@"Use this option to exclude files that are not stored locally, such as those from synchroniztion tools like Dropbox, OneDrive, etc."); } }
        public static string VssusemappingLong { get { return LC.L(@"Activate this option to map VSS snapshots to a drive (similar to SUBST, using Win32 DefineDosDevice). This will create temporary drives that are then used to access the contents of a snapshot. This workaround can speed up file access on Windows XP."); } }
        public static string VssusemappingShort { get { return LC.L(@"Map snapshots to a drive (Windows only)"); } }
        public static string VsstimeoutLong { get { return LC.L(@"The maximum time to wait for each asynchronous VSS operation, such as gathering writer metadata, preparing writers, and creating the snapshot. Systems with slow or busy VSS writers, such as database servers with many databases, may need a longer timeout than the default. This option is used by the Native and Vanara snapshot providers."); } }
        public static string VsstimeoutShort { get { return LC.L(@"The maximum time to wait for VSS operations (Windows only)"); } }
        public static string BackupnameLong { get { return LC.L(@"A display name that is attached to this backup. This can be used to identify the backup when sending mail or running scripts."); } }
        public static string BackupnameShort { get { return LC.L(@"Name of the backup"); } }
        public static string BackupidLong { get { return LC.L(@"A unique identification for this backup. This can be used to identify the backup when sending mail or running scripts."); } }
        public static string BackupidShort { get { return LC.L(@"Backup ID"); } }
        public static string MachineidLong { get { return LC.L(@"A unique identification of the machine running the backup. This can be used to identify the machine when sending mail or running scripts."); } }
        public static string MachineidShort { get { return LC.L(@"Machine ID"); } }
        public static string MachinenameLong { get { return LC.L(@"The name of the machine running the backup. This can be used to identify the machine when sending mail or running scripts."); } }
        public static string MachinenameShort { get { return LC.L(@"Machine name"); } }
        public static string NextscheduledrunShort { get { return LC.L(@"The time of the next scheduled run"); } }
        public static string NextscheduledrunLong { get { return LC.L(@"This property is a reporting option and does not affect the actual scheduled time. Use this option to inform a reporting destination about the next expected time the backup will run."); } }
        public static string CompressionextensionfileLong(string path) { return LC.L(@"Use this option to point to a text file where each line contains a file extension that indicates a non-compressible file. Files that have an extension found in the file will not be compressed, but simply stored in the archive. The file format ignores any lines that do not start with a period, and considers a space to indicate the end of the extension. A default file is supplied, that also serves as an example. The default file is placed in {0}.", path); }
        public static string CompressionextensionfileShort { get { return LC.L(@"Manage non-compressible file extensions"); } }
        public static string BlocksizeLong { get { return LC.L(@"The block size determines how files are fragmented. Choosing a large value will cause a larger overhead on file changes, choosing a small value will cause a large overhead on storage of file lists. Note that the value cannot be changed after remote files are created."); } }
        public static string BlocksizeShort { get { return LC.L(@"Block size used in hashing"); } }
        public static string ChangedfilesLong { get { return LC.L(@"Use this option to limit the scan to only files that are known to have changed. This is usually only activated in combination with a filesystem watcher that keeps track of file changes."); } }
        public static string ChangedfilesShort { get { return LC.L(@"List of files to examine for changes"); } }
        public static string ChangedfileslistLong(string optionname) { return LC.L(@"Path to a file listing the paths that changed since the previous backup, one per line. Each line starts with 'R' to rescan the path and everything below it, or 'E' to examine only the entry itself, followed by the full path. Listed paths that no longer exist are removed from the backup; everything not listed is copied from the previous backup. The progress counter only counts the listed entries. Cannot be combined with --{0}, with a USN policy other than off, or with a source that tracks its own changes.", optionname); }
        public static string ChangedfileslistShort { get { return LC.L(@"File with paths to examine for changes"); } }
        public static string DbpathLong { get { return LC.L(@"Path to the file containing the local cache of the remote file database."); } }
        public static string DbpathShort { get { return LC.L(@"Path to the local state database"); } }
        public static string DeletedfilesLong(string optionname) { return LC.L(@"Use this option to supply a list of deleted files. This option will be ignored unless the option --{0} is also set.", optionname); }
        public static string DeletedfilesShort { get { return LC.L(@"List of deleted files"); } }
        public static string DisablefilepathcacheLong { get { return LC.L(@"Use this option to reduce the memory footprint by not keeping paths and modification timestamps in memory."); } }
        public static string DisablefilepathcacheShort { get { return LC.L(@"Reduce memory footprint by disabling in-memory lookups"); } }
        public static string DisablefilepathcacheDeprecated { get { return LC.L(@"The option --{0} is no longer used and has been deprecated.", "disable-filepath-cache"); } }
        public static string NobackendverificationLong { get { return LC.L(@"If this option is set, the local database is not compared to the remote filelist on startup. The intended usage for this option is to work correctly in cases where the filelisting is broken or unavailable."); } }
        public static string NobackendverificationShort { get { return LC.L(@"Do not query backend at startup"); } }
        public static string CaseinsensitiveremoteLong { get { return LC.L(@"Use case-insensitive comparisons when matching remote filenames against the local database. Enable this only for backends that change the letter casing of filenames when listing files. The sync command also uses it to treat destination names that differ only in case as the same file."); } }
        public static string CaseinsensitiveremoteShort { get { return LC.L(@"Use case-insensitive remote filename comparisons"); } }
        public static string IndexfilepolicyLong { get { return LC.L(@"The index files are used to limit the need for downloading dblock files when there is no local database present. The more information is recorded in the index files, the faster operations can proceed without the database. The tradeoff is that larger index files take up more remote space and which may never be used."); } }
        public static string IndexfilepolicyShort { get { return LC.L(@"Determine usage of index files"); } }
        public static string ThresholdLong { get { return LC.L(@"As files are changed, some data stored at the remote destination may not be required. This option controls how much wasted space the destination can contain before being reclaimed. This value is a percentage used on each volume and the total storage."); } }
        public static string ThresholdShort { get { return LC.L(@"The maximum wasted space in percent"); } }
        public static string DryrunLong { get { return LC.L(@"Use this option to experiment with different settings and observe the outcome without changing actual files."); } }
        public static string DryrunShort { get { return LC.L(@"Do not perform any modifications"); } }
        public static string BlockhashalgorithmLong { get { return LC.L(@"This is a very advanced option! Use this option to select a block hash algorithm with smaller or larger hash size, for performance or storage space reasons."); } }
        public static string BlockhashalgorithmShort { get { return LC.L(@"The hash algorithm used on blocks"); } }
        public static string FilehashalgorithmLong { get { return LC.L(@"This is a very advanced option! Use this option to select a file hash algorithm with smaller or larger hash size, for performance or storage space reasons."); } }
        public static string FilehashalgorithmShort { get { return LC.L(@"The hash algorithm used on files"); } }
        public static string NoautocompactLong { get { return LC.L(@"If a large number of small files are detected during a backup, or wasted space is found after deleting backups, the remote data will be compacted. Use this option to disable such automatic compacting and only compact when running the compact command."); } }
        public static string NoautocompactShort { get { return LC.L(@"Disable automatic compacting"); } }
        public static string SmallfilesizeLong { get { return LC.L(@"When examining the size of a volume in consideration for compacting, a small tolerance value is used, by default 20 percent of the volume size. This ensures that large volumes which may have a few bytes wasted space are not downloaded and rewritten."); } }
        public static string SmallfilesizeShort { get { return LC.L(@"Volume size threshold"); } }
        public static string SmallfilemaxcountLong { get { return LC.L(@"To avoid filling the remote storage with small files, this value can force grouping small files. The small volumes will always be combined when they can fill an entire volume."); } }
        public static string SmallfilemaxcountShort { get { return LC.L(@"Maximum number of small volumes"); } }
        public static string PatchwithlocalblocksLong { get { return LC.L(@"Enable this option to look into other files on this machine to find existing blocks. This is a fairly slow operation but can limit the size of downloads."); } }
        public static string PatchwithlocalblocksShort { get { return LC.L(@"Use local file data when restoring"); } }
        public static string PatchwithlocalblocksDeprecated(string optionname) { return LC.L(@"Use the option --{0} instead.", optionname); }
        public static string NolocaldbLong { get { return LC.L(@"When listing contents or when restoring files, the local database can be skipped. This is usually slower, but can be used to verify the actual contents of the remote store."); } }
        public static string NolocaldbShort { get { return LC.L(@"Disable the local database"); } }
        public static string KeepversionsLong { get { return LC.L(@"Use this option to set number of versions to keep. Supply -1 to keep all versions."); } }
        public static string KeepversionsShort { get { return LC.L(@"Keep a number of versions"); } }
        public static string KeeptimeLong { get { return LC.L(@"Use this option to set the timespan in which backups are kept."); } }
        public static string KeeptimeShort { get { return LC.L(@"Keep all versions within a timespan"); } }
        public static string RemotefilelockdurationLong { get { return LC.L(@"Sets how long uploaded backup files should be protected with an immutable object lock (for example, 30d). If this option is not set, the files will not be protected with an object lock. Not all destinations support object locking."); } }
        public static string RemotefilelockdurationShort { get { return LC.L(@"Lock duration for remote backup files"); } }
        public static string RetentionPolicyLong { get { return LC.L(@"Use this option to reduce the number of versions that are kept with increasing version age by deleting most of the old backups. The expected format is a comma separated list of colon separated time frame and interval pairs. For example the value ""7D:0s,3M:1D,10Y:2M"" means ""For 7 day keep all backups, for 3 months keep one backup every day, for 10 years one backup every 2nd month and delete every backup older than this."". This option also supports using the specifier ""U"" to indicate an unlimited time interval."); } }
        public static string RetentionPolicyShort { get { return LC.L(@"Reduce number of versions by deleting old intermediate backups"); } }
        public static string RetentionPolicyDeletePartialsShort { get { return LC.L(@"Delete partial backups between full backups"); } }
        public static string RetentionPolicyDeletePartialsLong { get { return LC.L(@"By default, --{0} keeps every partial backup, the result of a stopped backup, within its time frames. Use this option to delete the partial backups that have a full backup both before and after them, as --{1} does. Partial backups in a time frame that keeps all versions, and a partial backup newer than every full backup, are still kept.", "retention-policy", "keep-versions"); } }
        public static string RetentionPolicyMinimumVersionsShort { get { return LC.L(@"Minimum number of versions the retention policy keeps"); } }
        public static string RetentionPolicyMinimumVersionsLong { get { return LC.L(@"Use this option together with --{0} to always keep at least this many full backup versions. If the retention policy would leave fewer full versions, the most recent of the versions it would delete are kept until the minimum is reached. The default value 0 disables the minimum.", "retention-policy"); } }
        public static string RetentionPolicyInvalidValue(string value) { return LC.L(@"The retention policy value '{0}' is not valid. Each entry must consist of a timeframe and an interval separated by a single colon, for example '7D:1D'.", value); }
        public static string AllowmissingsourceLong { get { return LC.L(@"Use this option to continue even if some source entries are missing or a source folder cannot be read. When this option is set, no warning is emitted for missing sources."); } }
        public static string AllowmissingsourceShort { get { return LC.L(@"Ignore missing source elements"); } }
        public static string AbortifsourcemissingLong { get { return LC.L(@"Use this option to abort the backup if any source path is missing. This overrides the default behavior of logging a warning and continuing."); } }
        public static string AbortifsourcemissingShort { get { return LC.L(@"Abort backup if a source is missing"); } }
        public static string KeepmissingsourcesLong { get { return LC.L(@"Use this option to keep the files of a source path that does not exist, such as a folder on a drive that is not connected, as they were in the previous version instead of recording them as deleted. This applies to local source paths only, and not to a source that lies inside another source."); } }
        public static string KeepmissingsourcesShort { get { return LC.L(@"Keep the files of missing sources"); } }
        public static string PreventemptysourceLong { get { return LC.L(@"Use this option to prevent backups from running if one or more source folders are empty. This is useful to prevent backups from running when the source is not available, such as when a USB drive is not mounted. This only works for filesystem source paths."); } }
        public static string PreventemptysourceShort { get { return LC.L(@"Prevent backups from running if source folders are empty"); } }
        public static string OverwriteLong { get { return LC.L(@"Use this option to overwrite target files when restoring. If this option is not set, the files will be restored with a timestamp and a number appended."); } }
        public static string OverwriteShort { get { return LC.L(@"Overwrite files when restoring"); } }
        public static string VerboseLong { get { return LC.L(@"Use this option to increase the amount of output generated when running an option. Generally this option will produce a line for each file processed."); } }
        public static string VerboseShort { get { return LC.L(@"Output more progress information"); } }
        public static string VerboseDeprecated { get { return LC.L("Use the options --{0} and --{1} instead.", "log-file-log-level", "console-log-level"); } }
        public static string FullresultLong { get { return LC.L(@"Use this option to increase the amount of output generated as the result of the operation, including all filenames."); } }
        public static string FullresultShort { get { return LC.L(@"Output full results"); } }
        public static string UploadverificationfileLong { get { return LC.L(@"Use this option to upload a verification file after changing the remote storage. The file is not encrypted and contains the size and SHA256 hashes of all the remote files and can be used to verify the integrity of the files."); } }
        public static string UploadverificationfileShort { get { return LC.L(@"Determine if verification files are uploaded"); } }
        public static string BackendtestsamplesLong(string optionname) { return LC.L(@"After a backup is completed, some (dblock, dindex, dlist) files from the remote backend are selected for verification. Use this option to change how many. If the option --{0} is also provided, the number of samples tested is the maximum implied by the two options. If this value is set to 0 or the option --{1} is set, no remote files are verified.", "backup-test-percentage", optionname); }
        public static string BackendtestsamplesShort { get { return LC.L(@"The number of samples to test after a backup"); } }
        public static string BackendtestpercentageLong { get { return LC.L(@"After a backup is completed, some samples (one sample is 1 dblock, 1 dindex, and 1 dlist) files from the remote backend are selected for verification. Use this option to specify the percentage (between 0 and 100) of samples to test. If the option --{0} is also provided, the number of samples tested is the maximum implied by the two options. If the option --{1} is provided, no remote files are verified.", "backup-test-samples", "no-backend-verification"); } }
        public static string BackendtestpercentageShort { get { return LC.L(@"The percentage of samples to test after a backup"); } }
        public static string FullremoteverificationLong(string optionname) { return LC.L(@"After a backup is completed, some (dblock, dindex, dlist) files from the remote backend are selected for verification. Use this option to turn on full verification, which will decrypt the files and examine the insides of each volume, instead of simply verifying the external hash. If the option --{0} is set, no remote files are verified. This option is automatically set when then verification is performed directly. ListAndIndexes is like True but only dlist and index volumes are handled.", optionname); }
        public static string FullremoteverificationShort { get { return LC.L(@"Activate in-depth verification of files"); } }
        public static string ReplaceFaultyIndexFilesLong { get { return LC.L(@"Use this option to prevent automatic replacement of index files that are missing content during the testing phase. Creating repaired index files takes slightly longer, but will prevent very slow database recreates"); } }
        public static string ReplaceFaultyIndexFilesShort { get { return LC.L(@"Don't fix defective index files"); } }
        public static string FilereadbuffersizeLong { get { return LC.L(@"Use this size to control how many bytes are read from a file before processing."); } }
        public static string FilereadbuffersizeShort { get { return LC.L(@"Size of the file read buffer"); } }
        public static string FilereadbuffersizeDeprecated { get { return LC.L(@"The option --{0} is no longer used and has been deprecated.", "file-read-buffer-size"); } }
        public static string AllowpassphrasechangeLong { get { return LC.L(@"Use this option to allow the passphrase to change. Note that this option is not permitted for a backup or repair operation."); } }
        public static string AllowpassphrasechangeShort { get { return LC.L(@"Allow the passphrase to change"); } }
        public static string ListsetsonlyLong { get { return LC.L(@"Use this option to only list filesets and avoid traversing file names and other metadata which slows down the process."); } }
        public static string ListsetsonlyShort { get { return LC.L(@"List only filesets"); } }

        public static string SkipmetadataLong { get { return LC.L(@"Use this option to disable the storage of metadata, such as file timestamps. Disabling metadata storage will speed up the backup and restore operations, but does not affect file size much."); } }
        public static string SkipmetadataShort { get { return LC.L(@"Do not store metadata"); } }
        public static string RestorepermissionsLong { get { return LC.L(@"By default permissions are not restored as they might prevent you from accessing your files. Use this option to restore the permissions as well."); } }
        public static string RestorepermissionsShort { get { return LC.L(@"Restore file permissions"); } }
        public static string RegisterrestoreditemsLong { get { return LC.L(@"Use this option to register the restored items with the application they belong to, after their files are restored. A Hyper-V virtual machine restored to its original location is registered with its own ID, and one restored to another folder is registered as a copy with a new ID. An item is only registered when all of its files were restored."); } }
        public static string RegisterrestoreditemsShort { get { return LC.L(@"Register restored items"); } }
        public static string SkiprestoreverificationLong { get { return LC.L(@"After restoring files, the file hash of all restored files are checked to verify that the restore was successful. Use this option to disable the check and avoid waiting for the verification."); } }
        public static string SkiprestoreverificationShort { get { return LC.L(@"Skip restored file check"); } }
        public static string NolocalblocksLong { get { return LC.L(@"{AppName} will attempt to use data from source files to minimize the amount of downloaded data. Use this option to skip this optimization and only use remote data."); } }
        public static string NolocalblocksShort { get { return LC.L(@"Do not use local data"); } }
        public static string NolocalblocksDeprecated(string alternativeOptionName) { return LC.L(@"The default is now to not use local blocks for restore. To opt-in for using local blocks, set the option --{0}.", alternativeOptionName); }
        public static string RestorewithlocalblocksLong { get { return LC.L(@"Use this option to allow {AppName} to use blocks found on disk when performing restores, instead of only using files in remote storage."); } }
        public static string RestorewithlocalblocksShort { get { return LC.L(@"Use existing data for restore"); } }

        public static string FullblockverificationLong { get { return LC.L(@"Use this option to increase verification by checking the hash of blocks read from a volume before patching restored files with the data."); } }
        public static string FullblockverificationShort { get { return LC.L(@"Check block hashes"); } }
        public static string LogretentionLong { get { return LC.L(@"Set the time after which log data will be purged from the database."); } }
        public static string LogretentionShort { get { return LC.L(@"Clean up old log data"); } }
        public static string RepaironlypathsLong { get { return LC.L(@"Use this option to build a searchable local database which only contains path information. This option is usable for quickly building a database to locate certain content without needing to reconstruct all information. The resulting database can be searched, but cannot be used to restore data with."); } }
        public static string RepaironlypathsShort { get { return LC.L(@"Repair database with paths"); } }
        public static string RepairforceblockuseLong { get { return LC.L(@"Use this option to read all block volumes when the database is recreated, also when the index files have all the information that is needed. This downloads the whole backup."); } }
        public static string RepairforceblockuseShort { get { return LC.L(@"Read all block volumes when recreating the database"); } }
        public static string RepairignoreoutdateddatabaseLong { get { return LC.L(@"Use this option to ignore that the remote destination contains newer contents than the database. This should only be used when the database is known to be correct, but the remote destination is not, as data can be lost otherwise."); } }
        public static string RepairignoreoutdateddatabaseShort { get { return LC.L(@"Ignore outdated database files"); } }
        public static string ForcelocaleLong { get { return LC.L(@"By default, your system locale and culture settings will be used. In some cases you may prefer to run with another locale, for example to get messages in another language. Use this option to set the locale. Supply a blank string to choose the ""Invariant Culture""."); } }
        public static string ForcelocaleShort { get { return LC.L(@"Force the locale setting"); } }
        public static string ForceActualDateLong { get { return LC.L(@"By default, dates are displayed in the calendar format, meaning ""Today"" or ""Last Thursday"". By setting this option, only the actual dates are displayed, ""Nov 12, 2018, 8:01 AM"" for example."); } }
        public static string ForceActualDateShort { get { return LC.L(@"Force the display of the actual date instead of calendar date"); } }
        public static string DisablepipingLong { get { return LC.L(@"Use this option to disable multithreaded handling of up- and downloads. That can significantly speed up backend operations depending on the hardware you're running on and the transfer rate of your backend."); } }
        public static string DisablepipingShort { get { return LC.L(@"Handle file communication with backend using threaded pipes"); } }
        public static string ConcurrencymaxthreadsLong { get { return LC.L(@"Use this option to set the maximum number of threads used. Setting this value to zero or less will dynamically balance the number of active threads to fit the hardware."); } }
        public static string ConcurrencymaxthreadsShort { get { return LC.L(@"Limit number of concurrent threads"); } }
        public static string ConcurrencyblockhashersLong { get { return LC.L(@"Use this option to set the number of processes that perform hashing of data."); } }
        public static string ConcurrencyblockhashersShort { get { return LC.L(@"Specify the number of concurrent hashing processes"); } }
        public static string ConcurrencycompressorsLong { get { return LC.L(@"Use this option to set the number of processes that perform compression of output data."); } }
        public static string ConcurrencycompressorsShort { get { return LC.L(@"Specify the number of concurrent compression processes"); } }
        public static string ConcurrencyfileprocessorsShort { get { return LC.L(@"Specify the number of concurrent files to open"); } }
        public static string ConcurrencyfileprocessorsLong { get { return LC.L(@"Use this option to set the number of concurrent files to open. This could accelerate big backups involving lot of files, such as an initial backup"); } }
        public static string DisablesyntehticfilelistLong { get { return LC.L(@"If {AppName} detects that the previous backup did not complete, it will generate a filelist that is a merge of the last completed backup and the contents that were uploaded in the incomplete backup session."); } }
        public static string DisablesyntheticfilelistShort { get { return LC.L(@"Disable synthetic filelist"); } }
        public static string CheckfiletimeonlyLong { get { return LC.L(@"This option instructs {AppName} to not look at metadata or filesize when deciding to scan a file for changes. Use this option if you have a large number of files and notice that the scanning takes a long time with unmodified files."); } }
        public static string CheckfiletimeonlyShort { get { return LC.L(@"Check only file lastmodified"); } }
        public static string DontcompressrestorepathsLong { get { return LC.L(@"When restore a subset of a backup into a new folder, the shortest possible path is used to avoid generating deep paths with empty folders. Use this option to skip this compression, such that the entire original folder structure is preserved, including upper level empty folders."); } }
        public static string DontcompressrestorepathsShort { get { return LC.L(@"Disable path compression on restore"); } }
        public static string AllowfullremovalLong { get { return LC.L(@"By default, the last fileset cannot be removed. This is a safeguard to make sure that all remote data is not deleted by a configuration mistake. Use this option to disable that protection, such that all filesets can be deleted."); } }
        public static string AllowfullremovalShort { get { return LC.L(@"Allow removing all filesets"); } }
        public static string AutoVacuumLong { get { return LC.L(@"Some operations that manipulate the local database leave unused entries behind. These entries are not deleted from a hard drive until a VACUUM operation is run. This operation saves disk space in the long run but needs to temporarily create a copy of all valid entries in the database. Setting this to true will allow {AppName} to perform VACUUM operations at its discretion."); } }
        public static string AutoVacuumShort { get { return LC.L(@"Allow automatic rebuilding of local database to save space"); } }
        public static string DisablefilescannerLong { get { return LC.L(@"When this flag is enabled, the scanner that computes the size of source files is disabled, and instead the reported size is read from the database. Using this option can speed up the backup by reducing disk access, but will give a less accurate progress indicator."); } }
        public static string DisablefilescannerShort { get { return LC.L(@"Disable the read-ahead scanner"); } }
        public static string DisablefilelistconsistencychecksLong { get { return LC.L(@"In backups with a large number of filesets, the verification can take up a large part of the backup time. If you disable the checks, make sure you run regular check commands to ensure that everything is working as expected."); } }
        public static string DisablefilelistconsistencychecksShort { get { return LC.L(@"Disable filelist consistency checks"); } }

        public static string LogfileloglevelLong { get { return LC.L(@"Specify the amount of log information to write into the file specified by the option --{0}.", "log-file"); } }
        public static string LogfileloglevelShort { get { return LC.L(@"Log file information level"); } }
        public static string LogfilelogfiltersLong(string delimiter) { return LC.L(@"This option accepts filters that removes or includes messages regardless of their log level. Multiple filters are supported by separating with {0}. Filters are matched against the log tag and assumed to be including, unless they start with '-'. Regular expressions are supported within hard braces. Example: ""+Path*{0}+*Mail*{0}-[.*DNS]"" ", delimiter); }
        public static string LogfilelogfiltersShort { get { return LC.L(@"Apply filters to the file log data"); } }
        public static string LogfilelogignoreLong(string option) { return LC.L(@"This is a simplified version of the --{0} option. It will ignore all log messages that have an ID in the list. The list is a comma separated list of log message ids.", option); }
        public static string LogfilelogignoreShort { get { return LC.L(@"Ignore log messages with the specified IDs"); } }
        public static string ConsoleloglevelLong { get { return LC.L(@"Specify the amount of log information to output to the console."); } }
        public static string ConsoleloglevelShort { get { return LC.L(@"Console information level"); } }
        public static string ConsolelogfiltersLong(string delimiter) { return LogfilelogfiltersLong(delimiter); }
        public static string ConsolelogfiltersShort { get { return LC.L(@"Apply filters to the console log data"); } }
        public static string ConsolelogignoreLong(string option) { return LogfilelogignoreLong(option); }
        public static string ConsolelogignoreShort { get { return LC.L(@"Ignore log messages with the specified IDs"); } }

        public static string UsebackgroundiopriorityLong { get { return LC.L("This option instructs the operating system to set the current process to use the lowest IO priority level, which can make operations run slower but will interfere less with other operations running at the same time."); } }
        public static string UsebackgroundiopriorityShort { get { return LC.L("Set the process to use low IO priority"); } }

        public static string ExcludeemptyfoldersLong { get { return LC.L("Use this option to remove all empty folders from a backup."); } }
        public static string ExcludeemptyfoldersShort { get { return LC.L("Exclude empty folders"); } }
        public static string OnefilesystemLong { get { return LC.L("Use this option to stay on the file systems of the source folders. A folder below a source folder where another file system or volume is mounted, such as a disk, a network share or a virtual file system like /proc, is left out together with its contents. A source folder is always included, even when it is a mount point itself. On Windows a volume mounted in a folder is otherwise stored as a link without its contents, unless --symlink-policy is set to Follow."); } }
        public static string OnefilesystemShort { get { return LC.L("Do not cross file system boundaries"); } }
        public static string IgnorefilenamesLong { get { return LC.L("Use this option to set a filename, or list of filenames, that indicate exclusion of a folder which contains it. A common use would be to have a file named something like \".nobackup\" and place this file into folders that should not be backed up."); } }
        public static string IgnorefilenamesShort { get { return LC.L("List of filenames that exclude folders"); } }
        public static string ExclusionfilenameLong { get { return LC.L(@"A file with this name in a source folder holds rules for what to leave out below that folder, written like a .gitignore file: one pattern per line, such as ""*.tmp"" or ""build/"". A line starting with ""!"" includes again what an earlier line excluded, a line ending with ""/"" only matches folders, and a line with a ""/"" at the start or in the middle is matched from the folder of the file. A file in a folder further down takes precedence. The file itself is backed up. Set this option to an empty value to not read such files."); } }
        public static string ExclusionfilenameShort { get { return LC.L("The name of the files with exclusion rules"); } }
        public static string RestoresymlinkmetadataLong { get { return LC.L("Use this option to apply the stored metadata to restored symlinks as well. By default, it is not applied to them. The timestamps and extended attributes, and with --restore-permissions the owner and access rules, are set on the symlink itself. On Linux and macOS, the permissions and the file attributes (such as read-only) of a symlink are not restored, as setting them would change the file or folder the symlink points to."); } }
        public static string RestoresymlinkmetadataShort { get { return LC.L("Apply metadata to symlinks"); } }
        public static string UnittestmodeLong { get { return LC.L("When running in unittest mode, no automatic fixes are applied, which assumes that the input data is always in perfect shape. This option is not intended for use in daily backups, but required for testing purposes to reveal potential problems."); } }
        public static string UnittestmodeShort { get { return LC.L("Activate unittest mode"); } }

        public static string ProfilealldatabasequeriesLong { get { return LC.L("To improve performance of the backups, frequent database queries are not logged by default. Enable this option to log all database queries, and remember to set either --{0}={2} or --{1}={2} to report the additional log data", "console-log-level", "log-file-log-level", nameof(Logging.LogMessageType.Profiling)); } }
        public static string ProfilealldatabasequeriesShort { get { return LC.L("Activate logging of all database queries"); } }
        public static string LongdatabasequerythresholdShort { get { return LC.L("The threshold for a database query to be considered slow"); } }
        public static string LongdatabasequerythresholdLong { get { return LC.L("If any query takes longer than this threshold, it will be logged with a warning as a slow query. Set this value to less than 0 seconds to disable the monitor."); } }
        public static string FiltercasesensitivityShort { get { return LC.L("Set the case-sensitivity of filters"); } }
        public static string FiltercasesensitivityLong { get { return LC.L("Use this option to choose if filters tell paths apart by their casing. With \"default\" the filters follow the operating system: they ignore casing on Windows and macOS, and are case-sensitive on Linux. Sources that name their items with case-sensitive identifiers, such as Microsoft 365 and Google Workspace, make the filters case-sensitive unless this option is set."); } }
        public static string StoremetadatacontentindatabaseShort { get { return LC.L("Store metadata content in the database"); } }
        public static string StoremetadatacontentindatabaseLong { get { return LC.L("By default, metadata content is only stored in the remote volumes. Use this option to also store metadata content in the local database, which can speed up certain operations at the cost of increased database size."); } }
        public static string RebuildmissingdblockfilesLong { get { return LC.L("If dblock files are missing from the destination, you can attempt to rebuild them using local source data. However, since the local data may have changed, it may not be possible to retrieve all the required data and the process may be slow. Use this option to attempt to rebuild missing dblock files."); } }
        public static string RebuildmissingdblockfilesShort { get { return LC.L("Rebuild dblock files when missing"); } }
        public static string DisablePartialDblockRecoveryLong { get { return LC.L("If rebuilding dblock files, the process will attempt to use local data to fill in missing blocks. If it is not possible to fill in all missing blocks, {AppName} will attempt to create a dblock with as much data as possible. Use this option to disable this behavior and only create dblocks that are complete."); } }
        public static string DisablePartialDblockRecoveryShort { get { return LC.L("Disable partial dblock recovery"); } }
        public static string DisableReplaceMissingMetadataLong { get { return LC.L($"If metadata cannot be restored during the {"purge-broken-files"} command, {{AppName}} will recover the affected files by assigning replacement metadata to them, which means they lose their original permissions and timestamps, and may require uploading a new dblock file to store the replacement. Use this option to disable this behavior and remove the affected files instead."); } }
        public static string DisableReplaceMissingMetadataShort { get { return LC.L("Disable replacement of missing metadata"); } }
        public static string PurgeDamagedVolumesLong { get { return LC.L($"Use this option with the {"purge-broken-files"} command to also handle damaged block volumes. Every block volume is downloaded and checked against the size and hash recorded for it. A volume that fails the check, and cannot be repaired from a parity file, is treated as missing: the files that use it are purged, and the volume is deleted from the destination the next time the remote files are checked. A volume that cannot be downloaded for another reason stops the command, so it is never taken as damaged. Use with {"dry-run"} to see what would be removed."); } }
        public static string PurgeDamagedVolumesShort { get { return LC.L("Purge damaged block volumes"); } }
        public static string AutoRecreateMissingDbLong { get { return LC.L($"When the local database is missing and the destination holds a backup, as after importing a backup configuration on another machine, a backup stops with an error about unknown remote files. Use this option to recreate the database from the destination first, as the {"repair"} command does, and then run the backup. A destination without a backup is backed up to as before."); } }
        public static string AutoRecreateMissingDbShort { get { return LC.L("Recreate a missing local database before a backup"); } }
        public static string ReducedPurgeStatisticsLong { get { return LC.L("If this option is enabled, the purge-broken-files command will skip calculating the size of the removed files. This can speed up the operation on large datasets."); } }
        public static string ReducedPurgeStatisticsShort { get { return LC.L("Skip calculating removed file size"); } }

        public static string AutoCompactIntervalLong { get { return LC.L("The minimum amount of time that must elapse after the last compaction before another will be automatically triggered at the end of a backup job. Automatic compaction can be a long-running process and may not be desirable to run after every single backup."); } }
        public static string AutoCompactIntervalShort { get { return LC.L("Minimum time between auto compactions"); } }
        public static string AutoVacuumIntervalLong { get { return LC.L("The minimum amount of time that must elapse after the last vacuum before another will be automatically triggered at the end of a backup job. Automatic vacuum can be a long-running process and may not be desirable to run after every single backup."); } }
        public static string AutoVacuumIntervalShort { get { return LC.L("Minimum time between auto vacuums"); } }
        public static string PerformRestoreTestAfterShort { get { return LC.L("Run a restore test after backups"); } }
        public static string PerformRestoreTestAfterLong { get { return LC.L("Runs a restore test as the last step of a backup when the previous restore test finished longer ago than this interval, so a sample of the backup is regularly restored from the remote destination and verified. The restore test is configured with the restore-test options. If not set, no restore test is run after backups."); } }
        public static string SecretProviderShort { get { return LC.L("Secret provider to use for reading credentials"); } }
        public static string SecretProviderLong(string toolname) { return LC.L("Configures a secret provider to use for reading credentials. Use the commandline tool {0} to test the provider and see supported options. This value is interpreted as an environment variable if it starts with '$' or begins and ends with '%'.", toolname); }
        public static string SecretProviderPatternShort { get { return LC.L("Pattern for secrets"); } }
        public static string SecretProviderPatternLong { get { return LC.L("Use this option to specify a pattern for secret provider options. The pattern is used to find values that are intended to be translated by the secret provider. Patterns are treated as a prefix, with support for braces."); } }
        public static string SecretProviderCacheShort { get { return LC.L("Cache rules for the secret provider"); } }
        public static string SecretProviderCacheLong { get { return LC.L("Use this option to set the allowed caching of credentials from the secret provider. Setting a cache level may reduce the security but allow the backups to continue despite provider outages."); } }
        public static string DisableSecretProviderShort { get { return LC.L("Disable secret providers"); } }
        public static string DisableSecretProviderLong { get { return LC.L("Use this option to disable secret providers. Setting \"regular\" ignores the configured secret provider, so no values are translated and the server-wide provider is not used for the operation. Setting \"default\" disables the default secret provider that is used to store the database encryption key. Setting \"all\" disables both."); } }

        public static string CPUIntensityShort { get { return LC.L("CPU intensity level"); } }
        public static string CPUIntensityLong { get { return LC.L("Set the CPU intensity level to limit CPU resource utilization. A higher number translates into a higher utilization budget. E.g. 10 would mean no restrictions. Must be an integer between 1-10."); } }

        public static string RemoteSyncJsonConfigShort { get { return LC.L("Remote synchronization configuration"); } }
        public static string RemoteSyncJsonConfigLong { get { return LC.L("JSON string or file path containing remote synchronization configuration. The configuration is an object with a \"destinations\" array, and optionally \"sync-on-warnings\". Each destination has a \"url\", and optionally: \"mode\" (inline, interval or counting), \"interval\", \"count\", \"sync-database-path\", \"dry-run\", \"force\", \"auto-create-folders\", \"backend-retries\", \"backend-retry-delay\" (milliseconds), \"backend-retry-with-exponential-backoff\", and \"dst-options\" and \"global-options\" (lists of key=value options for the destination)."); } }

        public static string RestoreCacheMaxShort { get { return LC.L("Maximum cache size for restoring files"); } }
        public static string RestoreCacheMaxLong { get { return LC.L($"Use this option to set the maximum size of the cache used for restoring files. The cache is used to store the data blocks that are downloaded from the remote storage. It assumes that the value is divisable by the block size, except for when it is 0, which disables the block cache."); } }
        public static string RestoreCacheEvictShort { get { return LC.L("Eviction ratio of the data block cache during restore"); } }
        public static string RestoreCacheEvictLong { get { return LC.L("Use this option to set the eviction ratio of the data block cache during restore. The eviction ratio is the percentage of the cache that is evicted when the cache is full. The default value is 50, which means that 50% of the cache is evicted when the cache is full."); } }
        public static string RestoreFileprocessorsShort { get { return LC.L("Number of concurrent FileProcessors processes used during restore"); } }
        public static string RestoreFileprocessorsLong { get { return LC.L("Use this option to set the number of concurrent FileProcessors processes used during restore. A FileProcessor processes one file at a time, and increasing the number of FileProcessors may improve restore performance."); } }
        public static string DisableFastDirectRestoreShort { get { return LC.L("Rebuild the full database for a restore without a local database"); } }
        public static string DisableFastDirectRestoreLong { get { return LC.L("A restore without a local database first builds a temporary database from the remote files. By default that database is built with only the information needed for the files being restored, and files with data that is no longer at the destination are reported while the other files are restored. Use this option to build the temporary database with the regular database rebuild instead, which reads the information for every file in the selected versions and takes longer. The option has no effect when a local database is used. The regular rebuild is always used when --restore-legacy is set."); } }
        public static string RestoreLegacyShort { get { return LC.L("Use legacy restore method"); } }
        public static string RestoreLegacyLong { get { return LC.L("Use this option to use the legacy restore method. The legacy restore method is slower than the new method, but may be more reliable in some cases."); } }
        public static string RestoreTempTablesOnDiskShort { get { return LC.L(@"Keep the temporary tables of a restore on disk"); } }
        public static string RestoreTempTablesOnDiskLong { get { return LC.L(@"A restore keeps a list of every file and block to restore in temporary tables, which are in memory by default. For millions of files they can use several gigabytes. Use this option to keep them in a file in the temporary folder instead. This uses less memory, but the restore can be slower."); } }
        public static string RestoreFilesModifiedAfterShort { get { return LC.L(@"Restore only files modified after a point in time"); } }
        public static string RestoreFilesModifiedAfterLong { get { return LC.L(@"Use this option to restore only the files that were modified at or after a point in time, according to the modification time stored in the backup. Older files are not restored, and are not read or checked in the restore target. Folders and symbolic links are restored as usual. The value can be a date, such as 2026-01-01, or an interval back from now, such as 1M."); } }
        public static string RestoreAllFilesShort { get { return LC.L(@"Restore all targeted versions into timestamp folders"); } }
        public static string RestoreAllFilesLong(string restorepathoptionname) => LC.L(@$"Use this option to restore every targeted backup version, instead of just the most recent matching one. Each version is restored into its own subfolder below the restore target, named with the backup timestamp (e.g. 20241224-130255). When set to ""{RestoreAllFilesMode.True}"", all (non-filtered) files are restored in every version. When set to ""{RestoreAllFilesMode.Unique}"", subsequent versions skip any file whose content (file hash) was already restored in a previous version. Setting this to ""{RestoreAllFilesMode.False}"" is the same as not setting the option. This option requires --{restorepathoptionname} to be set.");
        public static string RestorePreallocateSizeShort { get { return LC.L("Preallocate size of restored files"); } }
        public static string RestorePreallocateSizeLong { get { return LC.L("Use this option to toggle whether to set the size of the restored files before they are written to disk. This can help to reduce fragmentation and improve performance on some filesystems."); } }
        public static string RestoreVolumeCacheHintShort { get { return LC.L("Hints to the desired maximum size of the restore volume cache"); } }
        public static string RestoreVolumeCacheHintLong { get { return LC.L("Use this option to hint the maximum desired size of the restore volume cache. The restore volume cache is used to store the volumes from the remote storage on local disk. When this number is exceeded, the client tries to evict the least recently used volume(s). This means that the number of volumes kept on disk can exceed this value if they are still being downloaded or are in use. A bare number is interpreted as megabytes. When left unset, the cache is unlimited and disk-space-aware eviction is used instead (see restore-volume-cache-min-free). Set to 0 to disable caching entirely."); } }
        public static string RestoreVolumeCacheMinFreeShort { get { return LC.L("Minimum free disk space to maintain in the temp directory during restore"); } }
        public static string RestoreVolumeCacheMinFreeLong { get { return LC.L("When restore-volume-cache-hint is unset (unlimited mode), the restore volume cache evicts least-recently-used volumes whenever the free space in the temp directory drops below this value. The default is 1gb. A bare number is interpreted as gigabytes. Has no effect when restore-volume-cache-hint is set to a specific size or to 0."); } }
        public static string RestoreVolumeDecompressorsShort { get { return LC.L("Number of concurrent FileDecompressor processes used during restore"); } }
        public static string RestoreVolumeDecompressorsLong { get { return LC.L("Use this option to set the number of concurrent FileDecompressor processes used during restore. A FileDecompressor processes one volume at a time, and increasing the number of FileDecompressors may improve restore performance if the bottleneck is decompression."); } }
        public static string RestoreVolumeDecryptorsShort { get { return LC.L("Number of concurrent FileDecryptor processes used during restore"); } }
        public static string RestoreVolumeDecryptorsLong { get { return LC.L("Use this option to set the number of concurrent FileDecryptor processes used during restore. A FileDecryptor processes one volume at a time, and increasing the number of FileDecryptors may improve restore performance if the bottleneck is decryption."); } }
        public static string RestoreVolumeDownloadersShort { get { return LC.L("Number of concurrent FileDownloader processes used during restore"); } }
        public static string RestoreVolumeDownloadersLong { get { return LC.L("Use this option to set the number of concurrent FileDownloader processes used during restore. A FileDownloader processes one volume at a time, and increasing the number of FileDownloaders may improve restore performance if the bottleneck is downloading. When this option is not set and the destination is a local folder, which is often an external hard disk, one FileDownloader is used."); } }
        public static string RestoreChannelBufferSizeShort { get { return LC.L("Size of buffers of the channels used during restore"); } }
        public static string RestoreChannelBufferSizeLong { get { return LC.L("Use this option to set the size of the buffers of the channels used during restore. The buffers are used to allow for better asynchronous communication between the processes in the restore flow. Increasing the buffer size may improve restore performance."); } }
        public static string AllowRestoreOutsideTargetDirectoryShort { get { return LC.L("Allow restore outside target directory"); } }
        public static string AllowRestoreOutsideTargetDirectoryLong { get { return LC.L("Use this option to allow the restore process to write files outside the target directory. This is normally disabled to prevent path traversal attacks, but can be enabled if you need to restore files to a location outside the target directory (e.g. via symlinks)."); } }
        public static string InternalProfilingShort { get { return LC.L("Enable internal profiling"); } }
        public static string InternalProfilingLong { get { return LC.L("Use this option to enable internal profiling. Profiling is used to measure the performance of the internal code. The profiling data is written to the log file and can be used to identify performance bottlenecks."); } }
        public static string IgnoreUpdateIfVersionExistsShort { get { return LC.L("Ignore update if version exists"); } }
        public static string IgnoreUpdateIfVersionExistsLong { get { return LC.L("Use this option to ignore the update if the version already exists. This can be used to avoid errors if asking to update the database with a version that already exists."); } }
        public static string DisablephotohandlingShort { get { return LC.L("Disable special handling for photo libraries on MacOS"); } }
        public static string DisablephotohandlingLong { get { return LC.L("Use this option to disable special handling for photo libraries on MacOS. By default, {AppName} will attempt to read the contents of photo libraries and back up the individual photos instead of the on-disk library contents itself. This option disables that behavior and backs up the library as a regular folder."); } }
        public static string MacosphotoslibrarypathShort { get { return LC.L("Path to the Photos library"); } }
        public static string MacosphotoslibrarypathLong { get { return LC.L("Use this option to specify the path to the Photos library on MacOS. This option is only relevant if the Photos library is not in the default location."); } }
        public static string RepairRefreshLockInfoShort { get { return LC.L("Refresh lock information during repair"); } }
        public static string RepairRefreshLockInfoLong { get { return LC.L("Use this option to refresh the object lock expiration information from the backend during a repair operation. This will query the backend for the current lock status of each remote volume and update the local database accordingly. If the backend does not support locking, this option will be ignored."); } }
        public static string RefreshLockInfoCompleteShort { get { return LC.L("Perform a complete refresh of lock information"); } }
        public static string RefreshLockInfoCompleteLong { get { return LC.L("Use this option to perform a complete refresh of lock information from the backend. This will query the backend for the current lock status of each remote volume and update the local database accordingly. If this option is not specified, only the lock information for the remote volumes with no lock information will be refreshed."); } }
        public static string SyncRecheckShort { get { return LC.L("Force remote recheck"); } }
        public static string SyncRecheckLong { get { return LC.L("Forces a full remote listing to rebuild the local sync cache"); } }
        public static string SyncMaxDepthShort { get { return LC.L("Limit the folder depth"); } }
        public static string SyncMaxDepthLong { get { return LC.L("The number of folder levels below each source folder that are synchronized. With zero only the files directly in the source folder are synchronized, and no sub-folder is read or created on the destination. If not set, all levels are synchronized."); } }
        public static string SyncThenDeleteShort { get { return LC.L("Delete orphaned files and folders"); } }
        public static string SyncThenDeleteLong { get { return LC.L("Deletes files and folders on the remote that no longer exist locally. A folder is deleted with everything in it. Files and folders that a filter excludes are not deleted. Has no effect with --sync-remote-state=BlindlyUpload."); } }
        public static string SyncVerifyHashShort { get { return LC.L("Verify file hashes"); } }
        public static string SyncVerifyHashLong { get { return LC.L("Verifies file content using SHA-256 hashes when size and time match"); } }
        public static string SyncKeepModificationTimeShort { get { return LC.L("Keep file modification times"); } }
        public static string SyncKeepModificationTimeLong { get { return LC.L("Use this option to give the uploaded files the modification time of the local files, instead of the time of the upload. This works with destinations that can set the time: a local folder, and WebDAV servers that accept the X-OC-Mtime header, such as Nextcloud and ownCloud. Other destinations keep the time of the upload."); } }
        public static string SyncRemoteStateShort { get { return LC.L("Remote state source"); } }
        public static string SyncRemoteStateLong { get { return LC.L($"Controls how the sync operation determines the remote state of each folder: '{SyncRemoteState.UseRemoteState}' enumerates the remote destination per folder (safest, one listing per folder), '{SyncRemoteState.UseLocalState}' uses the local database and assumes it is up to date (faster, no extra listings), '{SyncRemoteState.BlindlyUpload}' uploads every local file unconditionally without checking remote state (fastest, deletes are skipped with a warning)."); } }
        public static string SyncSnapshotFoldersShort { get { return LC.L("Write each run into a dated snapshot folder"); } }
        public static string SyncSnapshotFoldersLong(string thenDeleteOption, string keepOption, string disableHardlinksOption) { return LC.L(@"Use this option to write each sync run into its own folder below the destination, named after the UTC start time of the run (yyyy-MM-ddTHHmmssZ). Every snapshot folder holds a complete copy of the source and can be browsed directly. Unchanged files are hard linked from the previous snapshot when the destination supports it, otherwise they are copied again; use --{2} to always copy them. A marker file in the destination root names the latest completed snapshot. The --{0} option has no effect in this mode, because each snapshot starts empty; use --{1} to remove old snapshots.", thenDeleteOption, keepOption, disableHardlinksOption); }
        public static string SyncSnapshotDisableHardlinksShort { get { return LC.L("Copy unchanged files into each snapshot"); } }
        public static string SyncSnapshotDisableHardlinksLong(string snapshotOption) { return LC.L(@"Use this option together with --{0} to copy unchanged files into each snapshot folder instead of hard linking them from the previous snapshot. Every snapshot then holds its own copy of every file, which takes more space and time but means that changing a file in one snapshot never changes it in another.", snapshotOption); }
        public static string SyncKeepSnapshotsShort { get { return LC.L("Number of snapshot folders to keep"); } }
        public static string SyncKeepSnapshotsLong(string snapshotOption) { return LC.L(@"Use this option together with --{0} to set how many snapshot folders are kept. After a successful run the oldest snapshot folders beyond this number are deleted. Zero keeps all snapshot folders.", snapshotOption); }
        public static string EnableAdsBackupShort { get { return LC.L("Enable backup of NTFS alternate data streams"); } }
        public static string EnableAdsBackupLong { get { return LC.L("Use this option to enable backup of NTFS alternate data streams (ADS). This is a Windows-only feature that allows backing up hidden data attached to files."); } }
        public static string DisableAdsRestoreShort { get { return LC.L("Disable restore of NTFS alternate data streams"); } }
        public static string DisableAdsRestoreLong { get { return LC.L("Use this option to skip restoring NTFS alternate data streams (ADS) during a restore operation. The main file content will still be restored."); } }
        public static string AllowPathsInLogMessagesShort { get { return LC.L("Allow paths in log messages"); } }
        public static string AllowPathsInLogMessagesLong { get { return LC.L("Use this option to allow paths to be included in log messages sent to remote servers. By default, paths are redacted to protect sensitive information."); } }
        public static string ReducedReportingShort { get { return LC.L("Reduce reports to log message ids"); } }
        public static string ReducedReportingLong { get { return LC.L("Use this option when the machine processes confidential or protected information. Every report leaving the machine (HTTP, email, XMPP, Telegram, the run-script result file, live status reports and the usage reporter) then carries log message ids, counters and dates only: no message text, arguments, exception messages, paths or file names. Bug reports cannot be created while the option is set."); } }

        public static string RestoreTestModeShort { get { return LC.L(@"How the restore test sample is chosen"); } }
        public static string RestoreTestModeLong(string countoption, string percentoption, string windowoption) => LC.L(@$"Selects which files the restore test restores and verifies. ""{RestoreTestMode.RandomFiles}"" picks the number of random files given by --{countoption}. ""{RestoreTestMode.RandomSize}"" picks random files until the percentage of the backup size given by --{percentoption} is reached. ""{RestoreTestMode.Full}"" tests every file in the version. ""{RestoreTestMode.Rolling}"" prefers files that have not been verified recently, so every file is tested at least once per --{windowoption}.");
        public static string RestoreTestSampleCountShort { get { return LC.L(@"Number of files to test"); } }
        public static string RestoreTestSampleCountLong => LC.L(@$"The number of files to restore and verify when the restore test mode is ""{RestoreTestMode.RandomFiles}"" or ""{RestoreTestMode.Rolling}"".");
        public static string RestoreTestSamplePercentShort { get { return LC.L(@"Percentage of the backup size to test"); } }
        public static string RestoreTestSamplePercentLong => LC.L(@$"The percentage (0-100) of the total backup size to restore and verify when the restore test mode is ""{RestoreTestMode.RandomSize}"".");
        public static string RestoreTestRollingWindowShort { get { return LC.L(@"Window for the rolling restore test"); } }
        public static string RestoreTestRollingWindowLong => LC.L(@$"The period within which every file should be verified when the restore test mode is ""{RestoreTestMode.Rolling}"". Files verified longer ago than this are picked first.");
        public static string RestoreTestVersionShort { get { return LC.L(@"Backup version to test"); } }
        public static string RestoreTestVersionLong(string versionoption) { return LC.L(@"The backup version to restore from, where 0 is the newest version. If not set, the first value of --{0} is used when present, otherwise the newest version is tested.", versionoption); }
        public static string RestoreTestRecreateDatabaseShort { get { return LC.L(@"Recreate the database from the remote destination"); } }
        public static string RestoreTestRecreateDatabaseLong { get { return LC.L(@"Rebuilds the local database into a temporary file from the remote destination before restoring, so the test does not rely on the existing local database. If not set, the existing local database is used, and a temporary database is only rebuilt when no usable local database exists. The real local database is never replaced."); } }
        public static string RestoreTestCompareSourceShort { get { return LC.L(@"Compare restored files with the source"); } }
        public static string RestoreTestCompareSourceLong { get { return LC.L(@"After verifying the restored files, also compare them with the live source files. A source file is only compared if it still exists and has the same size and modification time as when it was backed up. Differences are reported as warnings."); } }
        public static string RestoreTestVerifyMetadataShort { get { return LC.L(@"Verify restored metadata"); } }
        public static string RestoreTestVerifyMetadataLong { get { return LC.L(@"Also verify that the modification time of each restored file matches the time recorded in the backup, where the platform supports it."); } }
        public static string RestoreTestMaxDownloadSizeShort { get { return LC.L(@"Maximum amount of data to download"); } }
        public static string RestoreTestMaxDownloadSizeLong { get { return LC.L(@"The maximum amount of data the restore test may download from the remote destination. The download size is estimated before the restore starts, and the test stops with a budget exceeded result if the estimate or the actual download exceeds this limit. Unlimited if not set."); } }
        public static string RestoreTestMaxRuntimeShort { get { return LC.L(@"Maximum runtime"); } }
        public static string RestoreTestMaxRuntimeLong { get { return LC.L(@"The maximum time the restore test may run. The test stops with a budget exceeded result if the limit is exceeded. Unlimited if not set."); } }
        public static string RestoreTestTempPathShort { get { return LC.L(@"Scratch folder for the restore test"); } }
        public static string RestoreTestTempPathLong(string tempdiroption) { return LC.L(@"The folder where the restore test places the restored files and the temporary database. The folder must be writable and have enough free space for the sample. If not set, the folder given by --{0} or the system temporary folder is used.", tempdiroption); }
        public static string RestoreTestSeedShort { get { return LC.L(@"Seed for sample selection"); } }
        public static string RestoreTestSeedLong { get { return LC.L(@"The seed used when picking the random sample, so a run can be reproduced. A random seed is used if not set, and the seed used is reported in the result."); } }
        public static string RestoreTestIncludeShort { get { return LC.L(@"Include files in the restore test"); } }
        public static string RestoreTestIncludeLong(string separator) { return LC.L(@"Limits the files the restore test can pick to those matching the filter. Uses the standard filter syntax; multiple filters can be separated with ""{0}"".", separator); }
        public static string RestoreTestExcludeShort { get { return LC.L(@"Exclude files from the restore test"); } }
        public static string RestoreTestExcludeLong(string separator) { return LC.L(@"Excludes files matching the filter from the restore test. Uses the standard filter syntax; multiple filters can be separated with ""{0}"".", separator); }
        public static string RestoreTestInvalidPercentError(string value) { return LC.L(@"The restore test sample percentage must be a number between 0 and 100, got: {0}", value); }
        public static string RestoreTestInvalidVersionError(string value) { return LC.L(@"The restore test version must be a non-negative number, got: {0}", value); }
        public static string RestoreTestInvalidSeedError(string value) { return LC.L(@"The restore test seed must be an integer, got: {0}", value); }
    }

    internal static class Common
    {
        public static string InvalidCryptoSystem(string algorithm) { return LC.L(@"The cryptolibrary does not support re-usable transforms for the hash algorithm {0}", algorithm); }
        public static string InvalidHashAlgorithm(string algorithm) { return LC.L(@"The cryptolibrary does not support the hash algorithm {0}", algorithm); }
        public static string PassphraseChangeUnsupported { get { return LC.L(@"The passphrase cannot be changed for an existing backup"); } }
        public static string SnapshotFailedError(string message, bool seemsToHavePermissions, bool needsVisualCRedist)
        {
            if (needsVisualCRedist)
                return seemsToHavePermissions
                    ? LC.L(@"Failed to create a snapshot. The snapshot provider requires the Microsoft Visual C++ Redistributable, which does not appear to be installed. Please install the latest Visual C++ Redistributable. Error message: {0}", message)
                    : LC.L(@"Failed to create a snapshot. The process seems to not have the necessary permissions and the Microsoft Visual C++ Redistributable is not installed. Error message: {0}", message);

            return seemsToHavePermissions
                ? LC.L(@"Failed to create a snapshot. The process appears to have the necessary permissions, but the snapshot failed anyway. Error message: {0}", message)
                : LC.L(@"Failed to create a snapshot. This may be caused by insufficient permissions. Try running {AppName} with elevated privileges. Error message: {0}", message);
        }
        public static string BackupReadNotAvailable { get { return LC.L(@"Failed to activate BackupRead as the current process does not have sufficient permissions"); } }
        /// <summary>
        /// The message for a remote volume whose compression module cannot be loaded.
        /// 7z volumes get their own message, as 7z was removed and the files can only be converted with an older release.
        /// </summary>
        /// <param name="module">The compression module named by the file</param>
        /// <param name="filename">The name of the remote volume</param>
        public static string CompressionModuleNotLoaded(string module, string filename)
            => string.Equals(module, "7z", StringComparison.OrdinalIgnoreCase)
                ? LC.L(@"The file {0} is compressed with 7z, which Duplicati no longer reads: 7z was removed in version 2.1.0.2. Recompress the 7z files to zip with the ""recompress"" command of the RecoveryTool in Duplicati 2.0.8.1, the last release with 7z, then run the operation again.", filename)
                : LC.L(@"Failed to load compression module: {0}", module);
    }

    internal static class BackendMananger
    {
        public static string EncryptionModuleNotFound(string name) { return LC.L(@"The encryption module {0} was not found", name); }
    }

}
