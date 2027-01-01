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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using SharpAESCrypt;

namespace Duplicati.Library.Main.Operation
{
    internal class ListBrokenFilesHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(ListBrokenFilesHandler));
        protected readonly Options m_options;
        protected readonly ListBrokenFilesResults m_result;

        public ListBrokenFilesHandler(Options options, ListBrokenFilesResults result)
        {
            m_options = options;
            m_result = result;
        }

        public async Task RunAsync(IBackendManager backendManager, IFilter filter, Func<long, DateTime, long, string, long, bool>? callbackhandler = null)
        {
            if (!File.Exists(m_options.Dbpath))
                throw new UserInformationException(string.Format("Database file does not exist: {0}", m_options.Dbpath), "DatabaseDoesNotExist");

            await using var db = await Database.Local.LocalListBrokenFilesDatabase.CreateAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            await Utility.UpdateOptionsFromDbAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            await Utility.VerifyOptionsAndUpdateDatabaseAsync(db, m_options, m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);
            await DoRunAsync(backendManager, db, filter, callbackhandler).ConfigureAwait(false);
            await db.Transaction.RollBackAsync().ConfigureAwait(false);
        }

        public static async Task<((DateTime FilesetTime, long FilesetID, long RemoveCount)[]?, List<Database.RemoteVolumeEntry>? Missing)> GetBrokenFilesetsFromRemoteAsync(IBackendManager backendManager, BasicResults result, Database.Local.LocalListBrokenFilesDatabase db, Options options)
        {
            List<Database.RemoteVolumeEntry>? missing = null;
            var brokensets = await db
                .GetBrokenFilesetsAsync(options.Time, options.Version, ignoreReplaceableMetadata: false, result.TaskControl.ProgressToken)
                .ToArrayAsync(cancellationToken: result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            if (brokensets.Length == 0)
            {
                if (await db.RepairInProgressAsync(result.TaskControl.ProgressToken).ConfigureAwait(false))
                    throw new UserInformationException("Cannot continue because the database is marked as being under repair, but does not have broken files.", "CannotListOnDatabaseInRepair");

                Logging.Log.WriteInformationMessage(LOGTAG, "NoBrokenFilesetsInDatabase", "No broken filesets found in database, checking for missing remote files");

                var remotestate = await FilelistProcessor.RemoteListAnalysisAsync(backendManager, options, db, result.BackendWriter, null, null, FilelistProcessor.VerifyMode.VerifyOnly, result.TaskControl.ProgressToken).ConfigureAwait(false);
                if (!remotestate.ParsedVolumes.Any())
                    throw new UserInformationException("No remote volumes were found, refusing purge", "CannotPurgeWithNoRemoteVolumes");

                missing = remotestate.MissingVolumes.ToList();

                // Everything in a filelist is also in the database. Dropping it would remove a version that can
                // still be restored, so leave it for the repair to upload again.
                var missingFilelists = missing.RemoveAll(x => x.Type == RemoteVolumeType.Files);
                if (missingFilelists > 0)
                    Logging.Log.WriteWarningMessage(LOGTAG, "MissingFilelistsNotPurged", null, "{0} filelist(s) are missing from the remote storage. No version is removed because of this. Run repair afterwards to upload the filelist(s) that are still missing", missingFilelists);

                // An index file is also made from the database. The repair only writes it again while it is
                // registered, so dropping it here would leave its data files without an index file until the
                // next backup. One that only describes missing data files is dropped as orphaned below.
                var missingIndexFiles = missing.Where(x => x.Type == RemoteVolumeType.Index).Select(x => x.Name).ToHashSet();
                missing.RemoveAll(x => x.Type == RemoteVolumeType.Index);

                if (options.PurgeDamagedVolumes)
                    missing.AddRange(await FindDamagedBlockVolumesAsync(backendManager, db, options, missing, result.TaskControl.ProgressToken).ConfigureAwait(false));

                if (missing.Count == 0)
                {
                    WarnAboutMissingIndexFiles(missingIndexFiles.Count);
                    Logging.Log.WriteInformationMessage(LOGTAG, "NoMissingFilesFound", "Skipping operation because no data files were found to be missing, and no filesets were recorded as broken.");
                    return (null, missing);
                }

                // Mark all volumes as disposable
                foreach (var f in missing)
                    await db
                        .UpdateRemoteVolumeAsync(f.Name, RemoteVolumeState.Deleting, f.Size, f.Hash, result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);

                Logging.Log.WriteInformationMessage(LOGTAG, "MarkedRemoteFilesForDeletion", "Marked {0} remote files for deletion", missing.Count);

                // Drop all content from tables
                await db
                    .RemoveMissingBlocksAsync(missing.Select(x => x.Name), result.TaskControl.ProgressToken)
                    .ConfigureAwait(false);

                // Mark all orphaned index files as disposable after removing the missing block files
                await foreach (var f in db.GetOrphanedIndexFilesAsync(result.TaskControl.ProgressToken).ConfigureAwait(false))
                {
                    await db
                        .UpdateRemoteVolumeAsync(f.Name, RemoteVolumeState.Deleting, f.Size, f.Hash, result.TaskControl.ProgressToken)
                        .ConfigureAwait(false);
                    missingIndexFiles.Remove(f.Name);
                }

                WarnAboutMissingIndexFiles(missingIndexFiles.Count);

                brokensets = await db
                    .GetBrokenFilesetsAsync(options.Time, options.Version, ignoreReplaceableMetadata: false, result.TaskControl.ProgressToken)
                    .ToArrayAsync()
                    .ConfigureAwait(false);
            }

            return (brokensets, missing);
        }

        /// <summary>
        /// Warns that index files are missing and are left for the repair to upload again.
        /// </summary>
        /// <param name="count">The number of missing index files that are still needed</param>
        private static void WarnAboutMissingIndexFiles(int count)
        {
            if (count > 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "MissingIndexFilesNotPurged", null, "{0} index file(s) are missing from the remote storage. They are not removed, as they can be made again. Run repair afterwards to upload the index file(s) that are still missing", count);
        }

        /// <summary>
        /// Downloads every block volume and returns the ones that fail the size or hash check and
        /// cannot be repaired from a parity file. Any other failure to download stops the operation,
        /// so a volume is never taken as damaged because the destination could not be reached.
        /// </summary>
        /// <param name="backendManager">The backend manager</param>
        /// <param name="db">The database</param>
        /// <param name="options">The options</param>
        /// <param name="missing">The volumes that are missing, which are not downloaded</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The damaged block volumes</returns>
        private static async Task<List<Database.RemoteVolumeEntry>> FindDamagedBlockVolumesAsync(IBackendManager backendManager, Database.Local.LocalListBrokenFilesDatabase db, Options options, List<Database.RemoteVolumeEntry> missing, System.Threading.CancellationToken cancellationToken)
        {
            if (options.SkipFileHashChecks)
                throw new UserInformationException("Damaged volumes cannot be found when the hash checks are skipped", "CannotFindDamagedVolumesWithoutHashChecks");

            var missingNames = new HashSet<string>(missing.Select(x => x.Name));
            var volumes = await db.GetRemoteVolumesAsync(cancellationToken)
                .Where(x => x.Type == RemoteVolumeType.Blocks && (x.State == RemoteVolumeState.Uploaded || x.State == RemoteVolumeState.Verified) && !missingNames.Contains(x.Name))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var damaged = new List<Database.RemoteVolumeEntry>();
            foreach (var volume in volumes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (volume.Size <= 0 || string.IsNullOrWhiteSpace(volume.Hash))
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "DamagedVolumeCheckSkipped", null, "No size or hash is recorded for {0}, so it is not checked", volume.Name);
                    continue;
                }

                try
                {
                    using (await backendManager.GetAsync(volume.Name, volume.Hash, volume.Size, allowParityRepair: true, cancellationToken).ConfigureAwait(false))
                    { }
                }
                catch (HashMismatchException ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "DamagedVolumeFound", ex, "The block volume {0} is damaged and will be purged: {1}", volume.Name, ex.Message);
                    damaged.Add(volume);
                }
            }

            Logging.Log.WriteInformationMessage(LOGTAG, "DamagedVolumesChecked", "Checked {0} block volumes, found {1} damaged", volumes.Count, damaged.Count);
            return damaged;
        }

        private async Task DoRunAsync(IBackendManager backendManager, Database.Local.LocalListBrokenFilesDatabase db, IFilter filter, Func<long, DateTime, long, string, long, bool>? callbackhandler)
        {
            if (filter != null && !filter.Empty)
                throw new UserInformationException("Filters are not supported for this operation", "FiltersAreNotSupportedForListBrokenFiles");

            if (await db.PartiallyRecreatedAsync(m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                throw new UserInformationException("The command does not work on partially recreated databases", "ListBrokenFilesDoesNotWorkOnPartialDatabase");

            (var brokensets, var missing) = await GetBrokenFilesetsFromRemoteAsync(backendManager, m_result, db, m_options).ConfigureAwait(false);
            if (brokensets == null)
                return;

            if (brokensets.Length == 0)
            {
                m_result.BrokenFiles = [];

                if (missing == null)
                    Logging.Log.WriteInformationMessage(LOGTAG, "NoBrokenFilesets", "Found no broken filesets");
                else if (missing.Count == 0)
                    Logging.Log.WriteInformationMessage(LOGTAG, "NoBrokenFilesetsOrMissingFiles", "Found no broken filesets and no missing remote files");
                else
                    Logging.Log.WriteInformationMessage(LOGTAG, "NoBrokenSetsButMissingRemoteFiles", string.Format("Found no broken filesets, but {0} missing remote files. Run purge-broken-files.", missing.Count));

                return;
            }

            var fstimes = await db
                .FilesetTimesAsync(m_result.TaskControl.ProgressToken)
                .ToListAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                .ConfigureAwait(false);

            var brokenfilesets =
                brokensets.Select(x => new
                {
                    Version = fstimes.FindIndex(y => y.Key == x.FilesetID),
                    Timestamp = x.FilesetTime,
                    FilesetID = x.FilesetID,
                    BrokenCount = x.RemoveCount
                }
              )
              .ToArray();


            m_result.BrokenFiles =
                await Task.WhenAll(brokenfilesets.Select(
                    async x => new Tuple<long, DateTime, IEnumerable<Tuple<string, long>>>(
                                x.Version,
                                x.Timestamp,
                                callbackhandler == null && !m_options.ListSetsOnly
                                    ? await db
                                        .GetBrokenFilenamesAsync(x.FilesetID, ignoreReplaceableMetadata: false, m_result.TaskControl.ProgressToken)
                                        .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                                        .ConfigureAwait(false)
                                    : new MockList<Tuple<string, long>>((int)x.BrokenCount)
                )))
                    .ConfigureAwait(false);


            if (callbackhandler != null)
                foreach (var bs in brokenfilesets)
                    await foreach (var fe in db.GetBrokenFilenamesAsync(bs.FilesetID, ignoreReplaceableMetadata: false, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                        if (!callbackhandler(bs.Version, bs.Timestamp, bs.BrokenCount, fe.Item1, fe.Item2))
                            break;
        }

        private class MockList<T> : IList<T>
        {
            private readonly List<T> _dummy = new List<T>();
            public MockList(int count)
            {
                Count = count;
            }

            public T this[int index]
            {
                get { throw new NotImplementedException(); }
                set { throw new NotImplementedException(); }
            }

            public int Count { get; private set; }

            public bool IsReadOnly => true;

            public void Add(T item)
                => throw new NotImplementedException();
            public void Clear()
                => throw new NotImplementedException();
            public bool Contains(T item)
                => throw new NotImplementedException();
            public void CopyTo(T[] array, int arrayIndex)
                => throw new NotImplementedException();
            public IEnumerator<T> GetEnumerator()
                => _dummy.GetEnumerator();

            public int IndexOf(T item)
                => throw new NotImplementedException();
            public void Insert(int index, T item)
                => throw new NotImplementedException();
            public bool Remove(T item)
                => throw new NotImplementedException();
            public void RemoveAt(int index)
                => throw new NotImplementedException();
            IEnumerator IEnumerable.GetEnumerator()
                => _dummy.GetEnumerator();
        }
    }
}
