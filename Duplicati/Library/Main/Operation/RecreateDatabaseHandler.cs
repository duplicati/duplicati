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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation
{
    internal class RecreateDatabaseHandler : IDisposable
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<RecreateDatabaseHandler>();

        /// <summary>
        /// The number of filelists that can fail to decrypt, with none decrypted,
        /// before the passphrase is taken to be wrong
        /// </summary>
        private const int MAX_DECRYPT_FAILURES = 3;

        private readonly Options m_options;
        private readonly RecreateDatabaseResults m_result;

        /// <summary>
        /// True once every remote file that is needed has been read, so that only the result is left to check
        /// </summary>
        private bool m_allFilesProcessed;

        public delegate IEnumerable<KeyValuePair<long, IParsedVolume>> NumberedFilterFilelistDelegate(IEnumerable<IParsedVolume> filelist);
        public delegate void BlockVolumePostProcessor(string volumename, BlockVolumeReader reader);

        public RecreateDatabaseHandler(Options options, RecreateDatabaseResults result)
        {
            m_options = options;
            m_result = result;
        }

        /// <summary>
        /// Run the recreate procedure.
        /// </summary>
        /// <param name="path">Path to the database that will be created.</param>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="filter">Filters the files in a filelist to prevent downloading unwanted data.</param>
        /// <param name="filelistfilter">A filter that can be used to disregard certain remote files, intended to be used to select a certain filelist.</param>
        /// <param name="blockprocessor">A callback hook that can be used to work with downloaded block volumes, intended to be use to recover data blocks while processing blocklists.</param>
        /// <param name="previousDatabase">A database that was set aside for this one, whose job log is kept, or null</param>
        /// <param name="keepProgress">If a recreate that is interrupted is kept, so that the next one can continue. Only for a recreate of everything.</param>
        public async Task RunAsync(string path, IBackendManager backendManager, IFilter? filter, NumberedFilterFilelistDelegate? filelistfilter, BlockVolumePostProcessor? blockprocessor, string? previousDatabase, bool keepProgress)
        {
            if (File.Exists(path))
                throw new UserInformationException(string.Format("Cannot recreate database because file already exists: {0}", path), "RecreateTargetDatabaseExists");

            if (keepProgress)
                await RunWithProgressAsync(path, backendManager, filter, filelistfilter, blockprocessor, previousDatabase).ConfigureAwait(false);
            else
                await RunWithoutProgressAsync(path, backendManager, filter, filelistfilter, blockprocessor, previousDatabase).ConfigureAwait(false);

            // The log is in the new database now. It is kept if the recreate fails, for the next one.
            try
            {
                LocalJobLog.DeleteSetAside(path);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "JobLogNotRemoved", ex, "Failed to remove the job log kept at {0}: {1}", LocalJobLog.GetSetAsidePath(path), ex.Message);
            }
        }

        /// <summary>
        /// Recreates the database in a file next to it, which is moved into place once every file has been read.
        /// If the recreate is interrupted, the file is kept and the next recreate continues with it.
        /// </summary>
        /// <param name="path">Path to the database that will be created.</param>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="filter">Filters the files in a filelist to prevent downloading unwanted data.</param>
        /// <param name="filelistfilter">A filter that can be used to disregard certain remote files, intended to be used to select a certain filelist.</param>
        /// <param name="blockprocessor">A callback hook that can be used to work with downloaded block volumes, intended to be use to recover data blocks while processing blocklists.</param>
        /// <param name="previousDatabase">A database that was set aside for this one, whose job log is kept, or null</param>
        private async Task RunWithProgressAsync(string path, IBackendManager backendManager, IFilter? filter, NumberedFilterFilelistDelegate? filelistfilter, BlockVolumePostProcessor? blockprocessor, string? previousDatabase)
        {
            m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.Recreate_Running);
            var token = m_result.TaskControl.ProgressToken;

            IParsedVolume[] remotefiles;
            try
            {
                remotefiles = await ListRemoteVolumesAsync(backendManager, m_options, token).ConfigureAwait(false);
            }
            catch (UserInformationException uex) when (uex.HelpID == "EmptyRemoteLocation" || uex.HelpID == "EmptyRemoteLocationWithPrefix")
            {
                // The files an interrupted recreate has read are gone, so it cannot continue.
                // Left in place, what it kept would stop a backup to the empty destination from starting.
                RemoveKeptProgress(path);
                throw;
            }

            // Some destinations can hold two files with the same name. They are parsed from listed files, so the file is set.
            var remoteSizes = remotefiles
                .GroupBy(x => x.File!.Name, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First().File!.Size, StringComparer.Ordinal);

            var continuing = await LocalRecreateProgress.CanContinueAsync(path, remoteSizes, token).ConfigureAwait(false);
            if (!continuing)
                LocalRecreateProgress.Delete(path);

            LocalRecreateProgress? progress = null;
            var movable = false;
            Exception? failure = null;
            try
            {
                await using var db =
                    await LocalDatabase.CreateLocalDatabaseAsync(LocalRecreateProgress.GetPath(path), "Recreate", true, null, token)
                        .ConfigureAwait(false);

                // Before anything else is logged, so the old log comes first
                await ImportJobLogAsync(db, continuing ? null : LocalJobLog.GetSetAsidePath(path), previousDatabase).ConfigureAwait(false);

                progress = await LocalRecreateProgress.OpenAsync(db, remoteSizes, continuing, token).ConfigureAwait(false);
                if (progress.ProcessedCount > 0)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "RecreateContinues", "Continuing the interrupted recreate, {0} of {1} files are already processed", progress.ProcessedCount, remotefiles.Length);

                    // The filelist these were read from is not read again
                    await Utility.UpdateOptionsFromDbAsync(db, m_options, token).ConfigureAwait(false);
                    await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, token).ConfigureAwait(false);
                }

                try
                {
                    if (!await DoRunAsync(backendManager, db, false, filter, filelistfilter, blockprocessor, remotefiles, progress).ConfigureAwait(false))
                        throw new UserInformationException(
                            progress.ProcessedCount > 0
                                ? "The recreate was stopped before it completed. Run the repair again to continue where it stopped, or delete the database to start over."
                                : "The recreate was stopped before it completed, so the incomplete database has been removed. Run the repair again to recreate the database.",
                            "RecreateStopped");

                    // Ensure database is consistent after the recreate
                    await db
                        .VerifyConsistencyAsync(m_options.Blocksize, m_options.BlockhashSize, true, token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when ((m_allFilesProcessed || ex is LocalRecreateDatabase.BlocksetInsertFailedException) && !token.IsCancellationRequested)
                {
                    // Continuing would give the same result. The database is kept, so that the user
                    // can run list-broken-files and purge-broken-files against it, or create a bug report from it.
                    failure = ex;
                    await progress.RemoveAsync(token).ConfigureAwait(false);
                    movable = true;
                    throw;
                }

                await progress.RemoveAsync(token).ConfigureAwait(false);
                movable = true;
            }
            catch (Exception ex) when (!movable)
            {
                // Nothing is lost by starting over, and the reason can be something that is stored, such as the passphrase
                if (progress is { ProcessedCount: 0 })
                    RemoveKeptProgress(path);
                else if (progress != null)
                    Logging.Log.WriteInformationMessage(LOGTAG, "RecreateProgressKept", "The recreate did not complete ({0}). The files that were processed are kept in {1}, and the next repair continues from there.", ex.Message, LocalRecreateProgress.GetPath(path));
                throw;
            }
            finally
            {
                // The database is closed here
                if (movable)
                    try
                    {
                        await LocalRecreateProgress.MoveIntoPlaceAsync(path).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (failure != null)
                    {
                        // The reason the recreate failed is the error to report
                        Logging.Log.WriteErrorMessage(LOGTAG, "RecreatedDatabaseNotMoved", ex, "Failed to move the recreated database from {0} to {1}: {2}", LocalRecreateProgress.GetPath(path), path, ex.Message);
                    }
            }
        }

        /// <summary>
        /// Removes what an interrupted recreate has kept. This is best-effort and must never mask the error.
        /// </summary>
        /// <param name="path">The path to the local database.</param>
        private static void RemoveKeptProgress(string path)
        {
            try
            {
                if (File.Exists(LocalRecreateProgress.GetPath(path)))
                {
                    LocalRecreateProgress.Delete(path);
                    Logging.Log.WriteInformationMessage(LOGTAG, "RemovedIncompleteRecreateDatabase", "Removed incomplete recreate database at {0}", LocalRecreateProgress.GetPath(path));
                }
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "RecreateCleanupFailed", ex, "Failed to remove incomplete recreate database at {0}: {1}", LocalRecreateProgress.GetPath(path), ex.Message);
            }
        }

        /// <summary>
        /// Recreates the database in place. If the recreate is stopped, the database is removed.
        /// </summary>
        /// <param name="path">Path to the database that will be created.</param>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="filter">Filters the files in a filelist to prevent downloading unwanted data.</param>
        /// <param name="filelistfilter">A filter that can be used to disregard certain remote files, intended to be used to select a certain filelist.</param>
        /// <param name="blockprocessor">A callback hook that can be used to work with downloaded block volumes, intended to be use to recover data blocks while processing blocklists.</param>
        /// <param name="previousDatabase">A database that was set aside for this one, whose job log is kept, or null</param>
        private async Task RunWithoutProgressAsync(string path, IBackendManager backendManager, IFilter? filter, NumberedFilterFilelistDelegate? filelistfilter, BlockVolumePostProcessor? blockprocessor, string? previousDatabase)
        {
            try
            {
                bool completed;
                await using (var db =
                    await LocalDatabase.CreateLocalDatabaseAsync(path, "Recreate", true, null, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false))
                {
                    // Before anything else is logged, so the old log comes first
                    await ImportJobLogAsync(db, LocalJobLog.GetSetAsidePath(path), previousDatabase).ConfigureAwait(false);

                    completed = await DoRunAsync(backendManager, db, false, filter, filelistfilter, blockprocessor, null, null).ConfigureAwait(false);

                    // Ensure database is consistent after the recreate
                    if (completed && filelistfilter != null)
                        // The versions that are not selected are missing on purpose, so use the same lax
                        // check as DoRunAsync, which allows volumes without filesets
                        await db
                            .VerifyConsistencyForRepairAsync(m_options.Blocksize, m_options.BlockhashSize, true, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                    else if (completed)
                        await db
                            .VerifyConsistencyAsync(m_options.Blocksize, m_options.BlockhashSize, true, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                }

                // A stop request ends the recreate between two files, with the filelists read so far
                // and none of their blocks (#8255). Checking that database reported every file as
                // broken and advised purge-broken-files, which would remove them all from the backup.
                // The database cannot be used, so it is removed and the recreate can simply be run again.
                if (!completed)
                {
                    RemoveIncompleteDatabase(path);
                    throw new UserInformationException("The recreate was stopped before it completed, so the incomplete database has been removed. Run the repair again to recreate the database.", "RecreateStopped");
                }
            }
            catch (UserInformationException uex) when (uex.HelpID == "EmptyRemoteLocation" || uex.HelpID == "EmptyRemoteLocationWithPrefix")
            {
                // The remote destination is empty (#6205): the freshly-created database is empty and
                // would block further operations - a fresh backup cannot run, and even a retry fails
                // because RunAsync refuses to run when the file already exists. Remove it so the next
                // run starts cleanly. The database connection is already disposed by the await-using
                // above (the using scope is left before this catch runs), so the file is no longer
                // locked.
                //
                // Only the empty-destination case is cleaned up. Other recreate failures - notably a
                // database with missing blocks / broken filelists (help id "DatabaseIsBrokenConsiderPurge")
                // - intentionally KEEP the recreated database so the user can run list-broken-files /
                // purge-broken-files against it; those exceptions do not match this filter and propagate
                // with the database left in place. This is best-effort and must never mask the error.
                RemoveIncompleteDatabase(path);
                throw;
            }
        }

        /// <summary>
        /// Copies the job log of the database this one replaces: the log kept when the database was deleted,
        /// then the log of a database that was set aside for this one. A log that cannot be read is left out.
        /// </summary>
        /// <param name="db">The new database</param>
        /// <param name="setAsideLog">The job log kept when the database was deleted, or null</param>
        /// <param name="previousDatabase">A database that was set aside for this one, or null</param>
        private async Task ImportJobLogAsync(LocalDatabase db, string? setAsideLog, string? previousDatabase)
        {
            foreach (var source in new[] { setAsideLog, previousDatabase })
            {
                if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                    continue;

                try
                {
                    if (await db.ImportJobLogAsync(source, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                        Logging.Log.WriteInformationMessage(LOGTAG, "JobLogKept", "Copied the job log from {0}", source);
                }
                catch (Exception ex) when (!m_result.TaskControl.ProgressToken.IsCancellationRequested)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "JobLogNotKept", ex, "Failed to copy the job log from {0}: {1}", source, ex.Message);
                }
            }
        }

        /// <summary>
        /// Removes a database that a recreate left incomplete. This is best-effort and must never mask the error.
        /// </summary>
        /// <param name="path">The path to the database.</param>
        private static void RemoveIncompleteDatabase(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    Logging.Log.WriteInformationMessage(LOGTAG, "RemovedIncompleteRecreateDatabase", "Removed incomplete recreate database at {0}", path);
                }
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "RecreateCleanupFailed", ex, "Failed to remove incomplete recreate database at {0}: {1}", path, ex.Message);
            }
        }

        /// <summary>
        /// Updates a database with new path information from a remote fileset.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="filter">Filters the files in a filelist to prevent downloading unwanted data.</param>
        /// <param name="filelistfilter">A filter that can be used to disregard certain remote files, intended to be used to select a certain filelist.</param>
        /// <param name="blockprocessor">A callback hook that can be used to work with downloaded block volumes, intended to be use to recover data blocks while processing blocklists.</param>
        public async Task RunUpdateAsync(IBackendManager backendManager, Library.Utility.IFilter? filter, NumberedFilterFilelistDelegate? filelistfilter, BlockVolumePostProcessor? blockprocessor)
        {
            if (!m_options.RepairOnlyPaths)
                throw new UserInformationException(string.Format("Can only update with paths, try setting --{0}", "repair-only-paths"), "RepairUpdateRequiresPathsOnly");

            // Set by the controller before the operation runs
            await using var db =
                await LocalDatabase.CreateLocalDatabaseAsync(m_options.Dbpath!, "Recreate", true, null, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            if ((await db.FindMatchingFilesetsAsync(m_options.Time, m_options.Version, m_result.TaskControl.ProgressToken).ConfigureAwait(false)).Any())
            {
                if (m_options.IgnoreUpdateIfVersionExists)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "UpdateVersionAlreadyExists", "The version(s) being updated to already exists, ignoring update request");
                    return;
                }

                throw new UserInformationException("The version(s) being updated to, already exists", "UpdateVersionAlreadyExists");
            }

            // Mark as incomplete
            await db.PartiallyRecreatedAsync(m_result.TaskControl.ProgressToken, true).ConfigureAwait(false);

            var preexistingOptionsInDatabase =
                await Utility.ContainsOptionsForVerificationAsync(db, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
            await Utility.UpdateOptionsFromDbAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            // Make sure the options have not changed between calls, unless there are no previous options
            if (preexistingOptionsInDatabase)
                await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

            await DoRunAsync(backendManager, db, true, filter, filelistfilter, blockprocessor, null, null).ConfigureAwait(false);
        }

        /// <summary>
        /// Run the recreate procedure.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="dbparent">The database to restore into.</param>
        /// <param name="updating">True if this is an update call, false otherwise.</param>
        /// <param name="filter">A filter that can be used to disregard certain remote files, intended to be used to select a certain filelist.</param>
        /// <param name="filelistfilter">Filters the files in a filelist to prevent downloading unwanted data.</param>
        /// <param name="blockprocessor">A callback hook that can be used to work with downloaded block volumes, intended to be use to recover data blocks while processing blocklists.</param>
        /// <param name="remotefiles">The remote volumes, or null to list them.</param>
        /// <param name="keptProgress">Keeps track of the files that are done, or null if the recreate cannot be continued.</param>
        /// <returns><c>true</c> if the recreate completed, <c>false</c> if it was stopped before it completed.</returns>
        internal async Task<bool> DoRunAsync(IBackendManager backendManager, LocalDatabase dbparent, bool updating, IFilter? filter, NumberedFilterFilelistDelegate? filelistfilter, BlockVolumePostProcessor? blockprocessor, IParsedVolume[]? remotefiles, LocalRecreateProgress? keptProgress)
        {
            m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.Recreate_Running);

            //We build a local database in steps.
            await using var restoredb =
                await LocalRecreateDatabase.CreateAsync(dbparent, m_options, null, keptProgress != null, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
            await restoredb.RepairInProgressAsync(m_result.TaskControl.ProgressToken, true).ConfigureAwait(false);

            // If a filelist filter is applied, we're only recreating a partial database (e.g., for a specific version restore).
            // Mark it as partially recreated so it cannot be used for backups or other operations that require a complete database.
            if (filelistfilter != null)
                await restoredb.PartiallyRecreatedAsync(m_result.TaskControl.ProgressToken, true).ConfigureAwait(false);

            var volumeIds = new Dictionary<string, long>();

            // A file that is done is not read again when an interrupted recreate continues
            bool IsProcessed(string name) => keptProgress != null && keptProgress.IsProcessed(name);

            remotefiles ??= await ListRemoteVolumesAsync(backendManager, m_options, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            //Then we select the filelist we should work with,
            // and create the filelist table to fit
            IEnumerable<IParsedVolume> filelists =
                from n in remotefiles
                where n.FileType == RemoteVolumeType.Files
                orderby n.Time descending
                select n;

            // A filelist is only written once a backup finishes, so a first backup that was
            // interrupted leaves blocks and index files behind and no filelist at all. Refusing
            // to recreate from that made such a backup unrecoverable: the backup asked for a
            // repair, and the repair had nothing it would accept to repair from.
            //
            // The blocks are still described by the index files, so the recreate has everything
            // it needs to register them and let the next backup carry on from where it stopped.
            // Asking for a particular filelist is a different matter: that was asked for
            // explicitly, and not finding it is not something to carry on past.
            if (!filelists.Any())
            {
                if (filelistfilter != null)
                    throw new UserInformationException("No filelists found on the remote destination", "EmptyRemoteLocation");

                Logging.Log.WriteWarningMessage(LOGTAG, "EmptyRemoteLocation", null, "No filelists found on the remote destination. This is expected if a first backup was interrupted before it finished, and the recreated database will let it resume. If this destination did hold filelists, they have been lost, and the backup can no longer be restored from.");
            }

            if (filelistfilter != null)
            {
                filelists = filelistfilter(filelists).Select(x => x.Value).ToArray();

                if (!filelists.Any())
                    throw new UserInformationException("No filelists", "NoMatchingRemoteFilelists");
            }

            // If we are updating, all files should be accounted for.
            // An interrupted recreate can have kept the files without any of them being done.
            var continuing = keptProgress != null && keptProgress.Continues;
            foreach (var fl in remotefiles)
            {
                // Parsed from a listed file, so the file is set
                var volumeId = updating || continuing
                    ? await restoredb.GetRemoteVolumeIDAsync(fl.File!.Name, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false)
                    : -1;

                // A filelist that could not be read was removed, and is tried again when the recreate continues
                if (!updating && volumeId < 0 && !IsProcessed(fl.File!.Name))
                    volumeId = await restoredb.RegisterRemoteVolumeAsync(fl.File!.Name, fl.FileType, fl.File!.Size, RemoteVolumeState.Uploaded, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);

                volumeIds[fl.File!.Name] = volumeId;
            }

            var hasUpdatedOptions = false;
            var hasStoredOptions = false;

            // Stores what has been read so far, so that the recreate can continue from here
            async Task KeepProgressAsync(bool force)
            {
                // Without progress there is no mark to keep the fileset together with, so each
                // filelist is committed. One transaction for all of them would hold every
                // path of every version in the write-ahead log.
                if (keptProgress == null)
                {
                    await restoredb.Transaction
                        .CommitAsync(m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (!force && !keptProgress.IsCommitDue)
                    return;

                // The options come from the first filelist, which is not read again
                if (hasUpdatedOptions && !hasStoredOptions)
                {
                    await Utility.VerifyOptionsAndUpdateDatabaseAsync(restoredb, m_options, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                    hasStoredOptions = true;
                }

                await keptProgress.CommitAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            }

            // Record all blocksets and files needed
            // Parsed from a listed file, so the file is set
            var filelistTotal = filelists.Count();
            var filelistWork = (from n in filelists where !IsProcessed(n.File!.Name) orderby n.Time select new RemoteVolume(n.File!) as IRemoteVolume).ToList();
            Logging.Log.WriteInformationMessage(LOGTAG, "RebuildStarted", "Rebuild database started, downloading {0} filelists", filelistWork.Count);

            // The newest filelist is the authority for version labels, even if it does not
            // contain a labels.json file. A first backup that was interrupted has no filelist
            // at all, and then there is no name to match and no labels to apply either.
            // Parsed from a listed file, so the file is set
            var newestFilelistName = filelists.FirstOrDefault()?.File!.Name;
            IReadOnlyDictionary<DateTime, string>? remoteLabels = null;
            if (keptProgress != null)
                remoteLabels = await keptProgress.GetLabelsAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            var progress = filelistTotal - filelistWork.Count;

            // Register the files we are working with, if not already updated
            if (updating)
            {
                foreach (var n in filelists)
                    // Parsed from a listed file, so the file is set
                    if (volumeIds[n.File!.Name] == -1)
                        volumeIds[n.File.Name] = await restoredb
                            .RegisterRemoteVolumeAsync(n.File.Name, n.FileType, RemoteVolumeState.Uploaded, n.File.Size, new TimeSpan(0), m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
            }

            var isFirstFilelist = progress == 0;
            var decryptFailures = 0;
            Exception? firstDecryptFailure = null;
            // At this point, we do not know the hashing used to verify the files, so we need to use direct download, and manually decrypt the files
            // so we can calculate the hash AFTER we have read the manifest content and updated the options
            await foreach (var (tmpencfile, name) in backendManager.GetFilesOverlappedDirectAsync(filelistWork, allowParityRepair: true, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
            {
                try
                {
                    if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                    {
                        await backendManager.WaitForEmptyAsync(restoredb, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                        m_result.EndTime = DateTime.UtcNow;
                        await KeepProgressAsync(true).ConfigureAwait(false);
                        // Implicit rollback
                        await restoredb.Transaction
                            .RollBackAsync(m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                        return false;
                    }

                    progress++;
                    if (filelistWork.Count == 1 && m_options.RepairOnlyPaths)
                    {
                        m_result.OperationProgressUpdater.UpdateProgress(0.5f);
                    }
                    else
                    {
                        m_result.OperationProgressUpdater.UpdateProgress(((float)progress / filelistTotal) * (m_options.RepairOnlyPaths ? 1f : 0.2f));
                        Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingFilelistVolumes", "Processing filelist volume {0} of {1}", progress, filelistTotal);
                    }

                    using (var tmpfile = backendManager.DecryptFile(tmpencfile, name, m_options, dispose: false))
                    {
                        isFirstFilelist = false;
                        // The name of a known volume parses
                        var parsed = VolumeBase.ParseFilename(name)!;

                        using var stream = new FileStream(tmpfile, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var compressor = DynamicLoader.CompressionLoader.GetReader(parsed.CompressionModule, stream, m_options.RawOptions, name);
                        if (compressor == null)
                            throw new UserInformationException(Strings.Common.CompressionModuleNotLoaded(parsed.CompressionModule, name), "FailedToLoadCompressionModule");

                        if (!hasUpdatedOptions)
                        {
                            VolumeReaderBase.UpdateOptionsFromManifest(compressor, m_options);
                            hasUpdatedOptions = true;
                        }

                        var size = new FileInfo(tmpencfile).Length;
                        string hash;
                        using (var fs = File.OpenRead(tmpencfile))
                        using (var hasher = HashFactory.CreateHasher(m_options.FileHashAlgorithm))
                            hash = Convert.ToBase64String(hasher.ComputeHash(fs));

                        if (!string.IsNullOrWhiteSpace(hash) && size > 0)
                            await restoredb
                                .UpdateRemoteVolumeAsync(name, RemoteVolumeState.Verified, size, hash, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);


                        // Create timestamped operations based on the file timestamp
                        var filesetid = await restoredb
                            .CreateFilesetAsync(volumeIds[name], parsed.Time, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);

                        await RecreateFilesetFromRemoteListAsync(restoredb, compressor, filesetid, m_options, filter, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);

                        // Grab the labels from the newest filelist volume;
                        // they are applied as the final step of the recreate
                        if (string.Equals(name, newestFilelistName, StringComparison.Ordinal))
                        {
                            remoteLabels = VolumeReaderBase.GetLabelsData(compressor);
                            if (keptProgress != null)
                                await keptProgress.SetLabelsAsync(remoteLabels, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                        }

                        if (keptProgress != null)
                            await keptProgress.MarkProcessedAsync(name, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "FileProcessingFailed", ex, "Failed to process file: {0}", name);
                    if (ex.IsAbortException())
                    {
                        m_result.EndTime = DateTime.UtcNow;
                        // Implicit rollback
                        await restoredb.Transaction
                            .RollBackAsync(m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                        throw;
                    }

                    if (m_options.UnittestMode)
                    {
                        // Implicit rollback
                        await restoredb.Transaction
                            .RollBackAsync(m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                        throw;
                    }

                    // When nothing has been decrypted yet, the passphrase could be wrong,
                    // but it could also be the file that is damaged, such as the empty
                    // filelist left by a backup that crashed. One file does not tell the
                    // two apart, so a few more are tried before giving up.
                    if (isFirstFilelist && ex is System.Security.Cryptography.CryptographicException)
                    {
                        firstDecryptFailure ??= ex;
                        decryptFailures++;
                        if (decryptFailures >= MAX_DECRYPT_FAILURES || decryptFailures == filelistWork.Count)
                        {
                            m_result.EndTime = DateTime.UtcNow;
                            // Implicit rollback
                            await restoredb.Transaction
                                .RollBackAsync(m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstDecryptFailure).Throw();
                        }
                    }

                    // Without a fileset the volume would fail the consistency check and leave
                    // the database unusable, so the recreate carries on as if the file was not there.
                    // The remote file is left in place, as the contents could still be of use.
                    await restoredb
                        .RemoveUnreadableFilelistAsync(name, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                    volumeIds.Remove(name);
                    Logging.Log.WriteWarningMessage(LOGTAG, "UnreadableFilelistIgnored", null, "The filelist {0} could not be read and is ignored, the version it describes cannot be restored. The file is left at the destination, where it will be reported as an unknown file. Move it out of the destination, or run repair with --repair-ignore-outdated-database to have it deleted.", name);
                }

                await KeepProgressAsync(false).ConfigureAwait(false);
            }

            //Make sure we write the config if it has been read from a manifest
            if (hasUpdatedOptions)
                await Utility.VerifyOptionsAndUpdateDatabaseAsync(restoredb, m_options, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

            using (new Logging.Timer(LOGTAG, "CommitUpdateFilesetFromRemote", "CommitUpdateFilesetFromRemote"))
                await restoredb.Transaction
                    .CommitAsync(m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

            // do we stop after just handling the dlist files ?
            // (if yes, we never will be able to do a backup !)
            if (!m_options.RepairOnlyPaths)
            {
                var hashsize = 0;
                //Grab all index files, and update the block table

                using (var hashalg = HashFactory.CreateHasher(m_options.BlockHashAlgorithm))
                {
                    hashsize = hashalg.HashSize / 8;

                    // Parsed from a listed file, so the file is set
                    var indexfiles = (
                                     from n in remotefiles
                                     where n.FileType == RemoteVolumeType.Index && !IsProcessed(n.File!.Name)
                                     select new RemoteVolume(n.File!) as IRemoteVolume).ToList();

                    Logging.Log.WriteInformationMessage(LOGTAG, "FilelistsRestored", "Filelists restored, downloading {0} index files", indexfiles.Count);

                    var indexTotal = remotefiles.Count(x => x.FileType == RemoteVolumeType.Index);
                    progress = indexTotal - indexfiles.Count;

                    await foreach (var (download, name) in DownloadOverlappedAsync(backendManager, indexfiles, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                    {
                        try
                        {
                            var (tmpfile, hash, size) = await download.ConfigureAwait(false);
                            if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                            {
                                await backendManager.WaitForEmptyAsync(restoredb, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                m_result.EndTime = DateTime.UtcNow;
                                await KeepProgressAsync(true).ConfigureAwait(false);
                                // Implicit rollback
                                await restoredb.Transaction
                                    .RollBackAsync(m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);
                                return false;
                            }

                            progress++;
                            m_result.OperationProgressUpdater.UpdateProgress((((float)progress / indexTotal) * 0.5f) + 0.2f);
                            Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingIndexlistVolumes", "Processing indexlist volume {0} of {1}", progress, indexTotal);

                            using (tmpfile)
                            {
                                if (!string.IsNullOrWhiteSpace(hash) && size > 0)
                                    await restoredb
                                        .UpdateRemoteVolumeAsync(name, RemoteVolumeState.Verified, size, hash, m_result.TaskControl.ProgressToken)
                                        .ConfigureAwait(false);

                                using (var svr = new IndexVolumeReader(RestoreHandler.GetCompressionModule(name), tmpfile, m_options, hashsize, name))
                                {
                                    foreach (var a in svr.Volumes)
                                    {
                                        var filename = a.Filename;
                                        var volumeID = await restoredb
                                            .GetRemoteVolumeIDAsync(filename, m_result.TaskControl.ProgressToken)
                                            .ConfigureAwait(false);

                                        // No such file
                                        if (volumeID < 0)
                                            (volumeID, filename) =
                                                await ProbeForMatchingFilenameAsync(filename, restoredb, m_result.TaskControl.ProgressToken)
                                                    .ConfigureAwait(false);

                                        var missing = false;
                                        // Still broken, register a missing item
                                        if (volumeID < 0)
                                        {
                                            var p = VolumeBase.ParseFilename(filename);
                                            if (p == null)
                                                throw new Exception(string.Format("Unable to parse filename: {0}", filename));
                                            Logging.Log.WriteWarningMessage(LOGTAG, "MissingFileDetected", null, "Remote file referenced as {0} by {1}, but not found in list, registering a missing remote file", filename, name);
                                            missing = true;
                                            volumeID = await restoredb
                                                .RegisterRemoteVolumeAsync(filename, p.FileType, RemoteVolumeState.Temporary, m_result.TaskControl.ProgressToken)
                                                .ConfigureAwait(false);
                                        }

                                        bool anyChange = false;
                                        //Add all block/volume mappings
                                        foreach (var b in a.Blocks)
                                        {
                                            anyChange |= (await restoredb.UpdateBlockAsync(b.Key, b.Value, volumeID, m_result.TaskControl.ProgressToken).ConfigureAwait(false)).Item1;
                                        }

                                        await restoredb
                                            .UpdateRemoteVolumeAsync(filename, missing ? RemoteVolumeState.Temporary : RemoteVolumeState.Verified, a.Length, a.Hash, m_result.TaskControl.ProgressToken)
                                            .ConfigureAwait(false);
                                        await restoredb
                                            .AddIndexBlockLinkAsync(
                                                await restoredb.GetRemoteVolumeIDAsync(name, m_result.TaskControl.ProgressToken).ConfigureAwait(false),
                                                volumeID,
                                                m_result.TaskControl.ProgressToken
                                            )
                                            .ConfigureAwait(false);
                                    }

                                    //If there are blocklists in the index file, add them to the temp blocklist hashes table
                                    int wrongHashes = 0;
                                    foreach (var b in svr.BlockLists)
                                    {
                                        // Compact might have created undetected invalid blocklist entries in index files due to broken LocalDatabase.GetBlocklists
                                        // If the hash is wrong, recreate will download the dblock volume with the correct file
                                        try
                                        {
                                            // We need to instantiate the list to ensure the verification is
                                            // done before we add it to the database, since we do not have nested transactions
                                            var list = b.Blocklist.ToList();
                                            await restoredb
                                                .AddTempBlockListHashAsync(b.Hash, list, m_result.TaskControl.ProgressToken)
                                                .ConfigureAwait(false);
                                        }
                                        catch (System.IO.InvalidDataException e)
                                        {
                                            Logging.Log.WriteVerboseMessage(LOGTAG, "InvalidDataBlocklist", e, "Exception while processing blocklists in {0}", name);
                                            ++wrongHashes;
                                        }
                                    }
                                    if (wrongHashes != 0)
                                    {
                                        Logging.Log.WriteWarningMessage(LOGTAG, "WrongBlocklistHashes", null, "{0} had invalid blocklists which could not be used. Consider deleting this index file and run repair to recreate it.", name);
                                    }
                                }

                                if (keptProgress != null)
                                    await keptProgress.MarkProcessedAsync(name, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            //Not fatal
                            Logging.Log.WriteErrorMessage(LOGTAG, "IndexFileProcessingFailed", ex, "Failed to process index file: {0}", name);
                            if (ex.IsAbortException() || !CanContinueWithout(download))
                            {
                                m_result.EndTime = DateTime.UtcNow;
                                // Implicit rollback
                                await restoredb.Transaction
                                    .RollBackAsync(m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);
                                throw;
                            }

                            if (m_options.UnittestMode)
                            {
                                // Implicit rollback
                                await restoredb.Transaction
                                    .RollBackAsync(m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);
                                throw;
                            }
                        }

                        await KeepProgressAsync(false).ConfigureAwait(false);
                    }

                    using (new Logging.Timer(LOGTAG, "CommitRecreateDb", "CommitRecreatedDb"))
                        await restoredb.Transaction
                            .CommitAsync(m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);

                    // TODO: In some cases, we can avoid downloading all index files,
                    // if we are lucky and pick the right ones
                }

                await restoredb.CleanupMissingVolumesAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);

                // Update the real tables from the temp tables
                await restoredb
                    .FindMissingBlocklistHashesAsync(hashsize, m_options.Blocksize, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

                // We have now grabbed as much information as possible,
                // if we are still missing data, we must now fetch block files
                //We do this in three passes
                for (var i = 0; i < 3; i++)
                {
                    // Grab the list matching the pass type
                    var lst = await restoredb
                        .GetMissingBlockListVolumesAsync(i, m_options.Blocksize, hashsize, m_options.RepairForceBlockUse, m_result.TaskControl.ProgressToken)
                        .ToListAsync()
                        .ConfigureAwait(false);

                    lst.RemoveAll(x => IsProcessed(x.Name));

                    if (lst.Count == 0)
                        continue;

                    var fullist = ": " + string.Join(", ", lst.Select(x => x.Name));
                    switch (i)
                    {
                        case 0:
                            Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingRequiredBlocklistVolumes", "Processing required {0} blocklist volumes{1}", lst.Count, fullist);
                            Logging.Log.WriteInformationMessage(LOGTAG, "ProcessingRequiredBlocklistVolumes", "Processing required {0} blocklist volumes{1}", lst.Count, m_options.FullResult ? fullist : string.Empty);
                            break;
                        case 1:
                            Logging.Log.WriteVerboseMessage(LOGTAG, "ProbingCandicateBlocklistVolumes", "Probing {0} candidate blocklist volumes{1}", lst.Count, fullist);
                            Logging.Log.WriteInformationMessage(LOGTAG, "ProbingCandicateBlocklistVolumes", "Probing {0} candidate blocklist volumes{1}", lst.Count, m_options.FullResult ? fullist : string.Empty);
                            break;
                        default:
                            Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingAllBlocklistVolumes", "Processing all of the {0} volumes for blocklists{1}", lst.Count, fullist);
                            Logging.Log.WriteInformationMessage(LOGTAG, "ProcessingAllBlocklistVolumes", "Processing all of the {0} volumes for blocklists{1}", lst.Count, m_options.FullResult ? fullist : string.Empty);
                            break;
                    }

                    progress = 0;
                    await foreach (var (download, name) in DownloadOverlappedAsync(backendManager, lst, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                    {
                        try
                        {
                            var (tmpfile, hash, size) = await download.ConfigureAwait(false);
                            using (tmpfile)
                            using (var rd = new BlockVolumeReader(RestoreHandler.GetCompressionModule(name), tmpfile, m_options, name))
                            {
                                if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                                {
                                    await backendManager.WaitForEmptyAsync(restoredb, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                    m_result.EndTime = DateTime.UtcNow;
                                    await KeepProgressAsync(true).ConfigureAwait(false);
                                    // Implicit rollback
                                    await restoredb.Transaction
                                        .RollBackAsync(m_result.TaskControl.ProgressToken)
                                        .ConfigureAwait(false);
                                    return false;
                                }

                                progress++;
                                m_result.OperationProgressUpdater.UpdateProgress((((float)progress / lst.Count) * 0.1f) + 0.7f + (i * 0.1f));
                                Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingBlocklistVolumes", "Pass {0} of 3, processing blocklist volume {1} of {2}", (i + 1), progress, lst.Count);

                                var volumeid = await restoredb
                                    .GetRemoteVolumeIDAsync(name, m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);

                                await restoredb
                                    .UpdateRemoteVolumeAsync(name, RemoteVolumeState.Uploaded, size, hash, m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);

                                bool anyChange = false;
                                // Update the block table so we know about the block/volume map
                                foreach (var h in rd.Blocks)
                                {
                                    anyChange |= (await restoredb.UpdateBlockAsync(h.Key, h.Value, volumeid, m_result.TaskControl.ProgressToken).ConfigureAwait(false)).Item1;
                                }

                                // now that we have the blocks/volume relationships, we can go from the (already known from dlist step) blocklisthashes
                                // to the needed list blocks in the volume, so grab them from the database
                                // read the blocks list hashes from the volume data (the handled file) and insert them into the temp blocklisthash table
                                await foreach (var blocklisthash in restoredb.GetBlockListsAsync(volumeid, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                                {
                                    if (await restoredb.AddTempBlockListHashAsync(blocklisthash, rd.ReadBlocklist(blocklisthash, hashsize), m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                                    {
                                        anyChange = true;
                                    }
                                }

                                // Update tables if necessary (if no block or hash have been changed by a data volume
                                // there is no need to run expensive queries - most data volumes have been
                                // managed successfully by correct index volumes), so we know if we are done
                                // if any change, add to the block and blocksetentry tables the references found in
                                // the block lists of the volume saved in the temp blocklisthash table by AddTempBLockListHash
                                if (anyChange)
                                {
                                    if (i == 2)
                                    {
                                        Logging.Log.WriteWarningMessage(LOGTAG, "UpdatingTables", null, "Unexpected changes caused by block {0}", name);
                                    }
                                    await restoredb
                                        .FindMissingBlocklistHashesAsync(hashsize, m_options.Blocksize, m_result.TaskControl.ProgressToken)
                                        .ConfigureAwait(false);
                                }

                                if (keptProgress != null)
                                    await keptProgress.MarkProcessedAsync(name, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

                                using (new Logging.Timer(LOGTAG, "CommitRestoredBlocklist", "CommitRestoredBlocklist"))
                                    await restoredb.Transaction
                                        .CommitAsync(m_result.TaskControl.ProgressToken)
                                        .ConfigureAwait(false);

                                //At this point we can patch files with data from the block volume
                                if (blockprocessor != null)
                                    blockprocessor(name, rd);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logging.Log.WriteWarningMessage(LOGTAG, "FailedRebuildingWithFile", ex, "Failed to use information from {0} to rebuild database: {1}", name, ex.Message);
                            if (m_options.UnittestMode || !CanContinueWithout(download))
                            {
                                // Implicit rollback
                                await restoredb.Transaction
                                    .RollBackAsync(m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);
                                throw;
                            }
                        }
                    }
                }
            }

            await backendManager.WaitForEmptyAsync(restoredb, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            if (!m_options.RepairOnlyPaths)
            {
                // All blocks are collected and added into the Block table
                // Find out which blocks are deleted and move them into DeletedBlock,
                // so that compact can calculate the unused space
                await restoredb.CleanupDeletedBlocksAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            }

            await restoredb.CleanupMissingVolumesAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            // Apply the labels from the newest filelist as the final step of the recreate
            await ApplyLabelsFromFilelistAsync(restoredb, remoteLabels, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            if (!m_options.RepairOnlyPaths && m_options.StoreMetadataContentInDatabase)
            {
                await RestoreMetadataContentAsync(backendManager, restoredb, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

                // The metadata content restore is executed after the main recreate commits.
                // Ensure the restored Metadataset.Content values are persisted.
                await restoredb.Transaction
                    .CommitAsync(m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
            }

            m_allFilesProcessed = true;

            if (m_options.RepairOnlyPaths)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "RecreateOrUpdateOnly", "Recreate/path-update completed, not running consistency checks");
            }
            else
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "RecreateCompletedCheckingDatabase", "Recreate completed, verifying the database consistency");

                //All done, we must verify that we have all blocklist fully intact
                // if this fails, the db will not be deleted, so it can be used,
                // except to continue a backup
                m_result.EndTime = DateTime.UtcNow;

                await using (var lbfdb = await LocalListBrokenFilesDatabase.CreateAsync(restoredb, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                {
                    var broken = await lbfdb
                        .GetBrokenFilesetsAsync(new DateTime(0), null, ignoreReplaceableMetadata: false, m_result.TaskControl.ProgressToken)
                        .CountAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);

                    if (broken != 0)
                        throw new UserInformationException(string.Format("Recreated database has missing blocks and {0} broken filelists. Consider using \"{1}\" and \"{2}\" to purge broken data from the remote store and the database.", broken, "list-broken-files", "purge-broken-files"), "DatabaseIsBrokenConsiderPurge");
                }

                // When a filelist filter is applied, we are intentionally only recreating a subset
                // of the database (e.g., restoring a specific version with --no-local-db).
                // In this case, we need to use the lax consistency check that allows volumes
                // without filesets, as only the selected filesets are being recreated.
                if (filelistfilter != null)
                {
                    await restoredb
                        .VerifyConsistencyForRepairAsync(m_options.Blocksize, m_options.BlockhashSize, true, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await restoredb
                        .VerifyConsistencyAsync(m_options.Blocksize, m_options.BlockhashSize, true, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                }

                Logging.Log.WriteInformationMessage(LOGTAG, "RecreateCompleted", "Recreate completed, and consistency checks completed, marking database as complete");

                await restoredb.RepairInProgressAsync(m_result.TaskControl.ProgressToken, false).ConfigureAwait(false);
            }

            m_result.EndTime = DateTime.UtcNow;
            return true;
        }

        /// <summary>
        /// Lists the remote volumes that belong to the backup, and checks that they can be worked with.
        /// </summary>
        /// <param name="backendManager">The backend manager to list the remote files with.</param>
        /// <param name="options">The options with the prefix and passphrase.</param>
        /// <param name="cancellationToken">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>The parsed remote volumes with the prefix of the backup.</returns>
        internal static async Task<IParsedVolume[]> ListRemoteVolumesAsync(IBackendManager backendManager, Options options, CancellationToken cancellationToken)
        {
            var rawlist = await backendManager.ListAsync(null, cancellationToken).ConfigureAwait(false);

            //First step is to examine the remote storage to see what
            // kind of data we can find.
            // Parity files parse as the data volume they belong to, but are not volumes
            // themselves, and are not tracked in the database.
            var remotefiles =
            (from x in rawlist
             let n = VolumeBase.ParseFilename(x)
             where
                 n != null
                     &&
                 !n.IsParity
                     &&
                 n.Prefix == options.Prefix
             select n).ToArray(); //ToArray() ensures that we do not remote-request it multiple times

            if (remotefiles.Length == 0)
            {
                if (!rawlist.Any())
                    throw new UserInformationException("No files were found at the remote location, perhaps the target url is incorrect?", "EmptyRemoteLocation");
                else
                {
                    var tmp =
                (from x in rawlist
                 let n = VolumeBase.ParseFilename(x)
                 where
                     n != null
                         &&
                     !n.IsParity
                 select n.Prefix).ToArray();

                    var types = tmp.Distinct().ToArray();
                    if (tmp.Length == 0)
                        throw new UserInformationException(string.Format("Found {0} files at the remote storage, but none that could be parsed", rawlist.Count()), "EmptyRemoteLocation");
                    else if (types.Length == 1)
                        throw new UserInformationException(string.Format("Found {0} parse-able files with the prefix {1}, did you forget to set the backup prefix?", tmp.Length, types[0]), "EmptyRemoteLocationWithPrefix");
                    else
                        throw new UserInformationException(string.Format("Found {0} parse-able files (of {1} files) with different prefixes: {2}, did you forget to set the backup prefix?", tmp.Length, rawlist.Count(), string.Join(", ", types)), "EmptyRemoteLocationWithPrefix");
                }
            }

            if (string.IsNullOrWhiteSpace(options.Passphrase) && remotefiles.Any(x => !string.IsNullOrWhiteSpace(x.EncryptionModule)))
                throw new UserInformationException("The remote files are encrypted, but no passphrase was provided", "MissingPassphrase");

            // The opposite case: the files are not what the backup makes, and could have been placed by someone else
            if (!options.NoEncryption && !options.AllowUnencryptedVolumes && remotefiles.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.EncryptionModule)) is { } unencrypted)
                throw new UserInformationException(Strings.BackendMananger.UnencryptedRemoteFile(unencrypted.File!.Name), "UnencryptedRemoteFiles");

            return remotefiles;
        }

        /// <summary>
        /// Downloads volumes one at a time, and starts on the next one while a volume is processed.
        /// Each download is returned as a task, so that one that fails does not end the sequence.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for downloading files.</param>
        /// <param name="volumes">The volumes to download.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The completed downloads and the names of the volumes.</returns>
        private static async IAsyncEnumerable<(Task<(TempFile File, string Hash, long Size)> Download, string Name)> DownloadOverlappedAsync(IBackendManager backendManager, IReadOnlyList<IRemoteVolume> volumes, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Task<(TempFile File, string Hash, long Size)>? Start(int index)
                => index < volumes.Count
                    ? backendManager.GetWithInfoAsync(volumes[index].Name, volumes[index].Hash, volumes[index].Size, allowParityRepair: true, cancellationToken)
                    : null;

            var next = Start(0);
            try
            {
                for (var i = 0; i < volumes.Count; i++)
                {
                    var current = next;
                    next = null;

                    // Only one download at a time; a download is started for every volume
                    await Task.WhenAny(current!).ConfigureAwait(false);
                    next = Start(i + 1);
                    yield return (current!, volumes[i].Name);
                }
            }
            finally
            {
                // Nothing uses a download that was started for the next volume when the processing stops
                if (next != null)
                    _ = next.ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully)
                            t.Result.File.Dispose();
                        else
                            _ = t.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        /// <summary>
        /// Tells whether the recreate can continue without a volume: it was downloaded, or it is damaged.
        /// Other failures, such as a destination that does not answer, would also affect the next volumes.
        /// </summary>
        /// <param name="download">The completed download of the volume.</param>
        /// <returns>True if the recreate can continue.</returns>
        private static bool CanContinueWithout(Task<(TempFile File, string Hash, long Size)> download)
            => !download.IsCanceled
                && (!download.IsFaulted || download.Exception.InnerException is System.Security.Cryptography.CryptographicException);

        /// <summary>
        /// The maximum time a fileset timestamp may be newer than the label timestamp
        /// and still be considered a match. Filelist timestamps can drift slightly
        /// when the remote filename is probed or recreated, so an exact match is
        /// not guaranteed.
        /// </summary>
        private static readonly TimeSpan MAX_LABEL_TIMESTAMP_DRIFT = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Applies the labels found in the newest filelist volume to the recreated database.
        /// The labels are matched to filesets by timestamp; as filelist timestamps can
        /// drift slightly, the nearest fileset with a timestamp that is the same or newer
        /// than the label timestamp, within <see cref="MAX_LABEL_TIMESTAMP_DRIFT"/>, is used.
        /// </summary>
        /// <param name="restoredb">The database being recreated.</param>
        /// <param name="labels">The labels read from the newest filelist volume, or null if the newest filelist was not processed.</param>
        /// <param name="token">Cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that completes when the labels have been applied.</returns>
        private static async Task ApplyLabelsFromFilelistAsync(LocalRecreateDatabase restoredb, IReadOnlyDictionary<DateTime, string>? labels, CancellationToken token)
        {
            if (labels == null || labels.Count == 0)
                return;

            var filesets = await restoredb
                .FilesetTimesAsync(token)
                .ToArrayAsync(cancellationToken: token)
                .ConfigureAwait(false);

            var updated = 0;
            foreach (var (labeltime, label) in labels)
            {
                var labeltimeUtc = labeltime.ToUniversalTime();

                // Find the fileset with the nearest timestamp that is the same or
                // newer than the label timestamp, within the allowed drift
                var best = filesets
                    .Select(x => new { FilesetId = x.Key, Drift = x.Value.ToUniversalTime() - labeltimeUtc })
                    .Where(x => x.Drift >= TimeSpan.Zero && x.Drift <= MAX_LABEL_TIMESTAMP_DRIFT)
                    .OrderBy(x => x.Drift)
                    .FirstOrDefault();

                if (best == null)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "LabelWithoutMatchingFileset", null, "No fileset found matching the label \"{0}\" with timestamp {1:u}", label, labeltimeUtc);
                    continue;
                }

                await restoredb
                    .UpdateFilesetLabelAsync(best.FilesetId, label, token)
                    .ConfigureAwait(false);
                updated++;
            }

            if (updated > 0)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "LabelsRestoredFromFilelist", "Restored {0} version labels from the filelist volume", updated);
                await restoredb.Transaction
                    .CommitAsync(token)
                    .ConfigureAwait(false);
            }
        }

        private sealed record MetadataBlockRef(long MetadataId, long BlockIndex, string BlockHash, long BlockSize);

        private sealed class MetadataRecreateState
        {
            public long MetadataId { get; }
            public long MetaLength { get; }
            public int ExpectedBlockCount { get; set; }

            // Index -> block bytes
            public SortedDictionary<long, byte[]> Blocks { get; } = new();

            public MetadataRecreateState(long metadataId, long metaLength)
            {
                MetadataId = metadataId;
                MetaLength = metaLength;
            }
        }

        private async Task RestoreMetadataContentAsync(IBackendManager backendManager, LocalRecreateDatabase restoredb, CancellationToken cancellationToken)
        {
            // Metadata content restoration requires the block structure to be present.
            if (m_options.RepairOnlyPaths)
                return;

            // Gather block references for each metadataset that is missing content.
            var volumeBlocks = new Dictionary<string, List<MetadataBlockRef>>(StringComparer.Ordinal);
            var volumeInfo = new Dictionary<string, RemoteVolume>(StringComparer.Ordinal);
            var metaStates = new Dictionary<long, MetadataRecreateState>();

            await foreach (var info in restoredb.GetMissingMetadataBlocksAsync(cancellationToken).ConfigureAwait(false))
            {
                var metadataId = info.MetadataId;
                var metaLength = info.MetaLength;
                var blockIndex = info.BlockIndex;
                var blockHash = info.BlockHash;
                var blockSize = info.BlockSize;
                var volumeName = info.VolumeName;
                var volumeHash = info.VolumeHash;
                var volumeSize = info.VolumeSize;

                if (string.IsNullOrEmpty(volumeName) || string.IsNullOrEmpty(blockHash) || blockSize <= 0)
                    continue;

                if (!metaStates.TryGetValue(metadataId, out var state))
                    metaStates[metadataId] = state = new MetadataRecreateState(metadataId, metaLength);
                state.ExpectedBlockCount++;

                if (!volumeBlocks.TryGetValue(volumeName, out var list))
                    volumeBlocks[volumeName] = list = new List<MetadataBlockRef>();
                list.Add(new MetadataBlockRef(metadataId, blockIndex, blockHash, blockSize));

                if (!volumeInfo.ContainsKey(volumeName))
                    volumeInfo[volumeName] = new RemoteVolume(volumeName, volumeHash, volumeSize);
            }

            if (volumeInfo.Count == 0)
                return;

            Logging.Log.WriteInformationMessage(LOGTAG, "RestoringMetadataContent", "Restoring metadata content into the database by downloading {0} block volume(s)", volumeInfo.Count);

            // Download all required block volumes and extract metadata blocks.
            var volumesToDownload = volumeInfo.Values.Cast<IRemoteVolume>().ToList();
            await foreach (var (download, name) in DownloadOverlappedAsync(backendManager, volumesToDownload, cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await download.ConfigureAwait(false);
                }
                catch (Exception ex) when (CanContinueWithout(download))
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "MetadataVolumeProcessingFailed", ex, "Failed to process block volume {0} for metadata content restore", name);
                    continue;
                }

                var (tmpfile, _, _) = await download.ConfigureAwait(false);
                using (tmpfile)
                {
                    if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                        return;

                    if (!volumeBlocks.TryGetValue(name, out var blocksForVolume) || blocksForVolume.Count == 0)
                        continue;

                    try
                    {
                        using var reader = new BlockVolumeReader(RestoreHandler.GetCompressionModule(name), tmpfile, m_options, name);

                        foreach (var bref in blocksForVolume)
                        {
                            if (!metaStates.TryGetValue(bref.MetadataId, out var state))
                                continue;

                            // Already captured
                            if (state.Blocks.ContainsKey(bref.BlockIndex))
                                continue;

                            if (bref.BlockSize > int.MaxValue)
                            {
                                Logging.Log.WriteWarningMessage(LOGTAG, "MetadataBlockTooLarge", null, "Skipping metadata block {0} for metadataset {1} because block size {2} exceeds supported range", bref.BlockHash, bref.MetadataId, bref.BlockSize);
                                continue;
                            }

                            var buf = new byte[(int)bref.BlockSize];
                            var read = reader.ReadBlock(bref.BlockHash, buf);
                            if (read != buf.Length)
                            {
                                // Trim buffer to actual read length.
                                Array.Resize(ref buf, read);
                            }

                            state.Blocks[bref.BlockIndex] = buf;

                            // If we have all blocks for this metadataset, assemble and store content now.
                            if (state.Blocks.Count == state.ExpectedBlockCount)
                            {
                                try
                                {
                                    var ms = new MemoryStream(checked((int)Math.Min(state.MetaLength, int.MaxValue)));
                                    foreach (var kvp in state.Blocks.OrderBy(x => x.Key))
                                    {
                                        if (ms.Length >= state.MetaLength)
                                            break;

                                        var remaining = state.MetaLength - ms.Length;
                                        var take = (int)Math.Min(remaining, kvp.Value.LongLength);
                                        await ms.WriteAsync(kvp.Value, 0, take);
                                    }

                                    if (ms.Length != state.MetaLength)
                                    {
                                        Logging.Log.WriteWarningMessage(LOGTAG, "MetadataContentIncomplete", null, "Failed to restore metadataset content for {0}: expected {1} bytes, got {2} bytes", state.MetadataId, state.MetaLength, ms.Length);
                                    }
                                    else
                                    {
                                        var content = Library.Utility.Utility.GetStringWithoutBOM(ms, false);
                                        await restoredb.SetMetadataContentAsync(state.MetadataId, content, cancellationToken).ConfigureAwait(false);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logging.Log.WriteWarningMessage(LOGTAG, "MetadataContentRestoreFailed", ex, "Failed to restore metadataset content for {0}", state.MetadataId);
                                }
                                finally
                                {
                                    metaStates.Remove(state.MetadataId);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "MetadataVolumeProcessingFailed", ex, "Failed to process block volume {0} for metadata content restore", name);
                        if (ex.IsAbortException())
                            throw;
                    }
                }
            }
        }

        /// <summary>
        /// Recreate a fileset from the remote filelist. The caller commits it, together with
        /// what else must be stored with it.
        /// </summary>
        /// <param name="restoredb">The database to restore to.</param>
        /// <param name="compressor">The compression module to use.</param>
        /// <param name="filesetid">The ID of the fileset to recreate.</param>
        /// <param name="options">The options to use for the operation.</param>
        /// <param name="filter">The filter to apply to the files.</param>
        /// <param name="cancellationToken">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that completes when the fileset has been recreated.</returns>
        public static async Task RecreateFilesetFromRemoteListAsync(LocalRecreateDatabase restoredb, ICompression compressor, long filesetid, Options options, IFilter? filter, CancellationToken cancellationToken)
        {
            var blocksize = options.Blocksize;
            var hashes_pr_block = blocksize / options.BlockhashSize;

            // retrieve fileset data from dlist
            var filesetData = VolumeReaderBase.GetFilesetData(compressor, options);

            // update fileset using filesetData
            await restoredb
                .UpdateFullBackupStateInFilesetAsync(filesetid, filesetData.IsFullBackup, cancellationToken)
                .ConfigureAwait(false);

            // The fileset was created from the time in the filename. A dlist file that
            // replaced an earlier one has a new name, and therefore a new time, so it
            // records the time of the fileset it describes. Use that when it is present.
            var recordedTime = filesetData.GetFilesetTime();
            if (recordedTime.HasValue)
                await restoredb
                    .UpdateFilesetTimestampAsync(filesetid, recordedTime.Value, cancellationToken)
                    .ConfigureAwait(false);

            // The source paths the backup had problems with, when the dlist file records them
            await restoredb
                .UpdateFilesetPathCountsAsync(filesetid, filesetData.GetPathCounts(), cancellationToken)
                .ConfigureAwait(false);
            // A repair recreates a fileset that already has them
            await restoredb.ClearFilesetFailedPathsAsync(filesetid, cancellationToken).ConfigureAwait(false);
            await restoredb
                .AddFilesetFailedPathsAsync(filesetid, VolumeReaderBase.GetFailedPathsData(compressor), cancellationToken)
                .ConfigureAwait(false);

            // clear any existing fileset entries
            await restoredb.ClearFilesetEntriesAsync(filesetid, cancellationToken).ConfigureAwait(false);

            using (var filelistreader = new FilesetVolumeReader(compressor, options))
            {
                foreach (var fe in filelistreader.Files.Where(x => Library.Utility.FilterExpression.Matches(filter, x.Path)))
                {
                    try
                    {
                        var expectedmetablocks = (fe.Metasize + blocksize - 1) / blocksize;
                        var expectedmetablocklisthashes = (expectedmetablocks + hashes_pr_block - 1) / hashes_pr_block;
                        if (expectedmetablocks <= 1) expectedmetablocklisthashes = 0;

                        if (!options.AllowRestoreOutsideTargetDirectory)
                        {
                            // Check for cross-platform rooted paths
                            var isAbsolute =
                                (fe.Path.Length > 0 && fe.Path[0] == '/') ||
                                (fe.Path.Length > 2 && fe.Path[1] == ':' && (fe.Path[2] == '\\' || fe.Path[2] == '/')) ||
                                fe.Path.StartsWith("\\\\");

                            // Check for relative path segments (accounting for mixed path separators)
                            var normalizedPath = fe.Path.Replace('\\', '/');
                            var hasRelativeSegments = normalizedPath.Contains("/../")
                                || normalizedPath.EndsWith("/..")
                                || normalizedPath.StartsWith("../");

                            if (hasRelativeSegments)
                            {
                                Logging.Log.WriteWarningMessage(LOGTAG, "PathTraversalDetected", null, "Path traversal detected in path: {0}", fe.Path);
                                continue;
                            }

                            if (!Path.IsPathFullyQualified(fe.Path) && !isAbsolute)
                            {
                                Logging.Log.WriteWarningMessage(LOGTAG, "InvalidPath", null, "Invalid path: {0}", fe.Path);
                                continue;
                            }
                        }

                        var metadataid = long.MinValue;
                        var split = LocalDatabase.SplitIntoPrefixAndName(fe.Path);
                        var prefixid = await restoredb
                            .GetOrCreatePathPrefixAsync(split.Key, cancellationToken)
                            .ConfigureAwait(false);

                        switch (fe.Type)
                        {
                            case FilelistEntryType.Folder:
                                metadataid = await restoredb
                                    .AddMetadatasetAsync(fe.Metahash, fe.Metasize, fe.MetaBlocklistHashes, expectedmetablocklisthashes, cancellationToken)
                                    .ConfigureAwait(false);
                                await restoredb
                                    .AddDirectoryEntryAsync(filesetid, prefixid, split.Value, fe.Time, metadataid, cancellationToken)
                                    .ConfigureAwait(false);

                                break;
                            case FilelistEntryType.File:
                                var expectedblocks = (fe.Size + blocksize - 1) / blocksize;
                                var expectedblocklisthashes = (expectedblocks + hashes_pr_block - 1) / hashes_pr_block;
                                if (expectedblocks <= 1) expectedblocklisthashes = 0;

                                var blocksetid = await restoredb
                                    .AddBlocksetAsync(fe.Hash, fe.Size, fe.BlocklistHashes, expectedblocklisthashes, cancellationToken)
                                    .ConfigureAwait(false);
                                metadataid = await restoredb
                                    .AddMetadatasetAsync(fe.Metahash, fe.Metasize, fe.MetaBlocklistHashes, expectedmetablocklisthashes, cancellationToken)
                                    .ConfigureAwait(false);
                                await restoredb
                                    .AddFileEntryAsync(filesetid, prefixid, split.Value, fe.Time, blocksetid, metadataid, cancellationToken)
                                    .ConfigureAwait(false);

                                if (fe.Size <= blocksize && fe.Size > 0)
                                {
                                    if (!string.IsNullOrWhiteSpace(fe.Blockhash))
                                        await restoredb
                                            .AddSmallBlocksetLinkAsync(fe.Hash, fe.Blockhash, fe.Blocksize, cancellationToken)
                                            .ConfigureAwait(false);
                                    else if (options.BlockHashAlgorithm == options.FileHashAlgorithm)
                                        await restoredb
                                            .AddSmallBlocksetLinkAsync(fe.Hash, fe.Hash, fe.Size, cancellationToken)
                                            .ConfigureAwait(false);
                                    else
                                        Logging.Log.WriteWarningMessage(LOGTAG, "MissingBlockHash", null, "No block hash found for file: {0}", fe.Path);
                                }

                                break;
                            case FilelistEntryType.Symlink:
                                metadataid = await restoredb
                                    .AddMetadatasetAsync(fe.Metahash, fe.Metasize, fe.MetaBlocklistHashes, expectedmetablocklisthashes, cancellationToken)
                                    .ConfigureAwait(false);
                                await restoredb
                                    .AddSymlinkEntryAsync(filesetid, prefixid, split.Value, fe.Time, metadataid, cancellationToken)
                                    .ConfigureAwait(false);
                                break;
                            default:
                                Logging.Log.WriteWarningMessage(LOGTAG, "SkippingUnknownFileEntry", null, "Skipping file-entry with unknown type {0}: {1} ", fe.Type, fe.Path);
                                break;
                        }

                        if (fe.Metasize <= blocksize && (fe.Type == FilelistEntryType.Folder || fe.Type == FilelistEntryType.File || fe.Type == FilelistEntryType.Symlink))
                        {
                            if (!string.IsNullOrWhiteSpace(fe.Metablockhash))
                                await restoredb
                                    .AddSmallBlocksetLinkAsync(fe.Metahash, fe.Metablockhash, fe.Metasize, cancellationToken)
                                    .ConfigureAwait(false);
                            else if (options.BlockHashAlgorithm == options.FileHashAlgorithm)
                                await restoredb
                                    .AddSmallBlocksetLinkAsync(fe.Metahash, fe.Metahash, fe.Metasize, cancellationToken)
                                    .ConfigureAwait(false);
                            else
                                Logging.Log.WriteWarningMessage(LOGTAG, "MissingMetadataBlockHash", null, "No block hash found for file metadata: {0}", fe.Path);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "FileEntryProcessingFailed", ex, "Failed to process file-entry: {0}", fe.Path);
                    }
                }
            }
        }

        /// <summary>
        /// Look in the database for filenames similar to the current filename, but with a different compression and encryption module.
        /// </summary>
        /// <param name="filename">The filename read and written.</param>
        /// <param name="restoredb">The database to query.</param>
        /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
        /// <returns>The volume id of the item.</returns>
        public static async Task<(long, string)> ProbeForMatchingFilenameAsync(string filename, LocalRecreateDatabase restoredb, CancellationToken cancellationToken)
        {
            var p = VolumeBase.ParseFilename(filename);
            if (p != null)
            {
                foreach (var compmodule in Library.DynamicLoader.CompressionLoader.Keys)
                    foreach (var encmodule in Library.DynamicLoader.EncryptionLoader.Keys.Union([""]))
                    {
                        var testfilename = VolumeBase.GenerateFilename(p.FileType, p.Prefix, p.Guid, p.Time, compmodule, encmodule);
                        var tvid = await restoredb
                            .GetRemoteVolumeIDAsync(testfilename, cancellationToken)
                            .ConfigureAwait(false);

                        if (tvid >= 0)
                        {
                            Logging.Log.WriteWarningMessage(LOGTAG, "RewritingFilenameMapping", null, "Unable to find volume {0}, but mapping to matching file {1}", filename, testfilename);
                            filename = testfilename;
                            return (tvid, filename);
                        }
                    }
            }

            return (-1, filename);
        }

        public void Dispose()
        {
        }
    }
}
