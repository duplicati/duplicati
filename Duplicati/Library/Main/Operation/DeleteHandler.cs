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
using System.Linq;
using System.Collections.Generic;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database.Local;
using System.Threading.Tasks;

namespace Duplicati.Library.Main.Operation
{
    internal class DeleteHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        internal static readonly string LOGTAG = Logging.Log.LogTagFromType<DeleteHandler>();

        private readonly DeleteResults m_result;
        protected readonly Options m_options;

        /// <summary>
        /// The part of the overall operation progress a compact run after the delete reports into
        /// </summary>
        private (float Start, float Span)? m_compactProgressRange;

        /// <summary>
        /// Creates a new delete handler
        /// </summary>
        /// <param name="options">The options to use</param>
        /// <param name="result">The results to report to</param>
        /// <param name="compactProgressRange">The part of the overall operation progress a compact run after the delete reports into.
        /// If <c>null</c>, the compact leaves the overall progress untouched, except when the delete is run on its own.</param>
        public DeleteHandler(Options options, DeleteResults result, (float Start, float Span)? compactProgressRange = null)
        {
            m_options = options;
            m_result = result;
            m_compactProgressRange = compactProgressRange;
        }

        /// <summary>
        /// Set when the delete removed or uploaded files at the destination
        /// </summary>
        private bool m_destinationChanged;

        public async Task RunAsync(IBackendManager backendManager)
        {
            if (!System.IO.File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "DatabaseFileMissing");

            await using var db = await LocalDeleteDatabase.CreateAsync(m_options.Dbpath, "Delete", null, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            await Utility.UpdateOptionsFromDbAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            // When run on its own, nothing else reports progress, so the compact may use the whole range
            m_compactProgressRange ??= (0f, 1f);
            await DoRunAsync(db, false, false, backendManager).ConfigureAwait(false);

            // The statistics of the destination come from the remote listing before the delete,
            // and the server shows the size, the number of files and the number of versions from
            // them. List the destination again once it has changed, as a backup does.
            if (m_destinationChanged && !m_options.Dryrun)
                await FilelistProcessor.VerifyRemoteListAsync(backendManager, m_options, db, m_result.BackendWriter, latestVolumesOnly: true, verifyMode: FilelistProcessor.VerifyMode.VerifyStrict, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            if (!m_options.Dryrun)
                await db.Transaction
                    .CommitAsync("ComitDelete")
                    .ConfigureAwait(false);
        }

        public async Task DoRunAsync(LocalDeleteDatabase db, bool hasVerifiedBackend, bool forceCompact, IBackendManager backendManager)
        {
            if (!hasVerifiedBackend)
                await FilelistProcessor.VerifyRemoteListAsync(backendManager, m_options, db, m_result.BackendWriter, latestVolumesOnly: true, verifyMode: FilelistProcessor.VerifyMode.VerifyStrict, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

            // We collapse the async enumerablo into a array to avoid multiple
            // enumerations (and thus multiple database queries)
            var filesets = await db
                .FilesetsWithBackupVersionAsync(m_result.TaskControl.ProgressToken)
                .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            // A label marks a version that the user wants to find again. With --keep-versions-with-label
            // the options that choose versions by age, number or size leave those versions.
            // A version that is named with --version is removed anyway, as the user chose it.
            var keptForLabel = new List<IListResultFileset>();
            IEnumerable<IListResultFileset> WithoutLabelled(IEnumerable<IListResultFileset> candidates)
            {
                foreach (var candidate in candidates)
                    if (m_options.KeepVersionsWithLabel && !string.IsNullOrWhiteSpace(candidate.Label))
                        keptForLabel.Add(candidate);
                    else
                        yield return candidate;
            }

            List<IListResultFileset> versionsToDelete =
            [
                .. new SpecificVersionsRemover(m_options).GetFilesetsToDelete(filesets),
                .. WithoutLabelled(new KeepTimeRemover(m_options).GetFilesetsToDelete(filesets)),
                .. WithoutLabelled(new RetentionPolicyRemover(m_options).GetFilesetsToDelete(filesets)),
            ];

            // When determining the number of full versions to keep, we need to ignore the versions already marked for removal.
            versionsToDelete.AddRange(WithoutLabelled(new KeepVersionsRemover(m_options).GetFilesetsToDelete(filesets.Except(versionsToDelete)).ToList()));

            // In case multiple options are supplied, only consider distinct versions to delete.
            versionsToDelete = versionsToDelete.DistinctBy(x => x.Version).ToList();

            // The size limit is applied last, to the versions the other options keep
            long sizeTarget = 0;
            var overSizeTarget = false;
            if (m_options.KeepSize > 0)
            {
                var kept = filesets.Except(versionsToDelete).OrderByDescending(x => x.Time).ToList();
                if (kept.Count > 1)
                {
                    var estimate = await db.EstimateKeptSizeAsync(kept.Select(x => x.Time), m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    var overLimit = WithoutLabelled(KeepSizeRemover.GetFilesetsToDelete(kept, estimate, m_options.KeepSize, m_options.QuotaWarningThreshold)).ToList();
                    versionsToDelete.AddRange(overLimit);

                    // The estimate leaves out data that is no longer used, which takes space until a compact removes it
                    var left = kept.Except(overLimit).Select(x => x.Time.ToUniversalTime());
                    sizeTarget = KeepSizeRemover.GetBlockVolumeSizeTarget(estimate, left, m_options.KeepSize);
                    overSizeTarget = estimate.BlockVolumesSize > sizeTarget;
                }
            }

            keptForLabel = keptForLabel.DistinctBy(x => x.Version).Where(x => versionsToDelete.All(y => y.Version != x.Version)).ToList();
            if (keptForLabel.Count > 0)
                Logging.Log.WriteInformationMessage(LOGTAG, "KeepingVersionsWithLabel", "Keeping {0} version(s) that would be removed, because they have a label and --{1} is set: {2}", keptForLabel.Count, "keep-versions-with-label", string.Join(", ", keptForLabel.OrderBy(x => x.Version).Select(x => x.Version)));

            if (!m_options.AllowFullRemoval && filesets.Length == versionsToDelete.Count)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "PreventingLastFilesetRemoval", null, "Preventing removal of last fileset, use --{0} to allow removal ...", "allow-full-removal");
                versionsToDelete = versionsToDelete.OrderBy(x => x.Version).Skip(1).ToList();
            }

            if (versionsToDelete.Count == 0)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "NoFilesetsToDelete", "No remote filesets should be deleted");
            }
            else
            {
                // If any of the block/index volumes referenced by a candidate fileset are locked,
                // keep the fileset (we cannot remove it while its dependencies are locked).
                var nowEpochSeconds = Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(DateTime.UtcNow);
                var deletionCandidates = new List<IListResultFileset>(versionsToDelete.Count);
                foreach (var fileset in versionsToDelete)
                {
                    var filesetId = await db.GetFilesetIdByTimeAsync(fileset.Time, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    if (filesetId <= 0)
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "FilesetNotFound", null, "Fileset {0} not found in database", fileset.Time);
                        continue;
                    }

                    // Skip deleting a fileset if the fileset volume itself is currently locked.
                    var filesetVolume = await db.GetRemoteVolumeFromFilesetIDAsync(filesetId, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    if (HasActiveLock(filesetVolume.LockExpirationTime))
                    {
                        Logging.Log.WriteWarningMessage(
                            LOGTAG,
                            "SkipDeleteFilesetDueToLockedFilesetVolume",
                            null,
                            "Skipping deletion of fileset version {0} ({1}) because the fileset volume has an active lock until {2:u}",
                            fileset.Version,
                            fileset.Time,
                            filesetVolume.LockExpirationTime!.Value.ToUniversalTime()
                        );
                        continue;
                    }

                    deletionCandidates.Add(fileset);
                }

                versionsToDelete = deletionCandidates;

                if (versionsToDelete.Count == 0)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "NoFilesetsToDelete", "No remote filesets should be deleted");
                    m_result.SetResults([], m_options.Dryrun);
                    return;
                }

                Logging.Log.WriteInformationMessage(LOGTAG, "DeleteRemoteFileset", "Deleting {0} remote fileset(s) ...", versionsToDelete.Count);

                var lst = await db
                    .DropFilesetsFromTableAsync(
                        versionsToDelete
                            .Select(x => x.Time)
                            .ToArray(),
                        m_result.TaskControl.ProgressToken
                    )
                    .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

                foreach (var f in lst)
                    await db
                        .UpdateRemoteVolumeAsync(f.Key, RemoteVolumeState.Deleting, f.Value, null, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);

                if (!m_options.Dryrun)
                    await db.Transaction
                        .CommitAsync("CommitBeforeDelete", true, m_result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);

                foreach (var f in lst)
                {
                    if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                    {
                        await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                        return;
                    }

                    if (!m_options.Dryrun)
                        await backendManager.DeleteAsync(f.Key, f.Value, false, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    else
                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteRemoteFileset", "Would delete remote fileset: {0}", f.Key);
                }

                await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);

                var count = lst.Length;
                if (!m_options.Dryrun)
                {
                    m_destinationChanged |= count > 0;

                    if (count == 0)
                        Logging.Log.WriteInformationMessage(LOGTAG, "DeleteResults", "No remote filesets were deleted");
                    else
                        Logging.Log.WriteInformationMessage(LOGTAG, "DeleteResults", "Deleted {0} remote fileset(s)", count);
                }
                else
                {

                    if (count == 0)
                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteResults", "No remote filesets would be deleted");
                    else
                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteResults", "{0} remote fileset(s) would be deleted", count);

                    if (count > 0 && m_options.Dryrun)
                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldDeleteHelp", "Remove --dry-run to actually delete files");
                }
            }

            if (!m_options.NoAutoCompact && (forceCompact || versionsToDelete.Count > 0 || overSizeTarget))
            {
                m_destinationChanged |= !m_options.Dryrun;
                m_result.CompactResults = new CompactResults(m_result);
                await new CompactHandler(m_options, (CompactResults)m_result.CompactResults, m_compactProgressRange) { SizeTarget = sizeTarget }
                    .DoCompactAsync(db, true, backendManager).ConfigureAwait(false);
            }

            m_result.SetResults(versionsToDelete.Select(v => new Tuple<long, DateTime>(v.Version, v.Time)), m_options.Dryrun);
        }

        internal static bool HasActiveLock(DateTime? lockExpirationTime)
            => lockExpirationTime.HasValue && lockExpirationTime.Value.ToUniversalTime() > DateTime.UtcNow;
    }

    public abstract class FilesetRemover
    {
        protected readonly Options Options;

        protected FilesetRemover(Options options)
        {
            this.Options = options;
        }

        public abstract IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> filesets);
    }

    /// <summary>
    /// Remove versions specified by the --version option.
    /// </summary>
    public class SpecificVersionsRemover : FilesetRemover
    {
        public SpecificVersionsRemover(Options options) : base(options)
        {
        }

        public override IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> filesets)
        {
            ISet<long> versionsToDelete = new HashSet<long>(this.Options.Version ?? new long[0]);
            return filesets.Where(x => versionsToDelete.Contains(x.Version));
        }
    }

    /// <summary>
    /// Keep backups that are newer than the date specified by the --keep-time option.
    /// If none of the retained versions are full backups, then continue to keep versions
    /// until we have a full backup.
    /// </summary>
    public class KeepTimeRemover : FilesetRemover
    {
        public KeepTimeRemover(Options options) : base(options)
        {
        }

        public override IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> filesets)
        {
            IListResultFileset[] sortedFilesets = filesets.OrderByDescending(x => x.Time).ToArray();
            List<IListResultFileset> versionsToDelete = new List<IListResultFileset>();

            DateTime earliestTime = this.Options.KeepTime;
            if (earliestTime.Ticks > 0)
            {
                bool haveFullBackup = false;
                versionsToDelete.AddRange(sortedFilesets.SkipWhile(x =>
                {
                    bool keepBackup = (x.Time >= earliestTime) || !haveFullBackup;
                    haveFullBackup = haveFullBackup || (x.IsFullBackup == BackupType.FULL_BACKUP);
                    return keepBackup;
                }));
            }

            return versionsToDelete;
        }
    }

    /// <summary>
    /// Keep a number of recent full backups as specified by the --keep-versions option.
    /// Partial backups that are surrounded by full backups will also be removed.
    /// </summary>
    public class KeepVersionsRemover : FilesetRemover
    {
        public KeepVersionsRemover(Options options) : base(options)
        {
        }

        public override IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> filesets)
        {
            IListResultFileset[] sortedFilesets = filesets.OrderByDescending(x => x.Time).ToArray();
            List<IListResultFileset> versionsToDelete = new List<IListResultFileset>();

            // Check how many full backups will be remaining after the previous steps
            // and remove oldest backups while there are still more backups than should be kept as specified via option
            int fullVersionsToKeep = this.Options.KeepVersions;
            if (fullVersionsToKeep > 0 && fullVersionsToKeep < sortedFilesets.Length)
            {
                int fullVersionsKept = 0;
                ISet<IListResultFileset> intermediatePartials = new HashSet<IListResultFileset>();

                // Enumerate the collection starting from the most recent full backup.
                foreach (IListResultFileset fileset in sortedFilesets.SkipWhile(x => x.IsFullBackup == BackupType.PARTIAL_BACKUP))
                {
                    if (fullVersionsKept >= fullVersionsToKeep)
                    {
                        // If we have enough full backups, delete all older backups.
                        versionsToDelete.Add(fileset);
                    }
                    else if (fileset.IsFullBackup == BackupType.FULL_BACKUP)
                    {
                        // We can delete partial backups that are surrounded by full backups.
                        versionsToDelete.AddRange(intermediatePartials);
                        intermediatePartials.Clear();
                        fullVersionsKept++;
                    }
                    else
                    {
                        intermediatePartials.Add(fileset);
                    }
                }
            }

            return versionsToDelete;
        }
    }

    /// <summary>
    /// Remove backups according to the --retention-policy option.
    /// Partial backups are not removed, unless --retention-policy-delete-partials is set: then a partial backup
    /// with a full backup before and after it is removed, as --keep-versions does, except in a time frame that keeps all versions.
    /// </summary>
    /// <summary>
    /// Selects the oldest versions to delete so the versions left fit in a size
    /// </summary>
    internal static class KeepSizeRemover
    {
        private static readonly string LOGTAG_SIZE = DeleteHandler.LOGTAG + ":KeepSize";

        /// <summary>
        /// Returns the oldest versions to delete, so the estimated space of the versions left is
        /// within the limit. The newest version is always kept.
        /// </summary>
        /// <param name="kept">The versions kept by the other options.</param>
        /// <param name="estimate">The space the data of the kept versions takes, by the newest version that uses it.</param>
        /// <param name="limit">The largest space the versions left should take.</param>
        /// <param name="warningThreshold">A percentage: warn when the room the newest version leaves under the limit is less than this part of its size. Zero does not warn.</param>
        /// <returns>The versions to delete.</returns>
        public static IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> kept, LocalDeleteDatabase.KeptSizeEstimate estimate, long limit, int warningThreshold = 0)
        {
            var newestFirst = kept.OrderByDescending(x => x.Time).ToList();
            if (newestFirst.Count == 0)
                return [];

            // Index volumes describe the block volumes, so they shrink with the data
            var indexRatio = estimate.BlockVolumesSize > 0 ? (double)estimate.IndexVolumesSize / estimate.BlockVolumesSize : 0;

            // Keeping the newest n versions keeps the data whose newest use is one of them
            var keepCount = 1;
            long data = 0;
            long filelists = 0;
            long sizeOfKeepCount = 0;
            long sizeOfNewest = 0;
            for (var n = 1; n <= newestFirst.Count; n++)
            {
                var time = newestFirst[n - 1].Time.ToUniversalTime();
                data += estimate.DataByNewestUse.GetValueOrDefault(time);
                filelists += estimate.FilelistSizes.GetValueOrDefault(time);
                var size = data + (long)(data * indexRatio) + filelists;
                if (n == 1)
                    sizeOfNewest = size;

                if (n == 1 || size <= limit)
                {
                    keepCount = n;
                    sizeOfKeepCount = size;
                }
                else
                    break;
            }

            if (sizeOfKeepCount > limit)
                Logging.Log.WriteWarningMessage(LOGTAG_SIZE, "NewestVersionOverSizeLimit", null, "The newest version takes an estimated {0}, which is more than the limit of {1} set with --{2}", Library.Utility.Utility.FormatSizeString(sizeOfKeepCount), Library.Utility.Utility.FormatSizeString(limit), "keep-size");
            else if (limit - sizeOfNewest < warningThreshold / 100.0 * sizeOfNewest)
                Logging.Log.WriteWarningMessage(LOGTAG_SIZE, "NewestVersionNearSizeLimit", null, "The newest version takes an estimated {0}, close to the limit of {1} set with --{2}; if it grows past the limit, no older version can be kept", Library.Utility.Utility.FormatSizeString(sizeOfNewest), Library.Utility.Utility.FormatSizeString(limit), "keep-size");

            var toDelete = newestFirst.Skip(keepCount).ToList();
            if (toDelete.Count > 0)
                Logging.Log.WriteInformationMessage(LOGTAG_SIZE, "DeletingVersionsOverSizeLimit", "Keeping {0} version(s) in an estimated {1}, within the limit of {2}; deleting {3} older version(s)", keepCount, Library.Utility.Utility.FormatSizeString(sizeOfKeepCount), Library.Utility.Utility.FormatSizeString(limit), toDelete.Count);

            return toDelete;
        }

        /// <summary>
        /// Returns the largest size the block volumes may take, so that they, the index volumes that
        /// describe them, and the filelists of the versions left fit within the limit.
        /// </summary>
        /// <param name="estimate">The space the data of the kept versions takes.</param>
        /// <param name="versionsLeft">The times, in UTC, of the versions that are not deleted.</param>
        /// <param name="limit">The largest space the versions left should take.</param>
        /// <returns>The size target for the block volumes; at least 1, so a limit that cannot be met still means "as small as possible".</returns>
        public static long GetBlockVolumeSizeTarget(LocalDeleteDatabase.KeptSizeEstimate estimate, IEnumerable<DateTime> versionsLeft, long limit)
        {
            var indexRatio = estimate.BlockVolumesSize > 0 ? (double)estimate.IndexVolumesSize / estimate.BlockVolumesSize : 0;
            var filelists = versionsLeft.Sum(x => estimate.FilelistSizes.GetValueOrDefault(x));
            return Math.Max(1, (long)((limit - filelists) / (1 + indexRatio)));
        }
    }

    public class RetentionPolicyRemover : FilesetRemover
    {
        private static readonly string LOGTAG_RETENTION = DeleteHandler.LOGTAG + ":RetentionPolicy";

        public RetentionPolicyRemover(Options options) : base(options)
        {
        }

        public override IEnumerable<IListResultFileset> GetFilesetsToDelete(IEnumerable<IListResultFileset> filesets)
        {
            IListResultFileset[] sortedFilesets = filesets.OrderByDescending(x => x.Time).ToArray();
            List<IListResultFileset> versionsToDelete = new List<IListResultFileset>();

            List<Options.RetentionPolicyValue> retentionPolicyOptionValues = this.Options.RetentionPolicy;
            if (retentionPolicyOptionValues.Count == 0 || sortedFilesets.Length == 0)
            {
                return versionsToDelete;
            }

            Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "StartCheck", "Start checking if backups can be removed");

            // Work with a copy to not modify the enumeration that the caller passed
            List<IListResultFileset> clonedBackupList = new List<IListResultFileset>(sortedFilesets);

            // Most recent backup usually should never get deleted in this process, so exclude it for now,
            // but keep a reference to potential delete it when allow-full-removal is set
            IListResultFileset mostRecentBackup = clonedBackupList.ElementAt(0);
            clonedBackupList.RemoveAt(0);
            bool deleteMostRecentBackup = this.Options.AllowFullRemoval;

            // The partial backups that --keep-versions also deletes: those with a full backup before and after them
            bool deletePartials = this.Options.RetentionPolicyDeletePartials;
            DateTime[] fullBackupTimes = sortedFilesets.Where(x => x.IsFullBackup == BackupType.FULL_BACKUP).Select(x => x.Time).ToArray();
            bool IsBetweenFullBackups(IListResultFileset fileset)
                => fullBackupTimes.Any(x => x < fileset.Time) && fullBackupTimes.Any(x => x > fileset.Time);

            Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "FramesAndIntervals", "Time frames and intervals pairs: {0}", string.Join(", ", retentionPolicyOptionValues));
            Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "BackupList", "Backups to consider: {0}", string.Join(", ", clonedBackupList.Select(x => x.Time)));

            // Collect all potential backups in each time frame and thin out according to the specified interval,
            // starting with the oldest backup in that time frame.
            // The order in which the time frames values are checked has to be from the smallest to the largest.
            DateTime now = DateTime.Now;
            foreach (Options.RetentionPolicyValue singleRetentionPolicyOptionValue in retentionPolicyOptionValues.OrderBy(x => x.Timeframe))
            {
                // The timeframe in the retention policy option is only a timespan which has to be applied to the current DateTime to get the actual lower bound
                DateTime timeFrame = (singleRetentionPolicyOptionValue.IsUnlimtedTimeframe()) ? DateTime.MinValue : (now - singleRetentionPolicyOptionValue.Timeframe);

                Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "NextTimeAndFrame", "Next time frame and interval pair: {0}", singleRetentionPolicyOptionValue);

                // A scheduled backup can start a little later than the one before it, so the interval
                // gets the same tolerance as --keep-time: 1% of the interval, at most one hour
                TimeSpan minimumInterval = this.Options.DisableTimeTolerance
                    ? singleRetentionPolicyOptionValue.Interval
                    : singleRetentionPolicyOptionValue.Interval - TimeSpan.FromSeconds(Math.Min(singleRetentionPolicyOptionValue.Interval.TotalSeconds / 100, 60.0 * 60.0));

                List<IListResultFileset> backupsInTimeFrame = new List<IListResultFileset>();
                while (clonedBackupList.Count > 0 && clonedBackupList[0].Time >= timeFrame)
                {
                    backupsInTimeFrame.Insert(0, clonedBackupList[0]); // Insert at beginning to reverse order, which is necessary for next step
                    clonedBackupList.RemoveAt(0); // remove from here to not handle the same backup in two time frames
                }

                Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "BackupsInFrame", "Backups in this time frame: {0}", string.Join(", ", backupsInTimeFrame.Select(x => x.Time)));

                // Run through backups in this time frame
                IListResultFileset? lastKept = null;
                foreach (IListResultFileset fileset in backupsInTimeFrame)
                {
                    bool isFullBackup = fileset.IsFullBackup == BackupType.FULL_BACKUP;

                    // A partial backup never counts towards the interval, so it is kept or deleted on its own
                    if (!isFullBackup && deletePartials && !singleRetentionPolicyOptionValue.IsKeepAllVersions() && IsBetweenFullBackups(fileset))
                    {
                        Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "DeletingBackups", "Deleting partial backup between full backups: {0}", fileset.Time);
                        versionsToDelete.Add(fileset);
                        continue;
                    }

                    // Keep this backup if
                    // - no backup has yet been added to the time frame (keeps at least the oldest backup in a time frame)
                    // - difference between last added backup and this backup is bigger than the specified interval
                    if (lastKept == null || singleRetentionPolicyOptionValue.IsKeepAllVersions() || (fileset.Time - lastKept.Time) >= minimumInterval)
                    {
                        Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "KeepBackups", $"Keeping {(isFullBackup ? "" : "partial")} backup: {fileset.Time}", Logging.LogMessageType.Profiling);
                        if (isFullBackup)
                        {
                            lastKept = fileset;
                        }
                    }
                    else
                    {
                        if (isFullBackup)
                        {
                            Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "DeletingBackups", "Deleting backup: {0}", fileset.Time);
                            versionsToDelete.Add(fileset);
                        }
                        else
                        {
                            Logging.Log.WriteProfilingMessage(LOGTAG_RETENTION, "KeepBackups", $"Keeping partial backup: {fileset.Time}", Logging.LogMessageType.Profiling);
                        }
                    }
                }

                // Check if most recent backup is outside of this time frame (meaning older/smaller)
                deleteMostRecentBackup &= (mostRecentBackup.Time < timeFrame);
            }

            // Delete all remaining backups
            versionsToDelete.AddRange(clonedBackupList);
            Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "BackupsToDelete", "Backups outside of all time frames and thus getting deleted: {0}", string.Join(", ", clonedBackupList.Select(x => x.Time)));

            // Delete most recent backup if allow-full-removal is set and the most current backup is outside of any time frame
            if (deleteMostRecentBackup)
            {
                versionsToDelete.Add(mostRecentBackup);
                Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "DeleteMostRecent", "Deleting most recent backup: {0}", mostRecentBackup.Time);
            }

            // Keep the most recent of the backups marked for deletion until the minimum number of full versions remains
            int minimumVersions = this.Options.RetentionPolicyMinimumVersions;
            if (minimumVersions > 0)
            {
                int fullVersionsRemaining = sortedFilesets.Count(x => x.IsFullBackup == BackupType.FULL_BACKUP) - versionsToDelete.Count(x => x.IsFullBackup == BackupType.FULL_BACKUP);
                foreach (IListResultFileset fileset in versionsToDelete.Where(x => x.IsFullBackup == BackupType.FULL_BACKUP).OrderByDescending(x => x.Time).ToList())
                {
                    if (fullVersionsRemaining >= minimumVersions)
                        break;

                    versionsToDelete.Remove(fileset);
                    fullVersionsRemaining++;
                    Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "KeepForMinimumVersions", "Keeping backup {0} to keep at least {1} versions", fileset.Time, minimumVersions);
                }
            }

            Logging.Log.WriteInformationMessage(LOGTAG_RETENTION, "AllBackupsToDelete", "All backups to delete: {0}", string.Join(", ", versionsToDelete.Select(x => x.Time).OrderByDescending(x => x)));

            return versionsToDelete;
        }
    }
}

