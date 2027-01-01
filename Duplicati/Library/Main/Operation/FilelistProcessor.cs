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
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Duplicati.Library.Interface;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.Main.Operation
{
    internal static class FilelistProcessor
    {
        /// <summary>
        /// The approach to take when verifying the filelist
        /// </summary>
        public enum VerifyMode
        {
            /// <summary>
            /// Just verify the list, do not repair partials
            /// </summary>
            VerifyOnly,
            /// <summary>
            /// Verify the list and fail if there are partials
            /// </summary>
            VerifyStrict,
            /// <summary>
            /// Verify the list and repair partials
            /// </summary>
            VerifyAndClean,
            /// <summary>
            /// Force a verification and repair, even if the last operation was successful
            /// </summary>
            VerifyAndCleanForced
        }


        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(FilelistProcessor));

        /// <summary>
        /// Helper method that verifies uploaded volumes and updates their state in the database.
        /// Throws an error if there are issues with the remote storage.
        /// </summary>
        /// <param name="backendManager"> The backend manager instance to use.</param>
        /// <param name="database">The database to compare with.</param>
        /// <param name="dryrun">If true, no changes will be made.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>A task that completes when the verification is done.</returns>
        public static async Task VerifyLocalListAsync(IBackendManager backendManager, LocalDatabase database, bool dryrun, CancellationToken cancellationToken)
        {
            var locallist = database.GetRemoteVolumesAsync(cancellationToken);
            await foreach (var i in locallist.ConfigureAwait(false))
            {
                switch (i.State)
                {
                    case RemoteVolumeState.Uploaded:
                    case RemoteVolumeState.Verified:
                    case RemoteVolumeState.Deleted:
                        break;

                    case RemoteVolumeState.Temporary:
                    case RemoteVolumeState.Deleting:
                    case RemoteVolumeState.Uploading:
                        try
                        {
                            if (dryrun)
                            {
                                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteFile", "Would delete file: {0}", i.Name);
                            }
                            else
                            {
                                Logging.Log.WriteInformationMessage(LOGTAG, "RemovingStaleFile", "Removing remote file listed as {0}: {1}", i.State, i.Name);
                                await backendManager.DeleteAsync(i.Name, i.Size, true, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logging.Log.WriteWarningMessage(LOGTAG, "DeleteFileFailed", ex, "Failed to erase file {0}, treating as deleted: {1}", i.Name, ex.Message);
                        }

                        break;

                    default:
                        Logging.Log.WriteWarningMessage(LOGTAG, "UnknownFileState", null, "Unknown state for remote file listed as {0}: {1}", i.State, i.Name);
                        break;
                }

                await backendManager.WaitForEmptyAsync(database, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Helper method that verifies uploaded volumes and updates their state in the database.
        /// Throws an error if there are issues with the remote storage.
        /// </summary>
        /// <param name="backend">The backend instance to use.</param>
        /// <param name="options">The options used.</param>
        /// <param name="database">The database to compare with.</param>
        /// <param name="backendWriter">The backend writer to use.</param>
        /// <param name="latestVolumesOnly">True if only the latest volumes should be verified.</param>
        /// <param name="verifyMode">The mode to use for verification.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>An awaitable task.</returns>
        public static async Task VerifyRemoteListAsync(IBackendManager backend, Options options, LocalDatabase database, IBackendWriter backendWriter, bool latestVolumesOnly, VerifyMode verifyMode, CancellationToken cancellationToken)
        {
            if (!options.NoBackendverification)
            {
                LocalBackupDatabase backupDatabase =
                    await LocalBackupDatabase.CreateAsync(database, options, null, cancellationToken)
                        .ConfigureAwait(false);

                IEnumerable<string> protectedFiles = await backupDatabase
                    .GetTemporaryFilelistVolumeNamesAsync(latestVolumesOnly, cancellationToken)
                    .ConfigureAwait(false);

                await VerifyRemoteListAsync(backend, options, database, backendWriter, protectedFiles, [], logErrors: true, verifyMode: verifyMode, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Helper method that verifies uploaded volumes and updates their state in the database.
        /// Throws an error if there are issues with the remote storage.
        /// </summary>
        /// <param name="backend">The backend instance to use.</param>
        /// <param name="options">The options used.</param>
        /// <param name="database">The database to compare with.</param>
        /// <param name="log">The log instance to use.</param>
        /// <param name="protectedFiles">Filenames that should be exempted from deletion.</param>
        /// <param name="strictExcemptFiles">Filenames that should be exempted from strict verification.</param>
        /// <param name="logErrors">Disable the logging of errors to prevent spamming the log; exceptions will be thrown regardless.</param>
        /// <param name="verifyMode">The mode to use for verification.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>An awaitable task.</returns>
        public static async Task VerifyRemoteListAsync(IBackendManager backend, Options options, LocalDatabase database, IBackendWriter log, IEnumerable<string>? protectedFiles, IEnumerable<string>? strictExcemptFiles, bool logErrors, VerifyMode verifyMode, CancellationToken cancellationToken)
        {
            var tp = await RemoteListAnalysisAsync(backend, options, database, log, protectedFiles, strictExcemptFiles, verifyMode, cancellationToken).ConfigureAwait(false);
            long extraCount = 0;
            long missingCount = 0;

            foreach (var n in tp.ExtraVolumes)
            {
                // Parsed from a listed file, so the file is set
                Logging.Log.WriteWarningMessage(LOGTAG, "ExtraUnknownFile", null, "Extra unknown file: {0}", n.File!.Name);
                extraCount++;
            }

            foreach (var n in tp.MissingVolumes)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "MissingFile", null, "Missing file: {0}", n.Name);
                missingCount++;
            }

            if (extraCount > 0)
            {
                // A backup version newer than any the database knows means the database is behind the
                // destination. Repair would refuse to delete them (RemoteFilesNewerThanLocalDatabase),
                // so pointing to it only sends the user to another error; recreating the database is the way out.
                var newestLocal = await database.FilesetTimesAsync(cancellationToken)
                    .Select(x => (DateTime?)x.Value.ToUniversalTime())
                    .MaxAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var newestExtra = tp.ExtraVolumes
                    .Where(x => x.FileType == RemoteVolumeType.Files)
                    .Select(x => (DateTime?)x.Time.ToUniversalTime())
                    .Max();

                // A database that knows no remote files is new or was deleted, and repair recreates it
                // from the destination instead of deleting anything, so the message can say that
                var databaseIsEmpty = !await database.GetRemoteVolumesAsync(cancellationToken)
                    .AnyAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var s = databaseIsEmpty
                    ? string.Format("Found {0} remote files, but the local database is empty. This usually means that the local database was deleted or is missing, for example after importing the backup configuration on another machine. It can also be caused by pointing a new backup to a destination folder that another backup uses, which is not supported. If the files belong to this backup, run repair to recreate the local database from the remote files, or set --{1} to do so automatically before a backup. No remote files are deleted by this. If the files belong to another backup, use a different destination folder or set a different --{2}.", extraCount, "auto-recreate-missing-db", "prefix")
                    : newestLocal.HasValue && newestExtra.HasValue && newestExtra.Value > newestLocal.Value
                    ? string.Format("Found {0} remote files that are not recorded in local storage, including a backup version from {1} that is newer than the newest version in the local database ({2}). This usually means that the local database is outdated, for example because it was recreated or restored before the latest backup ran. It can also be caused by having two backups sharing a destination folder which is not supported. Do not delete the unknown files, as they may hold the newest backup. If only this backup uses the folder, delete the local database and run repair to recreate it from the remote files.", extraCount, newestExtra.Value.ToLocalTime(), newestLocal.Value.ToLocalTime())
                    : string.Format("Found {0} remote files that are not recorded in local storage. This can be caused by having two backups sharing a destination folder which is not supported. It can also be caused by restoring an old database. If you are certain that only one backup uses the folder and you have the most updated version of the database, you can use repair to delete the unknown files.", extraCount);
                if (logErrors)
                    Logging.Log.WriteErrorMessage(LOGTAG, "ExtraRemoteFiles", null, s);
                throw new RemoteListVerificationException(s, "ExtraRemoteFiles");
            }

            ISet<string> doubles;
            // Parsed from a listed file, so the file is set
            Library.Utility.Utility.GetUniqueItems(tp.ParsedVolumes.Select(x => x.File!.Name), options.CaseInsensitiveRemote ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal, out doubles);

            if (doubles.Count > 0)
            {
                var s = string.Format("Found remote files reported as duplicates, either the backend module is broken or you need to manually remove the extra copies.\nThe following files were found multiple times: {0}", string.Join(", ", doubles));
                if (logErrors)
                    Logging.Log.WriteErrorMessage(LOGTAG, "DuplicateRemoteFiles", null, s);
                throw new RemoteListVerificationException(s, "DuplicateRemoteFiles");
            }

            if (missingCount > 0)
            {
                string s;
                if (!tp.BackupPrefixes.Contains(options.Prefix) && tp.BackupPrefixes.Length > 0)
                    s = string.Format("Found {0} files that are missing from the remote storage, and no files with the backup prefix {1}, but found the following backup prefixes: {2}", missingCount, options.Prefix, string.Join(", ", tp.BackupPrefixes));
                else if (!tp.ParsedVolumes.Any())
                    // Avoid the text "please run repair", as the user interface shows a repair button for it
                    s = string.Format("Found no files from this backup at the destination, but the local database lists {0} files. Check that the destination url and folder are correct and that the storage is available.", missingCount);
                else
                    s = string.Format("Found {0} files that are missing from the remote storage, please run repair", missingCount);

                if (logErrors)
                    Logging.Log.WriteErrorMessage(LOGTAG, "MissingRemoteFiles", null, s);
                throw new RemoteListVerificationException(s, "MissingRemoteFiles");
            }
        }

        public struct RemoteAnalysisResult
        {
            public IEnumerable<Volumes.IParsedVolume> ParsedVolumes;
            public IEnumerable<Volumes.IParsedVolume> ExtraVolumes;
            public IEnumerable<Volumes.IParsedVolume> OtherVolumes;
            public IEnumerable<RemoteVolumeEntry> MissingVolumes;
            public IEnumerable<RemoteVolumeEntry> VerificationRequiredVolumes;
            public StringComparer FilenameComparer;

            public string[] BackupPrefixes { get { return ParsedVolumes.Union(ExtraVolumes).Union(OtherVolumes).Select(x => x.Prefix).Distinct(FilenameComparer ?? StringComparer.Ordinal).ToArray(); } }
        }

        /// <summary>
        /// Creates a temporary verification file.
        /// </summary>
        /// <returns>The verification file.</returns>
        /// <param name="db">The database instance</param>
        /// <param name="stream">The stream to write to</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        public static void CreateVerificationFile(LocalDatabase db, System.IO.StreamWriter stream, CancellationToken cancellationToken)
        {
            var s = new Newtonsoft.Json.JsonSerializer();
            s.Serialize(stream,
                db.GetRemoteVolumesAsync(cancellationToken)
                    .Where(x => x.State != RemoteVolumeState.Temporary)
                    .ToBlockingEnumerable()
                    .Cast<IRemoteVolume>()
                    .ToArray()
            );
        }

        /// <summary>
        /// Uploads the verification file.
        /// </summary>
        /// <param name="backendManager">The backend manager instance to use.</param>
        /// <param name="options">The options to use.</param>
        /// <param name="db">The attached database.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>A task that completes when the upload is done.</returns>
        public static async Task UploadVerificationFileAsync(IBackendManager backendManager, Options options, LocalDatabase db, CancellationToken cancellationToken)
        {
            using (var tempfile = new Library.Utility.TempFile())
            {
                var remotename = options.Prefix + "-verification.json";
                await using (var stream = new System.IO.StreamWriter(tempfile, false, System.Text.Encoding.UTF8))
                    CreateVerificationFile(db, stream, cancellationToken);

                if (options.Dryrun)
                {
                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldUploadVerificationFile", "Would upload verification file: {0}, size: {1}", remotename, Library.Utility.Utility.FormatSizeString(new System.IO.FileInfo(tempfile).Length));
                }
                else
                {
                    await backendManager.PutFileUnencryptedAsync(remotename, tempfile, cancellationToken).ConfigureAwait(false);
                    await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Lists the remote files, and lists them again while a volume that was uploaded but not yet
        /// seen in a listing is not in the list, as some destinations list a new file only after a while.
        /// The listing is tried once more for each of the configured retries, with the retry delay between;
        /// a volume that is still not listed after that is reported as missing by the caller.
        /// </summary>
        /// <param name="backendManager">The backend manager instance to use.</param>
        /// <param name="options">The options used.</param>
        /// <param name="database">The database with the uploaded volumes.</param>
        /// <param name="filenameComparer">The comparer for remote file names.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>The last listing of the remote files.</returns>
        private static async Task<IEnumerable<IFileEntry>> ListUntilUploadedVolumesAreFoundAsync(IBackendManager backendManager, Options options, LocalDatabase database, StringComparer filenameComparer, CancellationToken cancellationToken)
        {
            var rawlist = await backendManager.ListAsync(null, cancellationToken).ConfigureAwait(false);

            // A volume in the uploaded state has been uploaded, but not yet seen in a listing
            var uploaded = await database.GetRemoteVolumesAsync(cancellationToken)
                .Where(x => x.State == RemoteVolumeState.Uploaded)
                .Select(x => x.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            for (var attempt = 1; uploaded.Count > 0 && attempt <= options.NumberOfRetries; attempt++)
            {
                var listed = rawlist.Select(x => x.Name).ToHashSet(filenameComparer);
                var notListed = uploaded.Where(x => !listed.Contains(x)).ToList();
                if (notListed.Count == 0)
                    break;

                var delay = Library.Utility.Utility.GetRetryDelay(options.RetryDelay, attempt, options.RetryWithExponentialBackoff);
                Logging.Log.WriteInformationMessage(LOGTAG, "UploadedFileNotListed", "The listing does not have {0} uploaded file(s), such as {1}; listing again in {2} (attempt {3} of {4})", notListed.Count, notListed[0], delay, attempt, options.NumberOfRetries);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                rawlist = await backendManager.ListAsync(null, cancellationToken).ConfigureAwait(false);
            }

            return rawlist;
        }

        /// <summary>
        /// Helper method that verifies uploaded volumes and updates their state in the database.
        /// Throws an error if there are issues with the remote storage.
        /// </summary>
        /// <param name="backendManager">The backend manager instance to use.</param>
        /// <param name="options">The options used.</param>
        /// <param name="database">The database to compare with.</param>
        /// <param name="log">The log instance to use.</param>
        /// <param name="protectedFiles">Filenames that should be exempted from deletion.</param>
        /// <param name="strictExcemptFiles">Filenames that should be exempted from strict verification.</param>
        /// <param name="verifyMode">The mode to use for verification.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>A task that when awaited contains the analysis result.</returns>
        public static async Task<RemoteAnalysisResult> RemoteListAnalysisAsync(IBackendManager backendManager, Options options, LocalDatabase database, IBackendWriter log, IEnumerable<string>? protectedFiles, IEnumerable<string>? strictExcemptFiles, VerifyMode verifyMode, CancellationToken cancellationToken)
        {
            // If the last operation completed, no cleanup should be required
            if (verifyMode == VerifyMode.VerifyAndClean && !await database.TerminatedWithActiveUploadsAsync(cancellationToken).ConfigureAwait(false))
                verifyMode = VerifyMode.VerifyStrict;

            // Force cleanup should set the mode to cleanup
            if (verifyMode == VerifyMode.VerifyAndCleanForced)
                verifyMode = VerifyMode.VerifyAndClean;

            var filenameComparer = options.CaseInsensitiveRemote ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var rawlist = await ListUntilUploadedVolumesAreFoundAsync(backendManager, options, database, filenameComparer, cancellationToken).ConfigureAwait(false);
            var lookup = new Dictionary<string, Volumes.IParsedVolume>(filenameComparer);
            protectedFiles = protectedFiles ?? [];
            strictExcemptFiles = strictExcemptFiles ?? [];
            var protectedFileSet = protectedFiles.ToHashSet(filenameComparer);
            var strictExcemptFileSet = strictExcemptFiles.ToHashSet(filenameComparer);

            // Parity companion files parse as their owning data volume (with IsParity set).
            // They are not tracked in the database and are managed opportunistically, so
            // they must be excluded from the data-volume reconciliation lists below,
            // otherwise they would be flagged as extra and deleted.
            var remotelist = (from n in rawlist
                              let p = Volumes.VolumeBase.ParseFilename(n, options.CaseInsensitiveRemote)
                              where p != null && !p.IsParity && filenameComparer.Equals(p.Prefix, options.Prefix)
                              select p).ToList();

            var otherlist = (from n in rawlist
                             let p = Volumes.VolumeBase.ParseFilename(n, options.CaseInsensitiveRemote)
                             where p != null && !p.IsParity && !filenameComparer.Equals(p.Prefix, options.Prefix)
                             select p).ToList();

            var unknownlist = (from n in rawlist
                               let p = Volumes.VolumeBase.ParseFilename(n, options.CaseInsensitiveRemote)
                               where p == null
                               select n).ToList();

            var filesets = (from n in remotelist
                            where n.FileType == RemoteVolumeType.Files
                            orderby n.Time descending
                            select n).ToList();

            log.KnownFileCount = remotelist.Count;
            log.KnownFilesets = filesets.Count;
            // Parsed from a listed file, so the file is set
            long knownFileSize = remotelist.Select(x => Math.Max(0, x.File!.Size)).Sum();
            log.KnownFileSize = knownFileSize;
            log.UnknownFileCount = unknownlist.Count;
            log.UnknownFileSize = unknownlist.Select(x => Math.Max(0, x.Size)).Sum();
            log.BackupListCount = await database
                .FilesetTimesAsync(cancellationToken)
                .CountAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            log.LastBackupDate = filesets.Count == 0 ? new DateTime(0) : filesets[0].Time.ToLocalTime();

            await CheckQuotaAsync(backendManager, options, log, knownFileSize).ConfigureAwait(false);

            foreach (var s in remotelist)
                // Parsed from a listed file, so the file is set
                lookup[s.File!.Name] = s;

            var missing = new List<RemoteVolumeEntry>();
            var missingHash = new List<Tuple<long, RemoteVolumeEntry>>();
            var temporaryAndDeletedVolumes = new HashSet<string>(filenameComparer);
            var missingUploadingVolumes = new HashSet<string>(filenameComparer);
            var protectedVolumes = new HashSet<string>(filenameComparer);

            await foreach (var e in database.DuplicateRemoteVolumesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (e.Value == RemoteVolumeState.Uploading || e.Value == RemoteVolumeState.Temporary)
                    await database
                        .UnlinkRemoteVolumeAsync(e.Key, e.Value, cancellationToken)
                        .ConfigureAwait(false);
                else
                    throw new RemoteListVerificationException(string.Format("The remote volume {0} appears in the database with state {1} and a deleted state, cannot continue", e.Key, e.Value.ToString()), "AmbiguousStateRemoteFiles");
            }

            var locallist = database.GetRemoteVolumesAsync(cancellationToken);
            await foreach (var i in locallist.ConfigureAwait(false))
            {
                var remoteFound = lookup.TryGetValue(i.Name, out var r);
                // Found in the remote listing, so the volume and its file are set
                var correctSize = remoteFound && i.Size >= 0 && (i.Size == r!.File!.Size || r!.File!.Size < 0);
                // Found in the remote listing, so the volume and its file are set
                var archived = remoteFound && r!.File!.IsArchived;
                // Found in the remote listing, so the volume and its file are set
                if (archived && r!.File!.Size == 0)
                    correctSize = true;
                if (archived && i.ArchiveTime <= DateTime.UnixEpoch)
                    await database
                        .UpdateRemoteVolumeAsync(i.Name, i.State, i.Size, i.Hash, true, TimeSpan.Zero, true, cancellationToken)
                        .ConfigureAwait(false);
                else if (!archived && i.ArchiveTime > DateTime.UnixEpoch)
                    await database
                        .UpdateRemoteVolumeAsync(i.Name, i.State, i.Size, i.Hash, true, TimeSpan.Zero, false, cancellationToken)
                        .ConfigureAwait(false);

                lookup.Remove(i.Name);

                switch (i.State)
                {
                    case RemoteVolumeState.Deleted:
                        if (remoteFound)
                            Logging.Log.WriteInformationMessage(LOGTAG, "IgnoreRemoteDeletedFile", "Ignoring remote file listed as {0}: {1}", i.State, i.Name);

                        break;

                    case RemoteVolumeState.Temporary:
                    case RemoteVolumeState.Deleting:
                        if (remoteFound)
                        {
                            if (options.Dryrun)
                            {
                                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteRemoteFile", "Would delete remote file: {0}", i.Name);
                            }
                            else if (verifyMode == VerifyMode.VerifyOnly)
                            {
                                Logging.Log.WriteInformationMessage(LOGTAG, "WouldRemoveUnwantedRemoteFile", "Would remove remote file listed as {0}: {1}, but defering as {2} is requested", i.State, i.Name, verifyMode);
                            }
                            else
                            {
                                Logging.Log.WriteInformationMessage(LOGTAG, "RemoveUnwantedRemoteFile", "Removing remote file listed as {0}: {1}", i.State, i.Name);
                                // Found in the remote listing, so the volume and its file are set
                                await backendManager.DeleteAsync(r!.File!.Name, i.Size, true, CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            if (i.DeleteGracePeriod > DateTime.UtcNow)
                            {
                                Logging.Log.WriteInformationMessage(LOGTAG, "KeepDeleteRequest", "Keeping delete request for {0} until {1}", i.Name, i.DeleteGracePeriod.ToLocalTime());
                            }
                            else
                            {
                                if (i.State == RemoteVolumeState.Temporary && protectedFileSet.Contains(i.Name))
                                {
                                    protectedVolumes.Add(i.Name);
                                    Logging.Log.WriteInformationMessage(LOGTAG, "KeepIncompleteFile", "Keeping protected incomplete remote file listed as {0}: {1}", i.State, i.Name);
                                }
                                else
                                {
                                    Logging.Log.WriteInformationMessage(LOGTAG, "RemoteUnwantedMissingFile", "Removing file listed as {0}: {1}", i.State, i.Name);
                                    temporaryAndDeletedVolumes.Add(i.Name);
                                }
                            }
                        }
                        break;
                    case RemoteVolumeState.Uploading:
                        // Found in the remote listing, so the volume and its file are set
                        if (remoteFound && correctSize && r!.File!.Size >= 0)
                        {
                            Logging.Log.WriteInformationMessage(LOGTAG, "PromotingCompleteFile", "Promoting uploaded complete file from {0} to {2}: {1}", i.State, i.Name, RemoteVolumeState.Uploaded);
                            await database
                                .UpdateRemoteVolumeAsync(i.Name, RemoteVolumeState.Uploaded, i.Size, i.Hash, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else if (!remoteFound)
                        {
                            if (protectedFileSet.Contains(i.Name))
                            {
                                protectedVolumes.Add(i.Name);
                                Logging.Log.WriteInformationMessage(LOGTAG, "KeepIncompleteFile", "Keeping protected incomplete remote file listed as {0}: {1}", i.State, i.Name);
                                await database
                                    .UpdateRemoteVolumeAsync(i.Name, RemoteVolumeState.Temporary, i.Size, i.Hash, false, new TimeSpan(0), null, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            else if (verifyMode == VerifyMode.VerifyStrict && !strictExcemptFileSet.Contains(i.Name))
                            {
                                Logging.Log.WriteErrorMessage(LOGTAG, "UnexpectedUploadingFile", null, "Unexpected file in uploading state: {0}", i.Name);
                                throw new RemoteListVerificationException($"The missing remote volume {i.Name} is in uploading state and strict mode is on", "UnexpectedUploadingFile");
                            }
                            else if (verifyMode == VerifyMode.VerifyOnly)
                            {
                                // The next cleanup removes an uploading volume and its blocks right away, but leaves one that
                                // is scheduled for deletion alone until the grace period is over. A backup made in that time
                                // would use the registered blocks, which are not on the destination
                                Logging.Log.WriteInformationMessage(LOGTAG, "WouldScheduleMissingFileForDelete", "Would schedule missing file for deletion, currently listed as {0}: {1}, but defering as {2} is requested", i.State, i.Name, verifyMode);
                            }
                            else
                            {
                                Logging.Log.WriteInformationMessage(LOGTAG, "SchedulingMissingFileForDelete", "Scheduling missing file for deletion, currently listed as {0}: {1}", i.State, i.Name);
                                missingUploadingVolumes.Add(i.Name);
                                await database
                                    .UpdateRemoteVolumeAsync(i.Name, RemoteVolumeState.Deleting, i.Size, i.Hash, false, TimeSpan.FromHours(2), null, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            if (protectedFileSet.Contains(i.Name))
                            {
                                protectedVolumes.Add(i.Name);
                                Logging.Log.WriteInformationMessage(LOGTAG, "KeepIncompleteFile", "Keeping protected incomplete remote file listed as {0}: {1}", i.State, i.Name);
                            }
                            else if (verifyMode == VerifyMode.VerifyStrict && !strictExcemptFileSet.Contains(i.Name))
                            {
                                Logging.Log.WriteErrorMessage(LOGTAG, "UnexpectedUploadingFile", null, "Unexpected file in uploading state: {0}", i.Name);
                                throw new RemoteListVerificationException($"The remote volume {i.Name} is in uploading state, partially uploaded, and strict mode is on", "UnexpectedUploadingFile");
                            }
                            else
                            {
                                if (options.Dryrun)
                                {
                                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteRemoteFile", "Would delete remote file: {0}", i.Name);
                                }
                                else if (verifyMode == VerifyMode.VerifyOnly)
                                {
                                    Logging.Log.WriteInformationMessage(LOGTAG, "WouldDeleteIncompleteFile", "Would remove incomplete remote file listed as {0}: {1}, but defering as {2} is requested", i.State, i.Name, verifyMode);
                                }
                                else
                                {
                                    Logging.Log.WriteInformationMessage(LOGTAG, "RemovingIncompleteFile", "Removing incomplete remote file listed as {0}: {1}", i.State, i.Name);
                                    // Found in the remote listing, so the volume and its file are set
                                    await backendManager.DeleteAsync(r!.File!.Name, i.Size, true, CancellationToken.None).ConfigureAwait(false);
                                }
                            }
                        }
                        break;

                    case RemoteVolumeState.Uploaded:
                        if (!remoteFound)
                            missing.Add(i);
                        else if (correctSize)
                            // Parsed from a listed file, so the file is set
                            await database
                                .UpdateRemoteVolumeAsync(i.Name, RemoteVolumeState.Verified, i.Size, i.Hash, cancellationToken)
                                .ConfigureAwait(false);
                        else
                            missingHash.Add(new Tuple<long, RemoteVolumeEntry>(r!.File!.Size, i));

                        break;

                    case RemoteVolumeState.Verified:
                        if (!remoteFound)
                            missing.Add(i);
                        else if (!correctSize)
                            // Found in the remote listing, so the volume and its file are set
                            missingHash.Add(new Tuple<long, RemoteVolumeEntry>(r!.File!.Size, i));

                        break;

                    default:
                        Logging.Log.WriteWarningMessage(LOGTAG, "UnknownFileState", null, "Unknown state for remote file listed as {0}: {1}", i.State, i.Name);
                        break;
                }
            }

            await backendManager.WaitForEmptyAsync(database, CancellationToken.None).ConfigureAwait(false);

            // Batch cleanup deleted volumes in DB
            if (verifyMode == VerifyMode.VerifyStrict && missingUploadingVolumes.Count > 0)
                throw new RemoteListVerificationException($"The remote volumes {string.Join(", ", missingUploadingVolumes)} are supposed to be deleted, but strict mode is on. Try running the \"repair\" command", "DeleteDuringStrictMode");
            else if (verifyMode == VerifyMode.VerifyAndClean || verifyMode == VerifyMode.VerifyStrict)
            {
                await database
                    .RemoveRemoteVolumesAsync(
                        missingUploadingVolumes
                            .Concat(temporaryAndDeletedVolumes),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                // Clear the flag after we have cleaned up
                if (!options.Dryrun && protectedVolumes.Count == 0)
                    await database
                        .TerminatedWithActiveUploadsAsync(cancellationToken, false)
                        .ConfigureAwait(false);
            }
            else if (verifyMode == VerifyMode.VerifyOnly && await database.TerminatedWithActiveUploadsAsync(cancellationToken).ConfigureAwait(false))
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "ActiveUploadsDetected", null, "Active uploads detected, but no cleanup was performed. Run the \"repair\" command to clean up the incomplete files");
            }

            foreach (var i in missingHash)
                Logging.Log.WriteWarningMessage(LOGTAG, "MissingRemoteHash", null, "Remote file {1} is listed as {0} with size {2} but should be {3}, please verify the sha256 hash \"{4}\"", i.Item2.State, i.Item2.Name, i.Item1, i.Item2.Size, i.Item2.Hash);

            return new RemoteAnalysisResult()
            {
                ParsedVolumes = remotelist,
                OtherVolumes = otherlist,
                ExtraVolumes = lookup.Values,
                MissingVolumes = missing,
                VerificationRequiredVolumes = missingHash.Select(x => x.Item2),
                FilenameComparer = filenameComparer
            };
        }

        /// <summary>
        /// The operations that only read from the destination. Running out of room there cannot
        /// stop them and they cannot cause it, so the quota is recorded for them without being
        /// reported on. A destination that is full or mounted read-only reports no free space,
        /// and a restore from one of those succeeds; see issue #3672.
        /// </summary>
        /// <remarks>
        /// Listed the way round that leaves an operation added later reporting as it does now,
        /// because missing a destination that has genuinely filled up is worse than saying so
        /// where it does not matter.
        /// </remarks>
        private static bool OnlyReadsFromBackend(OperationMode operation)
            => operation is OperationMode.Restore or OperationMode.ListBrokenFiles;

        /// <summary>
        /// Reports on the two quotas a backup can run into: the one the destination reports, and the
        /// one the user set with --quota-size.
        /// </summary>
        /// <remarks>
        /// --quota-disable turns off the first of those only. Its help text says as much - "Disable
        /// the quota reported by the backend. The option --quota-size can still be used to set a
        /// manual quota" - and it exists because some destinations report a quota that is wrong or
        /// meaningless, which says nothing about the limit the user set for themselves.
        /// </remarks>
        private static async Task CheckQuotaAsync(IBackendManager backendManager, Options options, IBackendWriter log, long knownFileSize)
        {
            var reportShortage = !OnlyReadsFromBackend(log.MainOperation);

            var quota = options.QuotaDisable
                ? null
                : await backendManager.GetQuotaInfoAsync(CancellationToken.None).ConfigureAwait(false);
            if (quota != null)
            {
                log.TotalQuotaSpace = quota.TotalQuotaSpace;
                log.FreeQuotaSpace = quota.FreeQuotaSpace;

                // Check to see if there should be a warning or error about the quota
                // Since this processor may be called multiple times during a backup
                // (both at the start and end, for example), the log keeps track of
                // whether a quota error or warning has been sent already.
                // Note that an error can still be sent later even if a warning was sent earlier.
                if (reportShortage && !log.ReportedQuotaError && quota.FreeQuotaSpace == 0)
                {
                    log.ReportedQuotaError = true;
                    Logging.Log.WriteErrorMessage(LOGTAG, "BackendQuotaExceeded", null, "The destination reports no free space: {2} available of {1}. This backup uses {0}; the destination's figures are its own and can include other data", Library.Utility.Utility.FormatSizeString(knownFileSize), Library.Utility.Utility.FormatSizeString(quota.TotalQuotaSpace), Library.Utility.Utility.FormatSizeString(quota.FreeQuotaSpace));
                }
                else if (reportShortage && !log.ReportedQuotaWarning && !log.ReportedQuotaError && quota.FreeQuotaSpace >= 0) // Negative value means the backend didn't return the quota info
                {
                    // Warnings are sent if the available free space is less than the given percentage of the total backup size.
                    double warningThreshold = options.QuotaWarningThreshold / (double)100;
                    if (quota.FreeQuotaSpace < warningThreshold * knownFileSize)
                    {
                        log.ReportedQuotaWarning = true;
                        Logging.Log.WriteWarningMessage(LOGTAG, "BackendQuotaNear", null, "The destination reports little free space: {2} available of {1}. This backup uses {0}; the destination's figures are its own and can include other data", Library.Utility.Utility.FormatSizeString(knownFileSize), Library.Utility.Utility.FormatSizeString(quota.TotalQuotaSpace), Library.Utility.Utility.FormatSizeString(quota.FreeQuotaSpace));
                    }
                }
            }

            log.AssignedQuotaSpace = options.QuotaSize;
            if (log.AssignedQuotaSpace != -1)
            {
                // Check assigned quota
                if (reportShortage && !log.ReportedQuotaError && knownFileSize > log.AssignedQuotaSpace)
                {
                    log.ReportedQuotaError = true;
                    Logging.Log.WriteErrorMessage(LOGTAG, "AssignedQuotaExceeded", null, "Assigned quota has been exceeded: Using {0} of {1}", Library.Utility.Utility.FormatSizeString(knownFileSize), Library.Utility.Utility.FormatSizeString(log.AssignedQuotaSpace));
                }
                else if (reportShortage && !log.ReportedQuotaWarning && !log.ReportedQuotaError)
                {
                    // Warnings are sent if the available free space is less than the given percentage of the total backup size.
                    double warningThreshold = options.QuotaWarningThreshold / (double)100;
                    long freeSpace = log.AssignedQuotaSpace - knownFileSize;
                    if (freeSpace < warningThreshold * knownFileSize)
                    {
                        log.ReportedQuotaWarning = true;
                        Logging.Log.WriteWarningMessage(LOGTAG, "AssignedQuotaNear", null, "Assigned quota is close to being exceeded: Using {0} of {1}", Library.Utility.Utility.FormatSizeString(knownFileSize), Library.Utility.Utility.FormatSizeString(log.AssignedQuotaSpace));
                    }
                }
            }
        }
    }
}
