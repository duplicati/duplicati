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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using Microsoft.Data.Sqlite;

namespace Duplicati.Library.Main.Operation
{
    internal class PurgeFilesHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<PurgeFilesHandler>();
        protected readonly Options m_options;
        protected readonly PurgeFilesResults m_result;

        public PurgeFilesHandler(Options options, PurgeFilesResults result)
        {
            m_options = options;
            m_result = result;
        }

        /// <summary>
        /// Finds the time for a fileset that replaces an existing one, between the filesets next to it
        /// </summary>
        /// <param name="db">The database with the registered filelist names</param>
        /// <param name="options">The options to use for the filename</param>
        /// <param name="original">The time of the fileset that is replaced</param>
        /// <param name="previous">The time of the fileset before it, or <c>null</c> if it is the oldest</param>
        /// <param name="next">The time of the fileset after it, or <c>null</c> if it is the newest</param>
        /// <param name="token">The cancellation token</param>
        /// <param name="reserved">Filelist names that are taken but not registered yet</param>
        /// <returns>The time to use, or <c>null</c> if there is none</returns>
        internal static Task<DateTime?> FindReplacementTimeAsync(Database.Local.LocalDatabase db, Options options, DateTime original, DateTime? previous, DateTime? next, CancellationToken token, ISet<string>? reserved = null)
            => FilesetVolumeWriter.FindUnusedReplacementTimeAsync(
                async (name, ct) => (reserved != null && reserved.Contains(name)) || await db.GetRemoteVolumeIDAsync(name, ct).ConfigureAwait(false) >= 0,
                options, original, previous, next, token);

        /// <summary>
        /// Removes a fileset from the database, marks its filelist for deletion, and commits
        /// </summary>
        /// <param name="db">The database to use</param>
        /// <param name="timestamp">The time of the fileset</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>A task that completes when the change is committed</returns>
        private static async Task DropFilesetAsync(Database.Local.LocalPurgeDatabase db, DateTime timestamp, CancellationToken token)
        {
            var lst = await db
                .DropFilesetsFromTableAsync([timestamp], token)
                .ToArrayAsync(cancellationToken: token)
                .ConfigureAwait(false);
            foreach (var f in lst)
                await db
                    .UpdateRemoteVolumeAsync(f.Key, RemoteVolumeState.Deleting, f.Value, null, token)
                    .ConfigureAwait(false);

            await db.Transaction.CommitAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Removes a replacement fileset that could not be uploaded, so the next operation does not
        /// see it as a backup that was interrupted. A failure is logged, as the upload error is reported.
        /// </summary>
        /// <param name="backendManager">The backend manager to use</param>
        /// <param name="db">The database to use</param>
        /// <param name="fileset">The ID and time of the replacement fileset</param>
        /// <returns>A task that completes when the fileset is removed</returns>
        private static async Task DropReplacementAsync(IBackendManager backendManager, Database.Local.LocalPurgeDatabase db, KeyValuePair<long, DateTime> fileset)
        {
            try
            {
                // The purge may have been cancelled, so its token is not used. The pending messages
                // hold the renames from the retries, which need the volume to be in the database.
                await db.Transaction.RollBackAsync(CancellationToken.None).ConfigureAwait(false);
                await backendManager.FlushPendingMessagesAsync(db, CancellationToken.None).ConfigureAwait(false);

                // A filelist that is being uploaded is not accepted when the fileset is removed.
                // The name is read here, as a retry gives the filelist another name.
                var name = await db.GetRemoteVolumeNameForFilesetAsync(fileset.Key, CancellationToken.None).ConfigureAwait(false);
                await db.UpdateRemoteVolumeAsync(name, RemoteVolumeState.Deleting, -1, null, CancellationToken.None).ConfigureAwait(false);
                await DropFilesetAsync(db, fileset.Value, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "DropReplacementFilesetFailed", ex, "Failed to remove the fileset from {0}, which was not uploaded: {1}", fileset.Value.ToLocalTime(), ex.Message);
            }
        }

        /// <summary>
        /// Purges files from the backup
        /// </summary>
        /// <param name="backendManager">The backend manager to use</param>
        /// <param name="paths">The paths to purge, or <c>null</c> to purge what the filter selects</param>
        /// <param name="filter">The filter to apply inside the paths; an entry it leaves out is not purged</param>
        /// <returns>A task that completes when the files are purged</returns>
        public async Task RunAsync(IBackendManager backendManager, string[]? paths, IFilter? filter)
        {
            // Blank paths select nothing, and must not widen the purge to everything the filter does not exclude
            if (paths != null && paths.Length > 0 && new FilterExpression(paths).Empty)
                throw new UserInformationException("Cannot purge with only blank paths.", "EmptyFilterPurgeNotAllowed");

            // The filter is applied inside the selected paths, the same way a restore does it
            filter = PathSelectionFilter.Create(paths, filter);
            if (filter.Empty)
                throw new UserInformationException("Cannot purge with an empty filter, as that would cause all files to be removed.\nTo remove an entire backup set, use the \"delete\" command.", "EmptyFilterPurgeNotAllowed");

            if (!System.IO.File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "DatabaseDoesNotExist");

            await using var db = await Database.Local.LocalPurgeDatabase.CreateAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            await DoRunAsync(backendManager, db, filter, null, 0, 1).ConfigureAwait(false);
            await db
                .VerifyConsistencyAsync(m_options.Blocksize, m_options.BlockhashSize, true, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
        }

        public Task RunAsync(IBackendManager backendManager, Database.Local.LocalPurgeDatabase db, float pgoffset, float pgspan, Func<SqliteCommand, long, string, Task<int>> filtercommand)
            => DoRunAsync(backendManager, db, null, filtercommand, pgoffset, pgspan);

        private async Task DoRunAsync(IBackendManager backendManager, Database.Local.LocalPurgeDatabase db, IFilter? filter, Func<SqliteCommand, long, string, Task<int>>? filtercommand, float pgoffset, float pgspan)
        {
            m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.PurgeFiles_Begin);
            Logging.Log.WriteInformationMessage(LOGTAG, "StartingPurge", "Starting purge operation");

            var doCompactStep = !m_options.NoAutoCompact && filtercommand == null;

            if (await db.PartiallyRecreatedAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                throw new UserInformationException("The purge command does not work on partially recreated databases", "PurgeNotAllowedOnPartialDatabase");

            if (await db.RepairInProgressAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false) && filtercommand == null)
                throw new UserInformationException(string.Format("The purge command does not work on an incomplete database, try the {0} operation.", "purge-broken-files"), "PurgeNotAllowedOnIncompleteDatabase");

            // A selection that matches no fileset must stop the purge, not widen it to every fileset
            var versions = await db
                .GetSelectedFilesetIDsAsync(m_options.Time, m_options.Version, m_result.TaskControl.ProgressToken)
                .OrderByDescending(x => x)
                .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            if (versions.Length <= 0)
                throw new UserInformationException("No filesets matched the supplied time or versions", "NoFilesetFoundForTimeOrVersion");

            await Utility.UpdateOptionsFromDbAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            // Earlier versions left files in the database when the filelist of an interrupted backup was removed
            var orphans = await db.RemoveOrphanFilesAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            if (orphans != 0 && m_options.Dryrun)
                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldRemoveOrphanFiles", "Would remove {0} file(s) that no version lists from the database", orphans);
            else if (orphans != 0)
                Logging.Log.WriteInformationMessage(LOGTAG, "RemovedOrphanFiles", "Removed {0} file(s) that no version lists from the database", orphans);

            if (filtercommand == null)
            {
                await db.VerifyConsistencyAsync(m_options.Blocksize, m_options.BlockhashSize, false, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

                if (m_options.NoBackendverification)
                    await FilelistProcessor.VerifyLocalListAsync(backendManager, db, m_options.Dryrun, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                else
                    await FilelistProcessor.VerifyRemoteListAsync(backendManager, m_options, db, m_result.BackendWriter, null, null, logErrors: true, verifyMode: FilelistProcessor.VerifyMode.VerifyStrict, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            }

            var filesets = await db
                .FilesetTimesAsync(m_result.TaskControl.ProgressToken)
                .OrderByDescending(x => x.Value)
                .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            // The check of the remote files removes the version of a backup that was stopped before
            // its first upload. The versions are selected before that, so that their numbers are the
            // ones that a listing shows, and such a version has no files to purge.
            var unfinished = versions.Except(filesets.Select(x => x.Key)).ToArray();
            if (unfinished.Length > 0)
            {
                versions = versions.Except(unfinished).ToArray();
                if (versions.Length == 0)
                    throw new UserInformationException("The selected version is from a backup that did not finish, so it has no files to purge", "NoFilesetFoundForTimeOrVersion");

                Logging.Log.WriteInformationMessage(LOGTAG, "SkippingUnfinishedVersions", "Skipping {0} version(s) from a backup that did not finish", unfinished.Length);
            }

            var versionprogress = ((doCompactStep ? 0.75f : 1.0f) / versions.Length) * pgspan;
            var currentprogress = pgoffset;
            var progress = 0;

            m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.PurgeFiles_Process);
            m_result.OperationProgressUpdater.UpdateProgress(currentprogress);

            // If we crash now, it is possible that the remote storage contains partial files
            if (!m_options.Dryrun)
                await db.TerminatedWithActiveUploadsAsync(m_result.TaskControl.ProgressToken, true).ConfigureAwait(false);

            // Reverse makes sure we re-write the old versions first
            foreach (var versionid in versions.Reverse())
            {
                progress++;
                Logging.Log.WriteVerboseMessage(LOGTAG, "ProcessingFilelistVolumes", "Processing filelist volume {0} of {1}", progress, versions.Length);

                (var _, var tsOriginal, var ix) = filesets.Select((x, i) => (x.Key, x.Value, i)).FirstOrDefault(x => x.Key == versionid);
                if (ix < 0 || tsOriginal.Ticks == 0)
                    throw new InvalidProgramException(string.Format("Fileset was reported with id {0}, but could not be found?", versionid));

                var prevfilename = await db.GetRemoteVolumeNameForFilesetAsync(filesets[ix].Key, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
                var tsPrevious = ix + 1 < filesets.Length ? filesets[ix + 1].Value : (DateTime?)null;
                var tsNext = ix != 0 ? filesets[ix - 1].Value : (DateTime?)null;
                var ts = await FindReplacementTimeAsync(db, m_options, tsOriginal, tsPrevious, tsNext, m_result.TaskControl.ProgressToken).ConfigureAwait(false)
                    ?? throw new UserInformationException(string.Format("Unable to create a new fileset for {0} because there is no unused timestamp between the previous fileset at {1} and the next fileset at {2}", prevfilename, tsPrevious?.ToLocalTime().ToString() ?? "-", tsNext?.ToLocalTime().ToString() ?? "-"), "NoUnusedFilesetTimestamp");

                await using (var tempset = await db.CreateTemporaryFilesetAsync(versionid, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                {
                    tempset.ReducedPurgeStatistics = m_options.ReducedPurgeStatistics;
                    // The filter is given when there is no filter command
                    if (filtercommand == null)
                        await tempset.ApplyFilterAsync(filter!, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    else
                        await tempset.ApplyFilterAsync(filtercommand, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);

                    if (tempset.RemovedFileCount + tempset.UpdatedFileCount == 0)
                    {
                        Logging.Log.WriteInformationMessage(LOGTAG, "NotWritingNewFileset", "Not writing a new fileset for {0} as it was not changed", prevfilename);
                        currentprogress += versionprogress;
                        await db.Transaction
                            .RollBackAsync()
                            .ConfigureAwait(false);
                        continue;
                    }
                    else if (filtercommand == null && (await db.GetRemoteVolumeFromFilesetIDAsync(versionid, m_result.TaskControl.ProgressToken).ConfigureAwait(false)).LockExpirationTime is { } lockExpiration && DeleteHandler.HasActiveLock(lockExpiration))
                    {
                        // The filelist cannot be deleted, so replacing it would leave both on the destination.
                        // A purge of broken files goes on, as the version cannot be used as it is.
                        Logging.Log.WriteWarningMessage(LOGTAG, "SkipPurgeLockedFileset", null, "Not purging {0} file(s) from the version at {1} because its filelist {2} has an active lock until {3:u}", tempset.RemovedFileCount, tsOriginal.ToLocalTime(), prevfilename, lockExpiration.ToUniversalTime());
                        currentprogress += versionprogress;
                        await db.Transaction
                            .RollBackAsync()
                            .ConfigureAwait(false);
                        continue;
                    }
                    else
                    {
                        using (var tf = new TempFile())
                        using (var vol = new FilesetVolumeWriter(m_options, ts, await db.HasRawFileNamesAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false)) { IsRemoteNameTaken = FilesetVolumeWriter.NameTakenIn(db) })
                        {
                            var isOriginalFilesetFullBackup = await db
                                .IsFilesetFullBackupAsync(tsOriginal, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            var newids = await tempset
                                .ConvertToPermanentFilesetAsync(vol.RemoteFilename, ts, isOriginalFilesetFullBackup, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            vol.VolumeID = newids.Item1;
                            // A later version is placed between its neighbours, so they must have their new times
                            filesets[ix] = new KeyValuePair<long, DateTime>(newids.Item2, ts);
                            var pathCounts = await db.GetFilesetPathCountsAsync(versionid, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            await db.UpdateFilesetPathCountsAsync(newids.Item2, pathCounts, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            await db.CopyFilesetFailedPathsAsync(versionid, newids.Item2, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                            vol.CreateFilesetFile(isOriginalFilesetFullBackup, pathCounts: pathCounts);
                            vol.AddFailedPathsFile(await db.GetFilesetFailedPathsAsync(newids.Item2, m_result.TaskControl.ProgressToken)
                                .ToListAsync(m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false));
                            // The original fileset keeps its label in the database until it is removed after the
                            // upload, so a purge that is stopped does not leave two versions with the same name
                            await vol.AddLabelsFileAsync(db, tsOriginal, ts, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

                            Logging.Log.WriteInformationMessage(LOGTAG, "ReplacingFileset", "Replacing fileset {0} with {1} which has with {2} fewer file(s) ({3} reduction)", prevfilename, vol.RemoteFilename, tempset.RemovedFileCount, Library.Utility.Utility.FormatSizeString(tempset.RemovedFileSize));

                            await db
                                .WriteFilesetAsync(vol, newids.Item2, m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);

                            m_result.RemovedFileSize += tempset.RemovedFileSize;
                            m_result.RemovedFileCount += tempset.RemovedFileCount;
                            m_result.UpdatedFileCount += tempset.UpdatedFileCount;
                            m_result.RewrittenFileLists++;

                            currentprogress += (versionprogress / 2);
                            m_result.OperationProgressUpdater.UpdateProgress(currentprogress);

                            if (m_options.Dryrun || m_options.FullResult)
                            {
                                await foreach (var fe in tempset.ListAllDeletedFilesAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                                {
                                    var msg = string.Format("  Purging file {0} ({1})", fe.Key, Library.Utility.Utility.FormatSizeString(fe.Value));

                                    Logging.Log.WriteProfilingMessage(LOGTAG, "PurgeFile", msg);
                                    Logging.Log.WriteVerboseMessage(LOGTAG, "PurgeFile", msg);

                                    if (m_options.Dryrun)
                                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldPurgeFile", msg);
                                }

                                if (m_options.Dryrun)
                                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldWriteRemoteFiles", "Would write files to remote storage");

                                Logging.Log.WriteVerboseMessage(LOGTAG, "WritingRemoteFiles", "Writing files to remote storage");
                            }

                            if (m_options.Dryrun)
                            {
                                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldUploadAndDelete", "Would upload file {0} ({1}) and delete file {2}, removing {3} files", vol.RemoteFilename, Library.Utility.Utility.FormatSizeString(vol.Filesize), prevfilename, tempset.RemovedFileCount);
                                await db.Transaction
                                    .RollBackAsync()
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await db
                                    .UpdateRemoteVolumeAsync(vol.RemoteFilename, RemoteVolumeState.Uploading, -1, null, m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);
                                await db.Transaction
                                    .CommitAsync(m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false);

                                // The original fileset is kept until its replacement is on the destination,
                                // as the version is lost if the purge stops when neither of them is there
                                try
                                {
                                    await backendManager.PutAsync(vol, null, null, true, async () =>
                                    {
                                        await backendManager.FlushPendingMessagesAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                        // This commit mimics the pre-
                                        // Microsoft.Data.Sqlite backend way of not
                                        // passing down a transaction, but maybe is
                                        // not needed anymore.
                                        await db.Transaction
                                            .CommitAsync(m_result.TaskControl.ProgressToken)
                                            .ConfigureAwait(false);
                                    }, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                }
                                catch
                                {
                                    await DropReplacementAsync(backendManager, db, filesets[ix]).ConfigureAwait(false);
                                    throw;
                                }

                                // Not cancelled, as the version would be in the backup twice
                                await backendManager.FlushPendingMessagesAsync(db, CancellationToken.None).ConfigureAwait(false);
                                await db.CopyFilesetLabelAsync(versionid, newids.Item2, CancellationToken.None).ConfigureAwait(false);
                                await DropFilesetAsync(db, tsOriginal, CancellationToken.None).ConfigureAwait(false);
                                await backendManager.DeleteAsync(prevfilename, -1, true, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                            }
                        }
                    }
                }

                currentprogress += (versionprogress / 2);
                m_result.OperationProgressUpdater.UpdateProgress(currentprogress);
            }

            if (!m_options.Dryrun)
                await db
                    .TerminatedWithActiveUploadsAsync(m_result.TaskControl.ProgressToken, false)
                    .ConfigureAwait(false);

            if (doCompactStep)
            {
                if (m_result.RewrittenFileLists == 0)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "SkippingCompacting", "Skipping compacting as no new volumes were written");
                }
                else
                {
                    m_result.OperationProgressUpdater.UpdateProgress(pgoffset + (0.75f * pgspan));
                    m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.PurgeFiles_Compact);
                    m_result.CompactResults = new CompactResults(m_result);
                    await using var cdb = await Database.Local.LocalDeleteDatabase.CreateAsync(db, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    await new CompactHandler(m_options, (CompactResults)m_result.CompactResults, (pgoffset + (0.75f * pgspan), 0.25f * pgspan))
                        .DoCompactAsync(cdb, true, backendManager)
                        .ConfigureAwait(false);

                    // The compact step records the volumes it would upload and delete in the database
                    // as it goes, but in dry-run nothing is uploaded or deleted, so that bookkeeping
                    // must be discarded. Committing it would make the next real run delete the
                    // original volumes and then fail on the replacements that were never uploaded.
                    if (m_options.Dryrun)
                        await cdb.Transaction
                            .RollBackAsync("PostCompact", true, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                    else
                        await cdb.Transaction
                            .CommitAsync("PostCompact", true, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);
                }

                m_result.OperationProgressUpdater.UpdateProgress(pgoffset + pgspan);
                m_result.OperationProgressUpdater.UpdatePhase(OperationPhase.PurgeFiles_Complete);

                await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            }
        }
    }
}
