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
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation.Backup;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation
{
    internal class RepairHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<RepairHandler>();
        private readonly Options m_options;
        private readonly RepairResults m_result;

        /// <summary>
        /// Creates the snapshot used to read source files that could not be opened directly
        /// while recreating a dblock volume; follows the snapshot-policy and backupread-policy options.
        /// Can be replaced by tests.
        /// </summary>
        internal static Func<IEnumerable<string>, Options, ISnapshotService> CreateSnapshotForLockedFiles =
            (paths, options) => Common.SourceProviderFactory.GetFileSnapshotService(paths, [], options);

        public RepairHandler(Options options, RepairResults result)
        {
            m_options = options;
            m_result = result;

            if (options.AllowPassphraseChange)
                throw new UserInformationException(Strings.Common.PassphraseChangeUnsupported, "PassphraseChangeUnsupported");
        }

        public async Task RunAsync(IBackendManager backendManager, IFilter? filter)
        {
            if (!File.Exists(m_options.Dbpath))
            {
                await RunRepairLocalAsync(backendManager, filter).ConfigureAwait(false);
                await RunRepairCommonOnRecreatedDatabaseAsync().ConfigureAwait(false);
                await RunRefreshLockInfoAfterRecreateAsync(backendManager).ConfigureAwait(false);

                m_result.EndTime = DateTime.UtcNow;
                return;
            }

            long knownRemotes = -1;
            try
            {
                await using var db =
                    await LocalRepairDatabase.CreateRepairDatabaseAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                knownRemotes = await db
                    .GetRemoteVolumesAsync(m_result.TaskControl.ProgressToken)
                    .CountAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
            }
            // An abort cancels the read, which says nothing about the database. Treating it as
            // unreadable would set a healthy database aside and start recreating it, so the
            // repair stops instead.
            catch (Exception) when (m_result.TaskControl.ProgressToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "FailedToReadLocalDatabase", ex, "Failed to read local db {0}, error: {1}", m_options.Dbpath, ex.Message);
            }

            if (knownRemotes <= 0)
            {
                string? previousDatabase = null;
                if (m_options.Dryrun)
                {
                    Logging.Log.WriteDryrunMessage(LOGTAG, "PerformingDryrunRecreate", "Performing dryrun recreate");
                }
                else
                {
                    var baseName = Path.ChangeExtension(m_options.Dbpath, "backup");
                    var i = 0;
                    while (File.Exists(baseName) && i++ < 1000)
                        baseName = Path.ChangeExtension(m_options.Dbpath, "backup-" + i.ToString());

                    Logging.Log.WriteInformationMessage(LOGTAG, "RenamingDatabase", "Renaming existing db from {0} to {1}", m_options.Dbpath, baseName);
                    File.Move(m_options.Dbpath, baseName);
                    previousDatabase = baseName;
                }

                await RunRepairLocalAsync(backendManager, filter, previousDatabase).ConfigureAwait(false);
                await RunRepairCommonOnRecreatedDatabaseAsync().ConfigureAwait(false);
                await RunRefreshLockInfoAfterRecreateAsync(backendManager).ConfigureAwait(false);

                m_result.EndTime = DateTime.UtcNow;
                return;
            }
            else
            {
                var databaseNeedsRepair = await RunRepairCommonAsync().ConfigureAwait(false);

                // A real run repairs the database before it compares the database with the destination.
                // A dry run leaves the database as it is, so that comparison would only report what the database repair fixes.
                if (m_options.Dryrun && databaseNeedsRepair)
                {
                    Logging.Log.WriteDryrunMessage(LOGTAG, "SkippingRemoteRepair", "Would check the destination once the database is repaired");
                }
                else
                {
                    await RunRepairBrokenFilesetsAsync(backendManager).ConfigureAwait(false);
                    await RunRepairRemoteAsync(backendManager, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                }
            }

            // Optionally refresh lock information from the backend
            if (m_options.RepairRefreshLockInfo)
                await RunRefreshLockInfoAsync(backendManager).ConfigureAwait(false);

            m_result.EndTime = DateTime.UtcNow;

        }

        /// <summary>
        /// Refreshes the lock information in the database that the recreate has just written, if asked to.
        /// As with the database checks, a dry run has no recreated database left to refresh it in.
        /// </summary>
        /// <param name="backendManager">The backend manager</param>
        /// <returns>A task that completes when the refresh is finished.</returns>
        private async Task RunRefreshLockInfoAfterRecreateAsync(IBackendManager backendManager)
        {
            if (!m_options.RepairRefreshLockInfo)
                return;

            if (m_options.Dryrun)
            {
                Logging.Log.WriteDryrunMessage(LOGTAG, "SkippingLockRefreshOnRecreate", "Would refresh the lock information in the recreated database");
                return;
            }

            await RunRefreshLockInfoAsync(backendManager).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the common repair operations on the database that the recreate has just written.
        /// A dry run recreates the database in a temporary file, which is gone by now, so there is nothing to run them on:
        /// the database at the database path is either missing or the one a real run would set aside.
        /// </summary>
        /// <returns>A task that completes when the repair is finished.</returns>
        private async Task RunRepairCommonOnRecreatedDatabaseAsync()
        {
            if (m_options.Dryrun)
            {
                Logging.Log.WriteDryrunMessage(LOGTAG, "SkippingCommonRepairOnRecreate", "Would check the recreated database for duplicate and missing entries");
                return;
            }

            await RunRepairCommonAsync().ConfigureAwait(false);
        }

        public async Task RunRepairLocalAsync(IBackendManager backendManager, IFilter? filter, string? previousDatabase = null)
        {
            m_result.RecreateDatabaseResults = new RecreateDatabaseResults(m_result);
            using (new Logging.Timer(LOGTAG, "RecreateDbForRepair", "Recreate database for repair"))
            using (var f = m_options.Dryrun ? new TempFile() : null)
            {
                if (f != null && File.Exists(f))
                    File.Delete(f);

                var filelistfilter = RestoreHandler.GetNumberedFilelistFilterDelegate(m_options.Time, m_options.Version);

                // Only a recreate of everything can continue where it was interrupted
                var keepProgress = !m_options.Dryrun && filelistfilter == null && !m_options.RepairOnlyPaths && (filter == null || filter.Empty);

                // Set by the controller before the operation runs
                await new RecreateDatabaseHandler(m_options, (RecreateDatabaseResults)m_result.RecreateDatabaseResults)
                    .RunAsync(f != null ? (string)f : m_options.Dbpath!, backendManager, filter, filelistfilter, null, previousDatabase, keepProgress)
                    .ConfigureAwait(false);

                // A full recreate describes the whole destination, so report it as a backup does, for the
                // server to show the versions that are there (a partial one for some versions does not)
                if (!m_options.Dryrun && filelistfilter == null)
                    await AnalyseRecreatedDestinationAsync(backendManager).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Analyses the list of remote files against the recreated database, without changing anything, to fill in the
        /// backend statistics. A failure only leaves them out, as the recreate itself has completed.
        /// </summary>
        /// <param name="backendManager">The backend manager</param>
        private async Task AnalyseRecreatedDestinationAsync(IBackendManager backendManager)
        {
            try
            {
                // Set by the controller before the operation runs
                await using var db = await LocalRepairDatabase.CreateRepairDatabaseAsync(m_options.Dbpath!, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                await FilelistProcessor.RemoteListAnalysisAsync(backendManager, m_options, db, m_result.BackendWriter, null, null, FilelistProcessor.VerifyMode.VerifyOnly, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                m_result.DestinationAnalysed = true;
            }
            catch (Exception ex) when (!m_result.TaskControl.ProgressToken.IsCancellationRequested)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "RecreatedDestinationNotAnalysed", "Could not analyse the destination after the recreate: {0}", ex.Message);
            }
        }

        private async Task RunRepairRemoteAsync(IBackendManager backendManager, CancellationToken cancellationToken)
        {
            if (!File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "RepairDatabaseFileDoesNotExist");

            m_result.OperationProgressUpdater.UpdateProgress(0);

            await using var db =
                await LocalRepairDatabase.CreateRepairDatabaseAsync(m_options.Dbpath, null, cancellationToken)
                    .ConfigureAwait(false);

            try
            {

                await Utility.UpdateOptionsFromDbAsync(db, m_options, cancellationToken)
                    .ConfigureAwait(false);
                await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, cancellationToken)
                    .ConfigureAwait(false);

                if (await db.PartiallyRecreatedAsync(cancellationToken).ConfigureAwait(false))
                    throw new UserInformationException("The database was only partially recreated. This database may be incomplete and the repair process is not allowed to alter remote files as that could result in data loss.", "DatabaseIsPartiallyRecreated");

                if (await db.RepairInProgressAsync(cancellationToken).ConfigureAwait(false))
                    throw new UserInformationException("The database was attempted repaired, but the repair did not complete. This database may be incomplete and the repair process is not allowed to alter remote files as that could result in data loss. To continue, delete the local database and run the repair again, which recreates the database from the remote files.", "DatabaseIsInRepairState");

                // Ensure the database is consistent before we start fixing the remote
                await db
                    .VerifyConsistencyForRepairAsync(m_options.Blocksize, m_options.BlockhashSize, true, cancellationToken)
                    .ConfigureAwait(false);

                // If the last backup failed, guard the incomplete fileset, so we can create a synthetic filelist
                var lastTempFilelist = await db
                    .GetLastIncompleteFilesetVolumeAsync(cancellationToken)
                    .ConfigureAwait(false);
                var tp = await FilelistProcessor.RemoteListAnalysisAsync(backendManager, m_options, db, m_result.BackendWriter, [lastTempFilelist.Name], null, FilelistProcessor.VerifyMode.VerifyAndCleanForced, cancellationToken).ConfigureAwait(false);
                m_result.DestinationAnalysed = true;
                await db.Transaction
                    .CommitAsync("CommitRemoteListAnalysisTransaction", token: cancellationToken)
                    .ConfigureAwait(false);

                var buffer = new byte[m_options.Blocksize];
                var hashsize = m_options.BlockhashSize;

                var missingRemoteFilesets = await db
                    .MissingRemoteFilesetsAsync(cancellationToken)
                    .ToListAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var missingLocalFilesets = await db
                    .MissingLocalFilesetsAsync(cancellationToken)
                    .ToListAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var emptyIndexFiles = await db
                    .EmptyIndexFilesAsync(cancellationToken)
                    .ToListAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var progress = 0;
                var targetProgess =
                    tp.ExtraVolumes.Count() +
                    tp.MissingVolumes.Count() +
                    tp.VerificationRequiredVolumes.Count() +
                    missingRemoteFilesets.Count +
                    missingLocalFilesets.Count +
                    emptyIndexFiles.Count;

                // Find the most recent timestamp from either a fileset or a remote volume
                // The name of a known volume parses
                var mostRecentLocal = await db
                    .GetRemoteVolumesAsync(cancellationToken)
                    .Where(x => x.Type == RemoteVolumeType.Files)
                    .Select(x => VolumeBase.ParseFilename(x.Name)!.Time.ToLocalTime())
                    .Concat(db.FilesetTimesAsync(cancellationToken).Select(x => x.Value.ToLocalTime()))
                    .Append(DateTime.MinValue)
                    .MaxAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var mostRecentRemote = tp.ParsedVolumes.Select(x => x.Time.ToLocalTime()).Append(DateTime.MinValue).Max();
                if (mostRecentLocal < DateTime.UnixEpoch)
                    throw new UserInformationException("The local database has no fileset times. Consider deleting the local database and run the repair operation again.", "LocalDatabaseHasNoFilesetTimes");
                if (mostRecentRemote > mostRecentLocal)
                {
                    if (m_options.RepairIgnoreOutdatedDatabase)
                        Logging.Log.WriteWarningMessage(LOGTAG, "RemoteFilesNewerThanLocalDatabase", null, "The remote files are newer ({0}) than the local database ({1}), this is likely because the database is outdated. Continuing as the options force ignoring this.", mostRecentRemote, mostRecentLocal);
                    else
                        throw new UserInformationException($"The remote files are newer ({mostRecentRemote}) than the local database ({mostRecentLocal}), this is likely because the database is outdated. Consider deleting the local database and run the repair operation again. If this is expected, set the option \"--repair-ignore-outdated-database\" ", "RemoteFilesNewerThanLocalDatabase");
                }

                if (m_options.Dryrun)
                {
                    if (!tp.ParsedVolumes.Any() && tp.OtherVolumes.Any())
                    {
                        if (tp.BackupPrefixes.Length == 1)
                            throw new UserInformationException(string.Format("Found no backup files with prefix {0}, but files with prefix {1}, did you forget to set the backup prefix?", m_options.Prefix, tp.BackupPrefixes[0]), "RemoteFolderEmptyWithPrefix");
                        else
                            throw new UserInformationException(string.Format("Found no backup files with prefix {0}, but files with prefixes {1}, did you forget to set the backup prefix?", m_options.Prefix, string.Join(", ", tp.BackupPrefixes)), "RemoteFolderEmptyWithPrefix");
                    }
                    else if (!tp.ParsedVolumes.Any() && tp.ExtraVolumes.Any())
                    {
                        throw new UserInformationException(string.Format("No files were missing, but {0} remote files were, found, did you mean to run recreate-database?", tp.ExtraVolumes.Count()), "NoRemoteFilesMissing");
                    }
                }

                if (tp.ExtraVolumes.Any() || tp.MissingVolumes.Any() || tp.VerificationRequiredVolumes.Any() || missingRemoteFilesets.Any() || missingLocalFilesets.Any() || emptyIndexFiles.Any())
                {
                    if (tp.VerificationRequiredVolumes.Any())
                    {
                        await using var testdb =
                            await LocalTestDatabase.CreateAsync(db, null, cancellationToken)
                                .ConfigureAwait(false);

                        foreach (var n in tp.VerificationRequiredVolumes)
                            try
                            {
                                if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                                {
                                    await backendManager.WaitForEmptyAsync(testdb, cancellationToken).ConfigureAwait(false);
                                    if (!m_options.Dryrun)
                                        await testdb.Transaction
                                            .CommitAsync("CommitEarlyExit", false, cancellationToken)
                                            .ConfigureAwait(false);
                                    else
                                        await testdb.Transaction
                                            .RollBackAsync(cancellationToken)
                                            .ConfigureAwait(false);
                                    return;
                                }

                                progress++;
                                m_result.OperationProgressUpdater.UpdateProgress((float)progress / targetProgess);

                                KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>> res;
                                var (tf, hash, size) = await backendManager.GetWithInfoAsync(n.Name, n.Hash, n.Size, allowParityRepair: true, cancellationToken).ConfigureAwait(false);
                                using (tf)
                                    res =
                                        await TestHandler.TestVolumeInternalsAsync(testdb, n, tf, m_options, 1, cancellationToken)
                                            .ConfigureAwait(false);

                                if (res.Value.Any())
                                    throw new Exception(string.Format("Remote verification failure: {0}", res.Value.First()));

                                if (!m_options.Dryrun)
                                {
                                    Logging.Log.WriteInformationMessage(LOGTAG, "CapturedRemoteFileHash", "Sucessfully captured hash for {0}, updating database", n.Name);
                                    await db
                                        .UpdateRemoteVolumeAsync(n.Name, RemoteVolumeState.Verified, size, hash, cancellationToken)
                                        .ConfigureAwait(false);
                                }

                            }
                            catch (Exception ex)
                            {
                                Logging.Log.WriteErrorMessage(LOGTAG, "RemoteFileVerificationError", ex, "Failed to perform verification for file: {0}, please run verify; message: {1}", n.Name, ex.Message);
                                if (ex.IsAbortException())
                                    throw;
                            }

                        await db.Transaction
                            .CommitAsync("CommitVerificationTransaction", true, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // TODO: It is actually possible to use the extra files if we parse them
                    foreach (var n in tp.ExtraVolumes)
                        try
                        {
                            if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                            {
                                await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                                if (!m_options.Dryrun)
                                    await db.Transaction
                                        .CommitAsync("CommitEarlyExit", false, cancellationToken)
                                        .ConfigureAwait(false);
                                else
                                    await db.Transaction
                                        .RollBackAsync(cancellationToken)
                                        .ConfigureAwait(false);
                                return;
                            }

                            progress++;
                            m_result.OperationProgressUpdater.UpdateProgress((float)progress / targetProgess);

                            // If this is a new index file, we can accept it if it matches our local data
                            // This makes it possible to augment the remote store with new index data
                            if (n.FileType == RemoteVolumeType.Index && m_options.IndexfilePolicy != Options.IndexFileStrategy.None)
                            {
                                try
                                {
                                    // Parsed from a listed file, so the file is set
                                    (var tf, var hash, var size) = await backendManager.GetWithInfoAsync(n.File!.Name, null, n.File!.Size, allowParityRepair: true, cancellationToken).ConfigureAwait(false);
                                    using (tf)
                                    using (var ifr = new IndexVolumeReader(n.CompressionModule, tf, m_options, m_options.BlockhashSize, n.File.Name))
                                    {
                                        foreach (var rv in ifr.Volumes)
                                        {
                                            var entry = await db
                                                .GetRemoteVolumeAsync(rv.Filename, cancellationToken)
                                                .ConfigureAwait(false);
                                            if (entry.ID < 0)
                                                throw new Exception(string.Format("Unknown remote file {0} detected", rv.Filename));

                                            if (!new[] { RemoteVolumeState.Uploading, RemoteVolumeState.Uploaded, RemoteVolumeState.Verified }.Contains(entry.State))
                                                throw new Exception(string.Format("Volume {0} has local state {1}", rv.Filename, entry.State));

                                            if (entry.Hash != rv.Hash || entry.Size != rv.Length || !new[] { RemoteVolumeState.Uploading, RemoteVolumeState.Uploaded, RemoteVolumeState.Verified }.Contains(entry.State))
                                                throw new Exception(string.Format("Volume {0} hash/size mismatch ({1} - {2}) vs ({3} - {4})", rv.Filename, entry.Hash, entry.Size, rv.Hash, rv.Length));

                                            await db
                                                .CheckAllBlocksAreInVolumeAsync(rv.Filename, rv.Blocks, cancellationToken)
                                                .ConfigureAwait(false);
                                        }

                                        var blocksize = m_options.Blocksize;
                                        foreach (var ixb in ifr.BlockLists)
                                            await db
                                                .CheckBlocklistCorrectAsync(ixb.Hash, ixb.Length, ixb.Blocklist, blocksize, hashsize, cancellationToken)
                                                .ConfigureAwait(false);

                                        // Register the new index file and link it to the block files
                                        var selfid = await db
                                            .RegisterRemoteVolumeAsync(n.File.Name, RemoteVolumeType.Index, RemoteVolumeState.Uploading, size, new TimeSpan(0), cancellationToken)
                                            .ConfigureAwait(false);
                                        foreach (var rv in ifr.Volumes)
                                        {
                                            // Guard against unknown block files
                                            long id = await db
                                                .GetRemoteVolumeIDAsync(rv.Filename, cancellationToken)
                                                .ConfigureAwait(false);
                                            if (id == -1)
                                                Logging.Log.WriteWarningMessage(LOGTAG, "UnknownBlockFile", null, "Index file {0} references unknown block file: {1}", n.File.Name, rv.Filename);
                                            else
                                                await db
                                                    .AddIndexBlockLinkAsync(selfid, id, cancellationToken)
                                                    .ConfigureAwait(false);
                                        }

                                        if (!m_options.Dryrun)
                                            await db.Transaction
                                                .CommitAsync("CommitIndexFileTransaction", true, cancellationToken)
                                                .ConfigureAwait(false);
                                    }

                                    // All checks fine, we accept the new index file
                                    Logging.Log.WriteInformationMessage(LOGTAG, "AcceptNewIndexFile", "Accepting new index file {0}", n.File.Name);
                                    await db
                                        .UpdateRemoteVolumeAsync(n.File.Name, RemoteVolumeState.Verified, size, hash, cancellationToken)
                                        .ConfigureAwait(false);

                                    continue;
                                }
                                catch (Exception rex)
                                {
                                    // Parsed from a listed file, so the file is set
                                    Logging.Log.WriteErrorMessage(LOGTAG, "FailedNewIndexFile", rex, "Failed to accept new index file: {0}, message: {1}", n.File!.Name, rex.Message);
                                }
                            }

                            if (!m_options.Dryrun)
                            {
                                // Parsed from a listed file, so the file is set
                                await db
                                    .RegisterRemoteVolumeAsync(n.File!.Name, n.FileType, n.File!.Size, RemoteVolumeState.Deleting, cancellationToken)
                                    .ConfigureAwait(false);
                                await backendManager.DeleteAsync(n.File.Name, n.File.Size, false, cancellationToken).ConfigureAwait(false);
                            }
                            // Parsed from a listed file, so the file is set
                            else
                                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteFile", "would delete file {0}", n.File!.Name);
                        }
                        catch (Exception ex)
                        {
                            // Parsed from a listed file, so the file is set
                            Logging.Log.WriteErrorMessage(LOGTAG, "FailedExtraFileCleanup", ex, "Failed to perform cleanup for extra file: {0}, message: {1}", n.File!.Name, ex.Message);
                            if (ex.IsAbortException())
                                throw;
                        }

                    var missingDblocks = tp.MissingVolumes.Where(x => x.Type == RemoteVolumeType.Blocks);
                    if (!m_options.RebuildMissingDblockFiles && missingDblocks.Count() > 0)
                    {
                        // Not finding any of the data files is more likely a problem with the destination than
                        // the loss of all of them, so do not suggest removing them from the backup
                        if (!tp.ParsedVolumes.Any(x => x.FileType == RemoteVolumeType.Blocks))
                            throw new UserInformationException($"None of the {missingDblocks.Count()} data files of this backup were found at the destination. Check that the destination url and folder are correct and that the storage is available. If the files are really lost, you can enable `--rebuild-missing-dblock-files` to rebuild them from the source files that have not changed.", "MissingDblockFiles");

                        throw new UserInformationException($"The backup storage destination is missing data files. You can either enable `--rebuild-missing-dblock-files` or run the purge-broken-files command to remove these files. The following files are missing: {string.Join(", ", missingDblocks.Select(x => x.Name))}", "MissingDblockFiles");
                    }

                    foreach (var (filesetId, timestamp, isfull) in missingRemoteFilesets)
                    {
                        if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                        {
                            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                            if (!m_options.Dryrun)
                                await db.Transaction
                                    .CommitAsync("CommitEarlyExit", false, cancellationToken)
                                    .ConfigureAwait(false);
                            else
                                await db.Transaction
                                    .RollBackAsync(cancellationToken)
                                    .ConfigureAwait(false);
                            return;
                        }

                        progress++;
                        m_result.OperationProgressUpdater.UpdateProgress((float)progress / targetProgess);
                        var fileTime =
                            await FilesetVolumeWriter.ProbeUnusedFilenameNameAsync(db, m_options, timestamp, cancellationToken)
                                .ConfigureAwait(false);

                        var fsw = new FilesetVolumeWriter(m_options, fileTime, await db.HasRawFileNamesAsync(cancellationToken).ConfigureAwait(false)) { IsRemoteNameTaken = FilesetVolumeWriter.NameTakenIn(db) };
                        Logging.Log.WriteInformationMessage(LOGTAG, "ReuploadingFileset", "Re-uploading fileset {0} from {1} as remote volume registration is missing, new filename: {2}", filesetId, timestamp, fsw.RemoteFilename);

                        if (!string.IsNullOrEmpty(m_options.ControlFiles))
                            foreach (var p in m_options.ControlFiles.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                                fsw.AddControlFile(p, m_options.GetCompressionHintFromFilename(p));

                        // The replacement file has a new name, and therefore a new time,
                        // but it still describes the fileset at its original time.
                        fsw.CreateFilesetFile(isfull, timestamp, await db.GetFilesetPathCountsAsync(filesetId, cancellationToken).ConfigureAwait(false));
                        fsw.AddFailedPathsFile(await db.GetFilesetFailedPathsAsync(filesetId, cancellationToken).ToListAsync(cancellationToken).ConfigureAwait(false));
                        await fsw.AddLabelsFileAsync(db, null, null, cancellationToken).ConfigureAwait(false);
                        await db
                            .WriteFilesetAsync(fsw, filesetId, cancellationToken)
                            .ConfigureAwait(false);
                        fsw.Close();


                        fsw.VolumeID = await db
                            .RegisterRemoteVolumeAsync(fsw.RemoteFilename, RemoteVolumeType.Files, -1, RemoteVolumeState.Temporary, cancellationToken)
                            .ConfigureAwait(false);

                        await db
                            .LinkFilesetToVolumeAsync(filesetId, fsw.VolumeID, cancellationToken)
                            .ConfigureAwait(false);

                        if (m_options.Dryrun)
                        {
                            fsw.Dispose();
                            Logging.Log.WriteDryrunMessage(LOGTAG, "WouldReUploadFileset", "would re-upload fileset {0}", fsw.RemoteFilename);
                            continue;
                        }
                        // A dlist name is only the time, and the next fileset can be one second
                        // later. Upload one at a time, and write a rename after a failed upload to
                        // the database right away, so the next name and the next retry see it.
                        await backendManager.PutAsync(fsw, null, null, true, () => backendManager.FlushPendingMessagesAsync(db, cancellationToken), cancellationToken).ConfigureAwait(false);
                    }

                    foreach (var volumename in missingLocalFilesets)
                    {
                        var remoteVolume = await db
                            .GetRemoteVolumeAsync(volumename, cancellationToken)
                            .ConfigureAwait(false);
                        using var tmpfile = await backendManager.GetAsync(remoteVolume.Name, remoteVolume.Hash, remoteVolume.Size, allowParityRepair: true, cancellationToken).ConfigureAwait(false);
                        // The name of a known volume parses
                        var parsed = VolumeBase.ParseFilename(remoteVolume.Name)!;
                        using var stream = new FileStream(tmpfile, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var compressor = DynamicLoader.CompressionLoader.GetReader(parsed.CompressionModule, stream, m_options.RawOptions, remoteVolume.Name);
                        await using var recreatedb = await LocalRecreateDatabase.CreateAsync(db, m_options, null, false, cancellationToken).ConfigureAwait(false);
                        if (compressor == null)
                            throw new UserInformationException(Strings.Common.CompressionModuleNotLoaded(parsed.CompressionModule, remoteVolume.Name), "FailedToLoadCompressionModule");

                        var filesetid = await db
                            .CreateFilesetAsync(remoteVolume.ID, parsed.Time, cancellationToken)
                            .ConfigureAwait(false);

                        await RecreateDatabaseHandler.RecreateFilesetFromRemoteListAsync(recreatedb, compressor, filesetid, m_options, new FilterExpression(), cancellationToken)
                            .ConfigureAwait(false);

                        if (!m_options.Dryrun)
                            await recreatedb.Transaction
                                .CommitAsync("CommitRecreateFilesetTransaction", token: cancellationToken)
                                .ConfigureAwait(false);
                    }

                    if (!m_options.Dryrun && tp.MissingVolumes.Any())
                        await db
                            .TerminatedWithActiveUploadsAsync(cancellationToken, true)
                            .ConfigureAwait(false);

                    if (tp.MissingVolumes.Any(x => x.Type != RemoteVolumeType.Index && x.Type != RemoteVolumeType.Files && x.Type != RemoteVolumeType.Blocks))
                        throw new InvalidOperationException(string.Format("Unknown volume type {0} detected", tp.MissingVolumes.First(x => x.Type != RemoteVolumeType.Index && x.Type != RemoteVolumeType.Files && x.Type != RemoteVolumeType.Blocks).Type));

                    // Process each of the missing volumes in the order of blocks, files and index
                    // It is important that we process the blocks first, as the index files are derived from the blocks

                    void incrementProgress()
                    {
                        progress++;
                        m_result.OperationProgressUpdater.UpdateProgress((float)progress / targetProgess);
                    }

                    // Blocks are recreated with the entire list of missing files to handle cases where partial recreation is needed
                    await RunRepairDblocksAsync(backendManager, db, missingDblocks, incrementProgress, cancellationToken).ConfigureAwait(false);

                    // The time to keep is the fileset time in the database. The name of a file
                    // that has been replaced before is later than the fileset it describes, so
                    // taking the time from the name would move the fileset again.
                    var missingFilelists = new List<(RemoteVolumeEntry Volume, DateTime Time)>();
                    foreach (var n in tp.MissingVolumes.Where(x => x.Type == RemoteVolumeType.Files))
                    {
                        DateTime filesetTime;
                        try
                        {
                            filesetTime = (await db.GetFilesetFromRemotenameAsync(n.Name, cancellationToken).ConfigureAwait(false)).Time.ToUniversalTime();
                        }
                        catch (Exception ex) when (!ex.IsAbortException())
                        {
                            // Replacing it below fails the same way, and reports it
                            // The name of a known volume parses
                            filesetTime = VolumeBase.ParseFilename(n.Name)!.Time;
                        }
                        missingFilelists.Add((n, filesetTime));
                    }

                    // Filesets are recreated one at a time, the oldest first. Each replacement
                    // takes the first free name at or after its fileset time, so a newer one
                    // replaced first can take the name an older one would get, and push the
                    // older one's name past its own.
                    foreach (var (n, timestamp) in missingFilelists.OrderBy(x => x.Time))
                    {
                        FilesetVolumeWriter? newEntry = null;
                        incrementProgress();

                        try
                        {
                            // The name of a known volume parses
                            var nameTime = VolumeBase.ParseFilename(n.Name)!.Time;

                            // The file is gone, so its name is free on the destination. Reusing it
                            // keeps the replacement where it was among the other dlist files; any
                            // other free name may be past a newer one. If the upload fails, the
                            // backend manager renames it, as it does for any failed upload.
                            if (string.Equals(VolumeBase.GenerateFilename(RemoteVolumeType.Files, m_options, null, nameTime), n.Name, StringComparison.Ordinal))
                            {
                                var sameNameWriter = newEntry = new FilesetVolumeWriter(m_options, nameTime, await db.HasRawFileNamesAsync(cancellationToken).ConfigureAwait(false)) { IsRemoteNameTaken = FilesetVolumeWriter.NameTakenIn(db) };
                                await RunRepairDlistInPlaceAsync(backendManager, db, sameNameWriter, n, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            var fileTime =
                                await FilesetVolumeWriter.ProbeUnusedFilenameNameAsync(db, m_options, timestamp, cancellationToken)
                                    .ConfigureAwait(false);
                            var volumeWriter = newEntry = new FilesetVolumeWriter(m_options, fileTime, await db.HasRawFileNamesAsync(cancellationToken).ConfigureAwait(false)) { IsRemoteNameTaken = FilesetVolumeWriter.NameTakenIn(db) };

                            // Otherwise the replacement file needs a name that is not taken, but the fileset
                            // itself keeps its original time: the fileset time is what orders the
                            // backup versions, so moving it can renumber them.
                            await RunRepairDlistAsync(backendManager, db, volumeWriter, n, timestamp, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            if (newEntry != null)
                                try { newEntry?.Dispose(); }
                                catch { }

                            Logging.Log.WriteErrorMessage(LOGTAG, "CleanupMissingFileError", ex, "Failed to perform cleanup for missing file: {0}, message: {1}", n.Name, ex.Message);

                            if (ex.IsAbortException())
                                throw;
                        }
                    }

                    // Index files are recreated one at a time, as they are derived from the blocks
                    foreach (var n in tp.MissingVolumes.Where(x => x.Type == RemoteVolumeType.Index))
                    {
                        IndexVolumeWriter? newEntry = null;
                        incrementProgress();

                        try
                        {
                            // Check if the index file has already been deleted, beause the dblock was recreated
                            var currentState = (await db.GetRemoteVolumeAsync(n.Name, cancellationToken).ConfigureAwait(false)).State;
                            if (currentState == RemoteVolumeState.Deleted || currentState == RemoteVolumeState.Temporary || currentState == RemoteVolumeState.Deleting)
                                continue;

                            var w = newEntry = new IndexVolumeWriter(m_options);
                            await RunRepairDindexAsync(backendManager, db, w, n, m_options, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            if (newEntry != null)
                                try { newEntry?.Dispose(); }
                                catch { }

                            Logging.Log.WriteErrorMessage(LOGTAG, "CleanupMissingFileError", ex, "Failed to perform cleanup for missing file: {0}, message: {1}", n.Name, ex.Message);

                            if (ex.IsAbortException())
                                throw;
                        }
                    }

                    foreach (var emptyIndexFile in emptyIndexFiles)
                    {
                        try
                        {
                            if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                            {
                                await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                                // Implicit rollback
                                await db.Transaction
                                    .RollBackAsync(cancellationToken)
                                    .ConfigureAwait(false);
                                return;
                            }

                            progress++;
                            m_result.OperationProgressUpdater.UpdateProgress((float)progress / targetProgess);

                            if (m_options.Dryrun)
                                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteEmptyIndexFile", "would delete empty index file {0}", emptyIndexFile.Name);
                            else
                            {
                                if (emptyIndexFile.Size > 2048)
                                {
                                    Logging.Log.WriteWarningMessage(LOGTAG, "LargeEmptyIndexFile", null, "The empty index file {0} is larger than expected ({1} bytes), choosing not to delete it", emptyIndexFile.Name, emptyIndexFile.Size);
                                }
                                else
                                {
                                    Logging.Log.WriteInformationMessage(LOGTAG, "DeletingEmptyIndexFile", "Deleting empty index file {0}", emptyIndexFile.Name);
                                    await backendManager.DeleteAsync(emptyIndexFile.Name, emptyIndexFile.Size, false, cancellationToken).ConfigureAwait(false);
                                    await backendManager.FlushPendingMessagesAsync(db, cancellationToken).ConfigureAwait(false);
                                    // This commit mimics the pre
                                    // Microsoft.Data.Sqlite backend way of not
                                    // passing down a transaction to
                                    // FlushPendingMessagesAsync, but maybe it
                                    // is not needed anymore.
                                    await db.Transaction
                                        .CommitAsync(cancellationToken)
                                        .ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Logging.Log.WriteErrorMessage(LOGTAG, "CleanupEmptyIndexFileError", ex, "Failed to perform cleanup for empty index file: {0}, message: {1}", emptyIndexFile.Name, ex.Message);

                            if (ex.IsAbortException())
                                throw;
                        }
                    }
                }
                else
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "DatabaseIsSynchronized", "Destination and database are synchronized, not making any changes");
                }

                m_result.OperationProgressUpdater.UpdateProgress(1);
                await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                if (!m_options.Dryrun)
                {
                    await db
                        .TerminatedWithActiveUploadsAsync(cancellationToken, false)
                        .ConfigureAwait(false);
                    await db.Transaction
                        .CommitAsync("CommitRepairTransaction", true, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await db.Transaction
                        .RollBackAsync("RollbackRepairTransaction", true, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Implicit rollback
                await db.Transaction.RollBackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Repairs a single fileset by writing its dlist file again from the database content and
        /// uploading it under the name of the file that is missing. The fileset and its remote volume
        /// stay as they are, so neither the name nor the fileset time moves.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="db">The database to use for the repair.</param>
        /// <param name="volumeWriter">The volume writer to use for the repair, named as the missing file.</param>
        /// <param name="originalVolume">The remote volume entry to repair.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        private async Task RunRepairDlistInPlaceAsync(IBackendManager backendManager, LocalRepairDatabase db, FilesetVolumeWriter volumeWriter, RemoteVolumeEntry originalVolume, CancellationToken cancellationToken)
        {
            volumeWriter.VolumeID = originalVolume.ID;
            (var filesetId, var filesetTime, var isFull) = await db
                .GetFilesetFromRemotenameAsync(originalVolume.Name, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrEmpty(m_options.ControlFiles))
                foreach (var p in m_options.ControlFiles.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                    volumeWriter.AddControlFile(p, m_options.GetCompressionHintFromFilename(p));

            volumeWriter.CreateFilesetFile(isFull, filesetTime, await db.GetFilesetPathCountsAsync(filesetId, cancellationToken).ConfigureAwait(false));
            volumeWriter.AddFailedPathsFile(await db.GetFilesetFailedPathsAsync(filesetId, cancellationToken).ToListAsync(cancellationToken).ConfigureAwait(false));
            await volumeWriter.AddLabelsFileAsync(db, null, null, cancellationToken).ConfigureAwait(false);
            await db
                .WriteFilesetAsync(volumeWriter, filesetId, cancellationToken)
                .ConfigureAwait(false);

            volumeWriter.Close();

            Logging.Log.WriteInformationMessage(LOGTAG, "ReuploadingFileset", "Re-uploading fileset {0} from {1} under its original filename: {2}", filesetId, filesetTime, volumeWriter.RemoteFilename);
            await db
                .UpdateRemoteVolumeAsync(originalVolume.Name, RemoteVolumeState.Uploading, -1, null, cancellationToken)
                .ConfigureAwait(false);
            await backendManager.FlushPendingMessagesAsync(db, cancellationToken).ConfigureAwait(false);

            if (m_options.Dryrun)
                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldReUploadFileset", "would upload fileset {0}, with size {1}, previous size {2}", originalVolume.Name, Library.Utility.Utility.FormatSizeString(new System.IO.FileInfo(volumeWriter.LocalFilename).Length), Library.Utility.Utility.FormatSizeString(originalVolume.Size));
            else
            {
                await db.Transaction
                    .CommitAsync("CommitPriorToFilesetUpload", true, cancellationToken)
                    .ConfigureAwait(false);
                await backendManager.PutAsync(volumeWriter, null, null, false, null, cancellationToken).ConfigureAwait(false);
            }

            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
            if (!m_options.Dryrun)
                await db.Transaction
                    .CommitAsync("CommitFilesetTransaction", true, cancellationToken)
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// Repairs a single fileset by recreating it from the database content and uploading it.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="db">The database to use for the repair.</param>
        /// <param name="volumeWriter">The volume writer to use for the repair.</param>
        /// <param name="originalVolume">The remote volume entry to repair.</param>
        /// <param name="filesetTime">The time of the new fileset to create.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        private async Task RunRepairDlistAsync(IBackendManager backendManager, LocalRepairDatabase db, FilesetVolumeWriter volumeWriter, RemoteVolumeEntry originalVolume, DateTime filesetTime, CancellationToken cancellationToken)
        {
            volumeWriter.VolumeID = await db
                .RegisterRemoteVolumeAsync(volumeWriter.RemoteFilename, RemoteVolumeType.Files, RemoteVolumeState.Temporary, -1, TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false);
            (var prevFilesetId, var _, var isPrevFull) = await db
                .GetFilesetFromRemotenameAsync(originalVolume.Name, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrEmpty(m_options.ControlFiles))
                foreach (var p in m_options.ControlFiles.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                    volumeWriter.AddControlFile(p, m_options.GetCompressionHintFromFilename(p));

            // The replacement file has a new name, and therefore a new time, but it still
            // describes the fileset at its original time. Recording it keeps the time after
            // a database recreate, which takes the time from the filename otherwise.
            var pathCounts = await db.GetFilesetPathCountsAsync(prevFilesetId, cancellationToken).ConfigureAwait(false);
            volumeWriter.CreateFilesetFile(isPrevFull, filesetTime, pathCounts);
            volumeWriter.AddFailedPathsFile(await db.GetFilesetFailedPathsAsync(prevFilesetId, cancellationToken).ToListAsync(cancellationToken).ConfigureAwait(false));
            // Before the new fileset is created, as it has the same time as the one it replaces
            await volumeWriter.AddLabelsFileAsync(db, null, null, cancellationToken).ConfigureAwait(false);
            var newFilesetID = await db
                .CreateFilesetAsync(volumeWriter.VolumeID, filesetTime, cancellationToken)
                .ConfigureAwait(false);
            await db
                .UpdateFullBackupStateInFilesetAsync(newFilesetID, isPrevFull, cancellationToken)
                .ConfigureAwait(false);
            await db
                .UpdateFilesetPathCountsAsync(newFilesetID, pathCounts, cancellationToken)
                .ConfigureAwait(false);
            await db
                .CopyFilesetFailedPathsAsync(prevFilesetId, newFilesetID, cancellationToken)
                .ConfigureAwait(false);
            await db
                .CopyFilesetLabelAsync(prevFilesetId, newFilesetID, cancellationToken)
                .ConfigureAwait(false);
            await db
                .LinkFilesetToVolumeAsync(newFilesetID, volumeWriter.VolumeID, cancellationToken)
                .ConfigureAwait(false);
            await db
                .MoveFilesFromFilesetAsync(newFilesetID, prevFilesetId, cancellationToken)
                .ConfigureAwait(false);
            await db
                .WriteFilesetAsync(volumeWriter, newFilesetID, cancellationToken)
                .ConfigureAwait(false);

            volumeWriter.Close();

            await db
                .UpdateRemoteVolumeAsync(volumeWriter.RemoteFilename, RemoteVolumeState.Uploading, -1, null, cancellationToken)
                .ConfigureAwait(false);
            await db
                .UpdateRemoteVolumeAsync(originalVolume.Name, RemoteVolumeState.Deleted, originalVolume.Size, originalVolume.Hash, false, TimeSpan.FromHours(2), null, cancellationToken)
                .ConfigureAwait(false);
            await backendManager.FlushPendingMessagesAsync(db, cancellationToken).ConfigureAwait(false);

            if (m_options.Dryrun)
                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldReUploadFileset", "would upload fileset {0}, with size {1}, previous size {2}", originalVolume.Name, Library.Utility.Utility.FormatSizeString(new System.IO.FileInfo(volumeWriter.LocalFilename).Length), Library.Utility.Utility.FormatSizeString(originalVolume.Size));
            else
            {
                await db.Transaction
                    .CommitAsync("CommitPriorToFilesetUpload", true, cancellationToken)
                    .ConfigureAwait(false);
                await backendManager.PutAsync(volumeWriter, null, null, false, null, cancellationToken).ConfigureAwait(false);
            }

            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
            if (!m_options.Dryrun)
                await db.Transaction
                    .CommitAsync("CommitFilesetTransaction", true, cancellationToken)
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// Repairs a single index file by recreating it from the database content and uploading it.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="db">The database to use for the repair.</param>
        /// <param name="indexWriter">The volume writer to use for the repair.</param>
        /// <param name="originalVolume">The remote volume entry to repair.</param>
        /// <param name="options">The options for the current operation.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        public static async Task RunRepairDindexAsync(IBackendManager backendManager, LocalRepairDatabase db, IndexVolumeWriter indexWriter, IRemoteVolume originalVolume, Options options, CancellationToken cancellationToken)
        {
            indexWriter.VolumeID = await db
                .RegisterRemoteVolumeAsync(indexWriter.RemoteFilename, RemoteVolumeType.Index, RemoteVolumeState.Uploading, -1, TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false);

            var blockvolumeids = new List<long>();
            using var h = HashFactory.CreateHasher(options.BlockHashAlgorithm);
            await foreach (var blockvolume in db.GetBlockVolumesFromIndexNameAsync(originalVolume.Name, cancellationToken).ConfigureAwait(false))
            {
                indexWriter.StartVolume(blockvolume.Name);
                var volumeid = await db
                    .GetRemoteVolumeIDAsync(blockvolume.Name, cancellationToken)
                    .ConfigureAwait(false);

                await foreach (var b in db.GetBlocksAsync(volumeid, cancellationToken).ConfigureAwait(false))
                    indexWriter.AddBlock(b.Hash, b.Size);

                indexWriter.FinishVolume(blockvolume.Hash, blockvolume.Size);
                blockvolumeids.Add(volumeid);

                if (options.IndexfilePolicy == Options.IndexFileStrategy.Full)
                    await foreach (var b in db.GetBlocklistsAsync(volumeid, options.Blocksize, options.BlockhashSize, cancellationToken).ConfigureAwait(false))
                    {
                        var bh = Convert.ToBase64String(h.ComputeHash(b.Buffer, 0, b.Size));
                        if (bh != b.Hash)
                            throw new Exception(string.Format("Internal consistency check failed, generated index block has wrong hash, {0} vs {1}", bh, b.Item1));

                        indexWriter.WriteBlocklist(b.Hash, b.Buffer, 0, b.Size);
                    }
            }

            foreach (var blockvolumeid in blockvolumeids)
                await db
                    .AddIndexBlockLinkAsync(indexWriter.VolumeID, blockvolumeid, cancellationToken)
                    .ConfigureAwait(false);

            indexWriter.Close();

            if (options.Dryrun)
                Logging.Log.WriteDryrunMessage(LOGTAG, "WouldReUploadIndexFile", "would re-upload index file {0}, with size {1}, previous size {2}", originalVolume.Name, Library.Utility.Utility.FormatSizeString(new System.IO.FileInfo(indexWriter.LocalFilename).Length), Library.Utility.Utility.FormatSizeString(originalVolume.Size));
            else
            {
                await db
                    .UpdateRemoteVolumeAsync(originalVolume.Name, RemoteVolumeState.Deleted, originalVolume.Size, originalVolume.Hash, false, TimeSpan.FromHours(2), null, cancellationToken)
                    .ConfigureAwait(false);
                await backendManager.FlushPendingMessagesAsync(db, cancellationToken).ConfigureAwait(false);
                await backendManager.PutAsync(indexWriter, null, null, false, null, cancellationToken).ConfigureAwait(false);
            }

            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
            if (!options.Dryrun)
                await db.Transaction
                    .CommitAsync("CommitRepairTransaction", true, cancellationToken)
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// Class for holding the state of a dblock volume that is being constructed.
        /// </summary>
        private sealed class InProgressDblockVolumes
        {
            /// <summary>
            /// Database to use for the operation.
            /// </summary>
            private readonly LocalDatabase m_database;
            /// <summary>
            /// List of volumes to delete after the upload is complete.
            /// </summary>
            private readonly List<RemoteVolumeEntry> m_toDelete = new List<RemoteVolumeEntry>();
            /// <summary>
            /// Options for the current operation.
            /// </summary>
            private readonly Options m_options;
            /// <summary>
            /// Maximum size of the volume before it is considered full.
            /// </summary>
            private readonly long m_maxVolumeSize;
            /// <summary>
            /// The writers that are completed and ready to be uploaded.
            /// </summary>
            private readonly List<BlockVolumeWriter> m_completedWriters = new List<BlockVolumeWriter>();
            /// <summary>
            /// Writer for the current in-progress volume.
            /// </summary>
            private BlockVolumeWriter m_activeWriter;
            /// <summary>
            /// Flag indicating if any data has been added to the volume.
            /// </summary>
            private bool m_anyData = false;

            /// <summary>
            /// Constructor for the InProgressDblockVolume class.
            /// </summary>
            /// <param name="options">The options for the current operation.</param>
            /// <param name="db">The database to use for registering a volume in progress.</param>
            private InProgressDblockVolumes(Options options, LocalDatabase db)
            {
                m_database = db;
                m_options = options;
                m_maxVolumeSize = options.VolumeSize - m_options.Blocksize;
                m_activeWriter = new BlockVolumeWriter(options, encryptWhileWriting: true);
            }

            /// <summary>
            /// Asynchronously creates a new instance of <see cref="InProgressDblockVolumes"/> and registers the initial volume.
            /// </summary>
            /// <param name="options">The options for the current operation.</param>
            /// <param name="db">The database to use for registering the initial volume.</param>
            /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
            /// <returns>A task that completes with the new instance of <see cref="InProgressDblockVolumes"/>.</returns>
            public static async Task<InProgressDblockVolumes> CreateAsync(Options options, LocalDatabase db, CancellationToken cancellationToken)
            {
                var ipdv = new InProgressDblockVolumes(options, db);
                ipdv.m_activeWriter.VolumeID = await db
                    .RegisterRemoteVolumeAsync(ipdv.m_activeWriter.RemoteFilename, RemoteVolumeType.Blocks, RemoteVolumeState.Temporary, -1, TimeSpan.Zero, cancellationToken)
                    .ConfigureAwait(false);
                return ipdv;
            }

            /// <summary>
            /// Checks if any data has been added to the current volume.
            /// </summary>
            public bool AnyData => m_anyData;
            /// <summary>
            /// Checks if the current volume is full.
            /// </summary>
            private bool IsFull => m_activeWriter.Filesize > m_maxVolumeSize;

            /// <summary>
            /// Gets the volume ID of the current volume.
            /// </summary>
            public long VolumeID => m_activeWriter.VolumeID;
            /// <summary>
            /// Gets the remote filename of the current volume.
            /// </summary>
            public string RemoteFilename => m_activeWriter.RemoteFilename;
            /// <summary>
            /// Gets the list of volumes to delete after the upload is complete.
            /// </summary>
            public List<RemoteVolumeEntry> VolumesToDelete => m_toDelete;
            /// <summary>
            /// Gets the list of completed writers.
            /// </summary>
            public List<BlockVolumeWriter> CompletedWriters => m_completedWriters;

            /// <summary>
            /// Adds a block to the current volume, starting a new volume if the current one is full.
            /// </summary>
            /// <param name="hash">The hash of the block.</param>
            /// <param name="buffer">The buffer containing the block data.</param>
            /// <param name="offset">The offset in the buffer where the block data starts.</param>
            /// <param name="size">The size of the block data.</param>
            /// <param name="hint">The compression hint for the block.</param>
            /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
            /// <returns>A task that completes when the block is added.</returns>
            public async Task AddBlockAsync(string hash, byte[] buffer, int offset, int size, CompressionHint hint, CancellationToken cancellationToken)
            {
                await m_activeWriter
                    .AddBlockAsync(hash, buffer, offset, size, hint)
                    .ConfigureAwait(false);
                m_anyData = true;
                if (IsFull)
                    await StartNewVolumeAsync(cancellationToken).ConfigureAwait(false);
            }

            /// <summary>
            /// Starts a new volume for the current operation.
            /// </summary>
            /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
            /// <returns>A task that completes when the new volume is started.</returns>
            public async Task StartNewVolumeAsync(CancellationToken cancellationToken)
            {
                if (!m_anyData)
                    return;

                m_completedWriters.Add(m_activeWriter);

                m_activeWriter = new BlockVolumeWriter(m_options, encryptWhileWriting: true);
                m_activeWriter.VolumeID = await m_database
                    .RegisterRemoteVolumeAsync(m_activeWriter.RemoteFilename, RemoteVolumeType.Blocks, RemoteVolumeState.Temporary, -1, TimeSpan.Zero, cancellationToken)
                    .ConfigureAwait(false);
                m_anyData = false;
            }
        }

        /// <summary>
        /// Runs the repair process for missing dblock files.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="db">The database to use for the repair.</param>
        /// <param name="missingDblockFiles">The list of missing dblock files.</param>
        /// <param name="incrementProgress"><The callback to increment the progress.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>>A task that completes when the repair is finished.</returns>
        private async Task RunRepairDblocksAsync(IBackendManager backendManager, LocalRepairDatabase db, IEnumerable<RemoteVolumeEntry> missingDblockFiles, Action incrementProgress, CancellationToken cancellationToken)
        {
            var currentVolume =
                await InProgressDblockVolumes.CreateAsync(m_options, db, cancellationToken)
                    .ConfigureAwait(false);

            foreach (var n in missingDblockFiles)
            {
                try
                {
                    if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                    {
                        await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
                        if (!m_options.Dryrun)
                            await db.Transaction
                                .CommitAsync("CommitEarlyExit", false, cancellationToken)
                                .ConfigureAwait(false);
                        return;
                    }

                    incrementProgress();

                    await RunRepairDblockAsync(backendManager, db, n, currentVolume, cancellationToken).ConfigureAwait(false);
                    if (currentVolume.CompletedWriters.Count > 0)
                        await UploadCompletedBlockVolumesAsync(backendManager, currentVolume, db, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteErrorMessage(LOGTAG, "RepairDblockError", ex, "Failed to perform repair for dblock: {0}, message: {1}", n.Name, ex.Message);
                    if (ex.IsAbortException())
                        throw;
                }
            }

            // If we have any data in the volume, complete it so it will be uploaded
            if (currentVolume.AnyData)
                await currentVolume.StartNewVolumeAsync(cancellationToken).ConfigureAwait(false);
            // Complete any pending uploads
            await UploadCompletedBlockVolumesAsync(backendManager, currentVolume, db, cancellationToken).ConfigureAwait(false);

            // After reset, we need to remove the temporary volume from the database
            await db
                .RemoveRemoteVolumeAsync(currentVolume.RemoteFilename, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Uploads all completed block volumes to the backend and deletes the old files.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="activeVolume">The completed volume state to upload.</param>
        /// <param name="db">The database to use for the upload.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>>A task that completes when the upload is finished.</returns>
        async Task UploadCompletedBlockVolumesAsync(IBackendManager backendManager, InProgressDblockVolumes activeVolume, LocalRepairDatabase db, CancellationToken cancellationToken)
        {
            foreach (var completedVolume in activeVolume.CompletedWriters)
            {
                await db
                    .UpdateRemoteVolumeAsync(completedVolume.RemoteFilename, RemoteVolumeState.Uploading, -1, null, cancellationToken)
                    .ConfigureAwait(false);

                // Create a new index file that points to the new volume
                IndexVolumeWriter? newvolindex = null;
                Func<Task>? indexVolumeFinished = null;
                if (m_options.IndexfilePolicy != Options.IndexFileStrategy.None)
                {
                    newvolindex = new IndexVolumeWriter(m_options);
                    newvolindex.VolumeID = await db
                        .RegisterRemoteVolumeAsync(newvolindex.RemoteFilename, RemoteVolumeType.Index, RemoteVolumeState.Temporary, cancellationToken)
                        .ConfigureAwait(false);
                    newvolindex.StartVolume(completedVolume.RemoteFilename);
                    await foreach (var b in db.GetBlocksAsync(completedVolume.VolumeID, cancellationToken).ConfigureAwait(false))
                        newvolindex.AddBlock(b.Hash, b.Size);

                    await db
                        .AddIndexBlockLinkAsync(newvolindex.VolumeID, completedVolume.VolumeID, cancellationToken)
                        .ConfigureAwait(false);
                    if (m_options.IndexfilePolicy == Options.IndexFileStrategy.Full)
                        indexVolumeFinished = async () =>
                        {
                            await foreach (var blocklist in db.GetBlocklistsAsync(completedVolume.VolumeID, m_options.Blocksize, m_options.BlockhashSize, cancellationToken).ConfigureAwait(false))
                                newvolindex.WriteBlocklist(blocklist.Item1, blocklist.Item2, 0, blocklist.Item3);
                        };
                }

                // All information is in place, we can now upload the new volume
                await backendManager.FlushPendingMessagesAsync(db, cancellationToken).ConfigureAwait(false);
                if (m_options.Dryrun)
                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldReplaceBlockFile", "would upload new block file {0}", completedVolume.RemoteFilename);
                else
                {
                    await db.Transaction
                        .CommitAsync("PostRepairPreUploadBlockVolume", token: cancellationToken)
                        .ConfigureAwait(false);
                    await backendManager.PutAsync(completedVolume, newvolindex, indexVolumeFinished, false, null, cancellationToken).ConfigureAwait(false);
                }
            }

            // Flush the database as we have new volumes uploaded
            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);

            // Prepare for deleting the old stuff
            foreach (var vol in activeVolume.VolumesToDelete)
                await db
                    .UpdateRemoteVolumeAsync(vol.Name, RemoteVolumeState.Deleting, vol.Size, vol.Hash, false, TimeSpan.FromHours(2), null, cancellationToken)
                    .ConfigureAwait(false);

            // Persist desired state prior to deleting the old files
            if (!m_options.Dryrun)
                await db.Transaction
                    .CommitAsync("PostRepairBlockVolume", token: cancellationToken)
                    .ConfigureAwait(false);

            // Delete the old files
            foreach (var vol in activeVolume.VolumesToDelete)
                if (m_options.Dryrun)
                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteIndexFile", "would delete index file {0}", vol.Name);
                else
                    await backendManager.DeleteAsync(vol.Name, vol.Size, false, cancellationToken).ConfigureAwait(false);

            // All done, the new dblocks are now in place
            await backendManager.WaitForEmptyAsync(db, cancellationToken).ConfigureAwait(false);
            if (!m_options.Dryrun)
                await db.Transaction
                    .CommitAsync("PostRepairBlockVolume", token: cancellationToken)
                    .ConfigureAwait(false);

            activeVolume.CompletedWriters.Clear();
            activeVolume.VolumesToDelete.Clear();
        }

        /// <summary>
        /// Repairs a single dblock file by recreating it from available data.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for uploading.</param>
        /// <param name="db">The database to use for the repair.</param>
        /// <param name="originalVolume">The remote volume entry to recreate.</param>
        /// <param name="pendingVolume">The in-progress dblock volume to use for the recreate.</param>
        /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
        /// <returns>>A task that completes when the repair is finished.</returns>
        private async Task RunRepairDblockAsync(IBackendManager backendManager, LocalRepairDatabase db, RemoteVolumeEntry originalVolume, InProgressDblockVolumes pendingVolume, CancellationToken cancellationToken)
        {
            // The dblock files are the most complex to recreate
            // as data can be either file contents, metadata or blocklist hashes
            // We attempt to recover all three source parts in the steps below
            await using var mbl = await db
                .CreateBlockListAsync(originalVolume.Name, cancellationToken)
                .ConfigureAwait(false);

            var originalMissingBlockCount = await mbl
                .GetMissingBlockCountAsync(cancellationToken)
                .ConfigureAwait(false);
            var recoveredSourceBlocks = 0L;

            // Reads a block from the opened source file, and adds it to the new volume if it matches.
            // Returns true if the block was found in the file.
            async Task<bool> RecoverSourceBlockAsync(Stream f, LocalRepairDatabase.BlockWithSourceData block)
            {
                var size = (int)block.Size;
                f.Position = block.Offset;

                var buffer = new byte[m_options.Blocksize];
                if (size != Library.Utility.Utility.ForceStreamRead(f, buffer, size))
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "FileLengthMismatch", null, "Block length mismatch on {0}, expected {1} but got {2}", block.File, size, f.Length);
                    return false;
                }

                using var blockhasher = HashFactory.CreateHasher(m_options.BlockHashAlgorithm);
                var newhash = Convert.ToBase64String(blockhasher.ComputeHash(buffer, 0, size));
                if (newhash != block.Hash)
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "FileHashMismatch", null, "Block hash mismatch on {0}, expected {1} but got {2}", block.File, block.Hash, newhash);
                    return false;
                }

                if (await mbl.SetBlockRestoredAsync(block.Hash, block.Size, pendingVolume.VolumeID, cancellationToken).ConfigureAwait(false))
                {
                    recoveredSourceBlocks++;
                    await pendingVolume
                        .AddBlockAsync(block.Hash, buffer, 0, size, CompressionHint.Default, cancellationToken)
                        .ConfigureAwait(false);
                }

                return true;
            }

            // Files that cannot be opened directly (e.g. locked by another process)
            // are retried through a snapshot, if snapshots or backup-read are enabled
            var retryLockedFiles = m_options.SnapShotStrategy != Options.OptimizationStrategy.Off
                || m_options.BackupReadStrategy != Options.OptimizationStrategy.Off;
            var lockedBlocks = new List<LocalRepairDatabase.BlockWithSourceData>();

            // First we grab all known blocks from local files
            string? lastRestoredHash = null;
            long lastRestoredSize = -1;
            await foreach (var block in mbl.GetSourceFilesWithBlocksAsync(m_options.Blocksize, cancellationToken).ConfigureAwait(false))
            {
                if (block.Hash == lastRestoredHash && block.Size == lastRestoredSize)
                    continue;

                try
                {
                    if (!SystemIO.IO_OS.FileExists(new PathString(block.File)))
                    {
                        Logging.Log.WriteVerboseMessage(LOGTAG, "FileNotFound", null, "File not found: {0}", block.File);
                        continue;
                    }

                    Stream f;
                    try
                    {
                        f = SystemIO.IO_OS.FileOpenRead(new PathString(block.File));
                    }
                    catch (Exception ex) when (retryLockedFiles && ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
                    {
                        Logging.Log.WriteVerboseMessage(LOGTAG, "FileAccessRetryWithSnapshot", ex, "Failed to open {0}, will retry through a snapshot", block.File);
                        lockedBlocks.Add(block);
                        continue;
                    }

                    using (f)
                    {
                        if (await RecoverSourceBlockAsync(f, block).ConfigureAwait(false))
                        {
                            // Found it, no need to look again
                            lastRestoredHash = block.Hash;
                            lastRestoredSize = block.Size;
                            if (lockedBlocks.Count > 0)
                                lockedBlocks.RemoveAll(x => x.Hash == block.Hash && x.Size == block.Size);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteErrorMessage(LOGTAG, "FileAccessError", ex, "Failed to access file: {0}", block.File);
                }
            }

            // Retry the blocks from files that could not be opened, reading them through a snapshot
            if (lockedBlocks.Count > 0)
            {
                ISnapshotService? snapshot = null;
                try
                {
                    snapshot = CreateSnapshotForLockedFiles(lockedBlocks.Select(x => x.File).Distinct(StringComparer.Ordinal).ToList(), m_options);
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "SnapshotFailed", ex, "Failed to create a snapshot for reading locked files");
                }

                if (snapshot == null)
                {
                    foreach (var file in lockedBlocks.Select(x => x.File).Distinct(StringComparer.Ordinal))
                        Logging.Log.WriteErrorMessage(LOGTAG, "FileAccessError", null, "Failed to access file: {0}", file);
                }
                else
                {
                    using (snapshot)
                    {
                        lastRestoredHash = null;
                        lastRestoredSize = -1;
                        foreach (var block in lockedBlocks)
                        {
                            if (block.Hash == lastRestoredHash && block.Size == lastRestoredSize)
                                continue;

                            try
                            {
                                using var f = snapshot.OpenRead(block.File);
                                if (await RecoverSourceBlockAsync(f, block).ConfigureAwait(false))
                                {
                                    lastRestoredHash = block.Hash;
                                    lastRestoredSize = block.Size;
                                }
                            }
                            catch (Exception ex)
                            {
                                Logging.Log.WriteErrorMessage(LOGTAG, "FileAccessError", ex, "Failed to access file: {0}", block.File);
                            }
                        }
                    }
                }
            }

            // Then grab all blocks with metadata
            await foreach (var block in mbl.GetSourceItemsWithMetadataBlocksAsync(cancellationToken).ConfigureAwait(false))
            {
                if (block.Hash == lastRestoredHash && block.Size == lastRestoredSize)
                    continue;

                var size = (int)block.Size;

                try
                {
                    var isFile = SystemIO.IO_OS.FileExists(new PathString(block.Path));
                    var isDir = SystemIO.IO_OS.DirectoryExists(new PathString(block.Path));
                    if (!isFile && !isDir)
                    {
                        Logging.Log.WriteVerboseMessage(LOGTAG, "EntryNotFound", null, "Entry not found: {0}", block.Path);
                        continue;
                    }

                    using var snapshot = Snapshots.SnapshotUtility.CreateNoSnapshot([block.Path], m_options.IgnoreAdvisoryLocking, m_options.SymlinkPolicy == Options.SymlinkStrategy.Follow, PermissionHelper.HasSeBackupPrivilege(), m_options.EnableAdsBackup, m_options.HandleMacOSPhotoLibrary, m_options.MacOSPhotoLibraryPath);
                    var entry = snapshot.GetFilesystemEntry(block.Path, isDir);
                    if (entry == null)
                    {
                        Logging.Log.WriteErrorMessage(LOGTAG, "FileAccessError", null, "Entry not found: {0}", block.Path);
                        continue;
                    }

                    var metadata = await MetadataGenerator.GenerateMetadataAsync(entry, entry.Attributes, m_options, cancellationToken);
                    var metahash = Utility.WrapMetadata(metadata, m_options);
                    if (metahash.FileHash != block.Hash || metahash.Blob.Length != size)
                    {
                        Logging.Log.WriteVerboseMessage(LOGTAG, "MetadataHashMismatch", null, "Metadata block hash mismatch on {0}, expected {1} but got {2}", block.Path, block.Hash, metahash.FileHash);
                        continue;
                    }

                    // Found it, no need to look again
                    lastRestoredHash = block.Hash;
                    lastRestoredSize = block.Size;
                    if (await mbl.SetBlockRestoredAsync(block.Hash, block.Size, pendingVolume.VolumeID, cancellationToken).ConfigureAwait(false))
                    {
                        recoveredSourceBlocks++;
                        await pendingVolume
                            .AddBlockAsync(block.Hash, metahash.Blob, 0, metahash.Blob.Length, CompressionHint.Default, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteErrorMessage(LOGTAG, "FileAccessError", ex, "Failed to access file: {0}", block.Path);
                }
            }

            // If we did not find any source blocks,
            // we only have the database contents and duplicated blocks to work with
            // so no point in creating a new dblock volume for storing this data
            if (recoveredSourceBlocks != 0)
            {
                // Then restore any blocklists that are missing
                using var blocklistHash = new MemoryStream();
                LocalRepairDatabase.BlocklistHashesEntry? lastBlocklist = null;
                var blockhashsize = m_options.BlockhashSize;
                var hashesPerBlock = m_options.Blocksize / m_options.BlockhashSize;

                // Helper function to emit a blocklist hash
                async Task EmitBlockListBlock()
                {
                    blocklistHash.Position = 0;
                    using var blockhasher = HashFactory.CreateHasher(m_options.BlockHashAlgorithm);
                    var resulthash = Convert.ToBase64String(blockhasher.ComputeHash(blocklistHash));
                    // Only called once a blocklist has been read
                    var totalHashes = (lastBlocklist!.BlocklistHashLength + m_options.Blocksize - 1) / m_options.Blocksize;
                    var targetsize = Math.Min(hashesPerBlock, totalHashes - lastBlocklist.BlocklistHashIndex * hashesPerBlock) * blockhashsize;

                    if (resulthash == lastBlocklist.BlocklistHash && targetsize == blocklistHash.Length)
                    {
                        if (await mbl.SetBlockRestoredAsync(resulthash, blocklistHash.Length, pendingVolume.VolumeID, cancellationToken).ConfigureAwait(false))
                            await pendingVolume
                                .AddBlockAsync(resulthash, blocklistHash.ToArray(), 0, (int)blocklistHash.Length, CompressionHint.Default, cancellationToken)
                                .ConfigureAwait(false);
                    }
                    else
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "BlocklistHashMismatch", null, "Internal consistency issue: blocklist hash mismatch on {0} / {1}, expected {2} but got {3}", lastBlocklist.BlocklistHash, lastBlocklist.Index, lastBlocklist.Hash, resulthash);
                    }

                    blocklistHash.SetLength(0);
                }

                await foreach (var blocklist in mbl.GetBlocklistHashesAsync(hashesPerBlock, cancellationToken).ConfigureAwait(false))
                {
                    lastBlocklist ??= blocklist;

                    if (lastBlocklist.BlocksetId != blocklist.BlocksetId || lastBlocklist.BlocklistHashIndex != blocklist.BlocklistHashIndex)
                        await EmitBlockListBlock().ConfigureAwait(false);

                    var data = Convert.FromBase64String(blocklist.Hash);
                    await blocklistHash.WriteAsync(data, 0, data.Length);
                    lastBlocklist = blocklist;
                }

                // Handle any trailing blocklist hash
                if (blocklistHash.Length > 0)
                    await EmitBlockListBlock().ConfigureAwait(false);

                //Then we grab all remote volumes that have the missing blocks
                await foreach (var (tmpfile, _, _, name) in backendManager.GetFilesOverlappedAsync(await mbl.GetMissingBlockSourcesAsync(cancellationToken).ToListAsync(cancellationToken: cancellationToken).ConfigureAwait(false), allowParityRepair: true, cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        var buffer = new byte[m_options.Blocksize];
                        using (tmpfile)
                        using (var f = new BlockVolumeReader(RestoreHandler.GetCompressionModule(name), tmpfile, m_options, name))
                            foreach (var b in f.Blocks)
                                if (await mbl.SetBlockRestoredAsync(b.Key, b.Value, pendingVolume.VolumeID, cancellationToken).ConfigureAwait(false))
                                    if (f.ReadBlock(b.Key, buffer) == b.Value)
                                        await pendingVolume
                                            .AddBlockAsync(b.Key, buffer, 0, (int)b.Value, CompressionHint.Default, cancellationToken)
                                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logging.Log.WriteErrorMessage(LOGTAG, "RemoteFileAccessError", ex, "Failed to access remote file: {0}", name);
                    }
                }
            }

            var missingBlocks = await mbl
                .GetMissingBlockCountAsync(cancellationToken)
                .ConfigureAwait(false);
            var recoveredBlocks = originalMissingBlockCount - missingBlocks;
            if (recoveredBlocks == 0 || (m_options.DisablePartialDblockRecovery && missingBlocks > 0))
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "RepairMissingBlocks", "Repair cannot acquire {0} required blocks for volume {1}, which are required by the following filesets: ", missingBlocks, originalVolume.Name);
                await foreach (var f in mbl.GetFilesetsUsingMissingBlocksAsync(cancellationToken).ConfigureAwait(false))
                    Logging.Log.WriteInformationMessage(LOGTAG, "AffectedFilesetName", f.Name);

                var recoverymsg = string.Format("If you want to continue working with the database, you can use the \"{0}\" and \"{1}\" commands to purge the missing data from the database and the remote storage.", "list-broken-files", "purge-broken-files");
                var logmsg = string.Format("Repair not possible, missing {0} blocks.\n" + recoverymsg, missingBlocks);

                Logging.Log.WriteInformationMessage(LOGTAG, "RecoverySuggestion", logmsg);
                throw new UserInformationException(logmsg, "RepairIsNotPossible");
            }
            else if (recoveredBlocks > 0)
            {
                if (missingBlocks > 0)
                    Logging.Log.WriteWarningMessage(LOGTAG, "RepairMissingBlocks", null, "Repair acquired {0} blocks for volume {1}, but {2} blocks are still missing. If you want to continue working with the database, you can use the \"{3}\" and \"{4}\" commands to purge the missing data from the database and the remote storage.", recoveredBlocks, originalVolume.Name, missingBlocks, "list-broken-files", "purge-broken-files");

                // If we cannot fully recover the blocks, we will not be able to delete the old files.
                // They will instead be registered with duplicated blocks, so the purge-broken-files command
                // can remove them cleanly later
                if (missingBlocks == 0)
                {
                    pendingVolume.VolumesToDelete.Add(originalVolume);
                    var oldIndexFiles = await db
                        .GetIndexFilesReferencingBlockFileAsync(originalVolume.ID, cancellationToken)
                        .ToListAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    // Find all index files that point to the old volume
                    foreach (var oldIndexFile in oldIndexFiles)
                    {
                        var oldVolume = await db
                            .GetRemoteVolumeAsync(oldIndexFile, cancellationToken)
                            .ConfigureAwait(false);
                        if (oldVolume.State == RemoteVolumeState.Uploading || oldVolume.State == RemoteVolumeState.Uploaded || oldVolume.State == RemoteVolumeState.Verified)
                        {
                            var blockVolumesReferenced = await db
                                .GetBlockVolumesFromIndexNameAsync(oldIndexFile, cancellationToken)
                                .ToListAsync(cancellationToken: cancellationToken)
                                .ConfigureAwait(false);
                            if (blockVolumesReferenced.Any(x => x.Name != originalVolume.Name))
                                Logging.Log.WriteVerboseMessage(LOGTAG, "IndexFileNotDeleted", null, "Index file {0} references multiple remote volumes, skipping", oldVolume.Name);
                            else
                                pendingVolume.VolumesToDelete.Add(oldVolume);
                        }
                        else
                        {
                            Logging.Log.WriteVerboseMessage(LOGTAG, "IndexFileNotDeleted", null, "Index file {0} is not in a state to be deleted, skipping", oldVolume.Name);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Runs the repair process for broken filesets in the database.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for accessing remote files.</param>
        /// <returns>>A task that completes when the repair is finished.</returns>
        /// <exception cref="UserInformationException">If the database doesn't exist.</exception>
        public async Task RunRepairBrokenFilesetsAsync(IBackendManager backendManager)
        {
            if (!File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "DatabaseDoesNotExist");

            await using var db =
                await LocalRepairDatabase.CreateRepairDatabaseAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

            var sets = await db
                .GetFilesetsWithMissingFilesAsync(m_result.TaskControl.ProgressToken)
                .ToListAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            if (sets.Count == 0)
                return;

            Logging.Log.WriteInformationMessage(LOGTAG, "RepairingBrokenFilesets", "Repairing {0} broken filesets", sets.Count);
            var ix = 0;
            foreach (var entry in sets)
            {
                ix++;
                Logging.Log.WriteInformationMessage(LOGTAG, "RepairingBrokenFileset", "Repairing broken fileset {0} of {1}: {2}", ix, sets.Count, entry.Value);
                var volume = await db
                    .GetRemoteVolumeFromFilesetIDAsync(entry.Key, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
                // The name of a known volume parses
                var parsed = VolumeBase.ParseFilename(volume.Name)!;
                using var tmpfile = await backendManager.GetAsync(volume.Name, volume.Hash, volume.Size, allowParityRepair: true, CancellationToken.None).ConfigureAwait(false);
                using var stream = new FileStream(tmpfile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var compressor = DynamicLoader.CompressionLoader.GetReader(parsed.CompressionModule, stream, m_options.RawOptions, volume.Name);
                if (compressor == null)
                    throw new UserInformationException(Strings.Common.CompressionModuleNotLoaded(parsed.CompressionModule, volume.Name), "FailedToLoadCompressionModule");

                // Clear out the old fileset
                await db
                    .DeleteFilesetEntriesAsync(entry.Key, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
                await using (var rdb = await LocalRecreateDatabase.CreateAsync(db, m_options, null, false, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                {
                    await RecreateDatabaseHandler.RecreateFilesetFromRemoteListAsync(rdb, compressor, entry.Key, m_options, new FilterExpression(), m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                }

                await db.Transaction
                    .CommitAsync("PostRepairFileset", true, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Runs the common repair operations on the database, such as fixing duplicate entries and missing blocklist hashes.
        /// This method does not require any remote access and can be run without a backend manager.
        /// </summary>
        /// <returns><c>true</c> if the database had something to repair; in a dry run, it is still there.</returns>
        /// <exception cref="UserInformationException">If the database file does not exist.</exception>
        private async Task FlushWriteAheadLogAsync()
        {
            try
            {
                // Set by the controller before the operation runs
                var flush = await LocalDatabase.FlushWriteAheadLogAsync(m_options.Dbpath!, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                if (flush.LogBytesBefore > 0 || !flush.Complete)
                    Logging.Log.WriteInformationMessage(LOGTAG, "WriteAheadLogFlushed",
                        "Flushed the write-ahead log of the database before the checks: it took {0} and now takes {1}{2}",
                        Library.Utility.Utility.FormatSizeString(flush.LogBytesBefore), Library.Utility.Utility.FormatSizeString(flush.LogBytesAfter),
                        flush.Complete ? "" : ", as another connection holds part of it");
            }
            catch (Exception ex) when (!m_result.TaskControl.ProgressToken.IsCancellationRequested)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "WriteAheadLogNotFlushed", ex, "Could not flush the write-ahead log of the database: {0}", ex.Message);
            }
        }

        public async Task<bool> RunRepairCommonAsync()
        {
            if (!File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "DatabaseDoesNotExist");

            m_result.OperationProgressUpdater.UpdateProgress(0);

            await FlushWriteAheadLogAsync().ConfigureAwait(false);

            await using var db =
                await LocalRepairDatabase.CreateRepairDatabaseAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

            await Utility.UpdateOptionsFromDbAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            if (await db.RepairInProgressAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false) || await db.PartiallyRecreatedAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                Logging.Log.WriteWarningMessage(LOGTAG, "InProgressDatabase", null, "The database is marked as \"in-progress\" and may be incomplete.");

            // The shared empty-file blockset is the only blockset for which a recorded length of 0 is
            // legitimate, and it is identified by hash as well as by length.
            var emptyFileHash = Utility.CalculateEmptyFileHash(m_options);

            var needsRepair = false;
            needsRepair |= await db
                .FixOrphanBlocksetEntriesAsync(m_options.Dryrun, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false) > 0;
            needsRepair |= await db
                .FixEmptyBlocksetWithBlocksAsync(emptyFileHash, m_options.Dryrun, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false) > 0;
            needsRepair |= await db
                .FixUnusedBlocksetsWithoutBlocksAsync(m_options.Dryrun, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false) > 0;

            needsRepair |= await db.FixDuplicateMetahashAsync(m_options.Dryrun, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            needsRepair |= await db.FixDuplicatePathsInFilesetsAsync(m_options.Dryrun, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            needsRepair |= await db
                .FixDuplicateBlocklistHashesAsync(m_options.Blocksize, m_options.BlockhashSize, m_options.Dryrun, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            needsRepair |= await db
                .FixMissingBlocklistHashesAsync(m_options.BlockHashAlgorithm, m_options.Blocksize, m_options.Dryrun, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            await ReportEmptyMetadatasetsAsync(db).ConfigureAwait(false);

            // Run this last, so mismatches that the steps above have resolved are not reported.
            await db
                .ReportBlocksetLengthMismatchesAsync(emptyFileHash, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            return needsRepair;
        }

        /// <summary>
        /// Reports metadata entries that cannot be restored, and points at the commands that can recover them.
        /// </summary>
        /// <remarks>
        /// Repair deliberately does not replace them. Metadata is recorded in the <c>dlist</c> files at the
        /// destination, so a replacement made here is undone by the next database recreate, and until then it
        /// hides the damage from <c>purge-broken-files</c>, which is the only command that can repair the
        /// destination. Detection belongs in repair, replacement belongs in <c>purge-broken-files</c>, which
        /// already writes new filelists.
        /// </remarks>
        /// <param name="db">The database to query.</param>
        /// <returns>A task that completes when the report has been written.</returns>
        private async Task ReportEmptyMetadatasetsAsync(LocalRepairDatabase db)
        {
            var count = await db
                .CountEmptyMetadatasetsAsync(m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            if (count <= 0)
                return;

            // The consistency check reports the same condition, but it does not run on the paths that recreate
            // the database from the destination, and it cannot say that repair has decided not to act. Hence a
            // separate id and a message about what repair will not do, rather than a second copy of the same
            // warning.
            Logging.Log.WriteWarningMessage(LOGTAG, "ZeroLengthMetadataNotRepaired", null, "Not repairing {0} metadata entrie(s) with a length of 0. The metadata is recorded at the destination, so replacing it here would be undone by the next database recreate, and would hide the damage from the command that can repair it. Use the {1} command to see the affected files, and the {2} command to recover them.", count, "list-broken-files", "purge-broken-files");
        }

        /// <summary>
        /// Runs the refresh lock info operation to update lock expiration times from the backend.
        /// </summary>
        /// <param name="backendManager">The backend manager to use for reading lock info.</param>
        /// <returns>A task that completes when the operation is finished.</returns>
        private async Task RunRefreshLockInfoAsync(IBackendManager backendManager)
        {
            if (!await backendManager.SupportsObjectLockingAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false))
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "RefreshLockInfoUnsupported", null, "Backend does not support object locking; lock information was not refreshed");
                return;
            }

            Logging.Log.WriteInformationMessage(LOGTAG, "RefreshingLockInfo", "Refreshing lock information from backend");

            var result = new ReadLockInfoResults(m_result);
            var handler = new ReadLockInfoHandler(m_options, result);
            try
            {
                await handler.RunAsync(backendManager).ConfigureAwait(false);
            }
            catch (ObjectLockNotSupportedException ex)
            {
                // The repair itself has succeeded, so an unavailable lock feature is only a warning
                Logging.Log.WriteWarningMessage(LOGTAG, "RefreshLockInfoUnsupported", ex, "Object locking is not available on the destination; lock information was not refreshed: {0}", ex.Message);
            }
        }
    }
}
