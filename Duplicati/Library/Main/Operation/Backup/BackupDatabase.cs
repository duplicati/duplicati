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
using System.Threading.Tasks;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation.Common;
using System.Collections.Generic;
using Duplicati.Library.Main.Volumes;
using System.Linq;
using Duplicati.Library.Interface;
using System.Threading;

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// Asynchronous interface that ensures all requests
    /// to the database are performed in a sequential manner
    /// </summary>
    internal class BackupDatabase : DatabaseCommon
    {
        private readonly LocalBackupDatabase m_database;

        public class FileEntryData
        {
            public long id;
            public DateTime modified;
            public long filesize;
            public string? metahash;
            public long metasize;
        }

        public BackupDatabase(LocalBackupDatabase database, Options options)
            : base(database, options)
        {
            m_database = database;
        }

        public Task<HashSet<string>> GetPathsInFilesetAsync(long filesetId, IEnumerable<string> paths, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetPathsInFilesetAsync(filesetId, paths, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AddFilesetFailedPathsAsync(long filesetId, IEnumerable<Volumes.FilesetFailedPath> paths, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddFilesetFailedPathsAsync(filesetId, paths, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task UpdateFilesetPathCountsAsync(long filesetId, Volumes.FilesetPathCounts? counts, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .UpdateFilesetPathCountsAsync(filesetId, counts, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<long> FindBlockIDAsync(string hash, long size, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .FindBlockIDAsync(hash, size, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<bool> AddBlockAsync(string hash, long size, long volumeid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddBlockAsync(hash, size, volumeid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<string?> GetFileHashAsync(long fileid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetFileHashAsync(fileid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(bool, long)> AddMetadatasetAsync(string hash, long size, long blocksetid, IMetahash metahash, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddMetadatasetAsync(hash, size, blocksetid, metahash, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(bool, long)> GetMetadataIDAsync(string hash, long size, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetMetadatasetIDAsync(hash, size, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AddDirectoryEntryAsync(string filename, long metadataid, DateTime lastModified, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddDirectoryEntryAsync(filename, metadataid, lastModified, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AddSymlinkEntryAsync(string filename, long metadataid, DateTime lastModified, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddSymlinkEntryAsync(filename, metadataid, lastModified, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(string MetadataHash, long Size)?> GetMetadataHashAndSizeForFileAsync(long fileid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetMetadataHashAndSizeForFileAsync(fileid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(long, DateTime, long)> GetFileLastModifiedAsync(long prefixid, string path, long lastfilesetid, bool includeLength, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetFileLastModifiedAsync(prefixid, path, lastfilesetid, includeLength, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<FileEntryData?> GetFileEntryAsync(long prefixid, string path, long lastfilesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
            {
                var (id, oldModified, lastFileSize, oldMetahash, oldMetasize) =
                    await m_database.GetFileEntryAsync(prefixid, path, lastfilesetid, cancellationToken)
                        .ConfigureAwait(false);

                return
                    id < 0 ?
                    null
                    :
                    new FileEntryData()
                    {
                        id = id,
                        modified = oldModified,
                        filesize = lastFileSize,
                        metahash = oldMetahash,
                        metasize = oldMetasize
                    };
            });
        }

        public Task<long> AddBlocksetAsync(string filehash, long size, int blocksize, IEnumerable<string> hashlist, IEnumerable<string> blocklisthashes, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
            {
                var (_, blocksetid) = await m_database
                    .AddBlocksetAsync(filehash, size, blocksize, hashlist, blocklisthashes, cancellationToken)
                    .ConfigureAwait(false);

                return blocksetid;
            });
        }

        public Task<long> GetOrCreatePathPrefixAsync(string prefix, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetOrCreatePathPrefixAsync(prefix, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AddFileAsync(long prefixid, string filename, DateTime lastmodified, long blocksetid, long metadataid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddFileAsync(prefixid, filename, lastmodified, blocksetid, metadataid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Gets the entries of all files in one folder of a fileset, to look files up without asking the database for each
        /// </summary>
        /// <param name="prefixid">The id of the path prefix of the folder</param>
        /// <param name="lastfilesetid">The id of the fileset</param>
        /// <param name="limit">The largest number of files to return</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The entries by file name, or <c>null</c> if the folder has more files than the limit or the files have to be looked up one by one</returns>
        public Task<Dictionary<string, FileEntryData>?> GetFileEntriesInPrefixAsync(long prefixid, long lastfilesetid, int limit, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
            {
                var entries = await m_database.GetFileEntriesInPrefixAsync(prefixid, lastfilesetid, limit, cancellationToken)
                    .ConfigureAwait(false);

                return entries?.ToDictionary(
                    x => x.Key,
                    x => new FileEntryData()
                    {
                        id = x.Value.Item1,
                        modified = x.Value.Item2,
                        filesize = x.Value.Item3,
                        metahash = x.Value.Item4,
                        metasize = x.Value.Item5
                    },
                    StringComparer.Ordinal);
            });
        }

        /// <summary>
        /// Adds a number of unmodified files to the fileset in one statement, so either all or none are added
        /// </summary>
        /// <param name="files">The id of each file and the time it was modified</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        public Task AddUnmodifiedAsync(IReadOnlyList<(long FileId, DateTime LastModified)> files, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddKnownFilesAsync(files, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AddUnmodifiedAsync(long fileid, DateTime lastModified, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AddKnownFileAsync(fileid, lastModified, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task RemoveDuplicatePathsFromFilesetAsync(long filesetId, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .RemoveDuplicatePathsFromFilesetAsync(filesetId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task MoveBlockToVolumeAsync(string blockkey, long size, long sourcevolumeid, long targetvolumeid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .MoveBlockToVolumeAsync(blockkey, size, sourcevolumeid, targetvolumeid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task SafeDeleteRemoteVolumeAsync(string remotename, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .SafeDeleteRemoteVolumeAsync(remotename, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<string[]> GetBlocklistHashesAsync(string remotename, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetBlocklistHashesAsync(remotename, cancellationToken)
                    .ConfigureAwait(false)
            );
        }


        public Task AppendFilesFromPreviousSetAsync(string[]? deletedFilelist, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AppendFilesFromPreviousSetAsync(deletedFilelist, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task AppendFilesFromPreviousSetAsync(string[]? deletedFilelist, long filesetid, long prevId, DateTime timestamp, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AppendFilesFromPreviousSetAsync(deletedFilelist, filesetid, prevId, timestamp, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Populates FilesetEntry table with files from previous fileset, which aren't
        /// yet part of the new fileset, and which aren't excluded by the (optional) exclusion
        /// predicate.
        /// </summary>
        /// <param name="exclusionPredicate">Optional exclusion predicate (true = exclude file)</param>
        public Task AppendFilesFromPreviousSetWithPredicateAsync(Func<string, long, bool> exclusionPredicate, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AppendFilesFromPreviousSetWithPredicateAsync(exclusionPredicate, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Copies the files of the previous fileset that are not covered by the change list into the current fileset
        /// </summary>
        /// <param name="changes">The change list entries; paths without a trailing separator, and whether everything below the path was rescanned</param>
        /// <param name="sourceRoots">The current source roots; entries outside them are not copied</param>
        /// <param name="lastFilesetId">The previous fileset, which the change list is relative to</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The number and combined size of the copied files</returns>
        public Task<(long Count, long Size)> AppendFilesFromPreviousSetExcludingListAsync(IAsyncEnumerable<(string Path, bool Recurse)> changes, IReadOnlyList<string> sourceRoots, long lastFilesetId, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .AppendFilesFromPreviousSetExcludingListAsync(changes, sourceRoots, lastFilesetId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Checks whether a path is part of a fileset
        /// </summary>
        /// <param name="path">The full path; folders end with a directory separator</param>
        /// <param name="filesetId">The fileset to look in</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>True if the fileset contains the path</returns>
        public Task<bool> IsPathInFilesetAsync(string path, long filesetId, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .IsPathInFilesetAsync(path, filesetId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Checks whether a folder, or anything below it, is part of a fileset
        /// </summary>
        /// <param name="folderPath">The full folder path, ending with a directory separator</param>
        /// <param name="filesetId">The fileset to look in</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>True if the fileset contains the folder or anything below it</returns>
        public Task<bool> IsFolderOrDescendantInFilesetAsync(string folderPath, long filesetId, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .IsFolderOrDescendantInFilesetAsync(folderPath, filesetId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Reads the source provider state stored with a fileset
        /// </summary>
        /// <param name="filesetId">The fileset</param>
        /// <param name="scope">The scope of the state</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The state, or null if none is stored</returns>
        public Task<SourceProviderState?> GetSourceProviderStateAsync(long filesetId, string scope, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetSourceProviderStateAsync(filesetId, scope, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<KeyValuePair<long, DateTime>[]> GetIncompleteFilesetsAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetIncompleteFilesetsAsync(cancellationToken)
                    .OrderBy(x => x.Value)
                    .ToArrayAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<KeyValuePair<long, DateTime>[]> GetFilesetTimesAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .FilesetTimesAsync(cancellationToken)
                    .ToArrayAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<long> CreateFilesetAsync(long volumeID, DateTime fileTime, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                {
                    var fs = await m_database
                        .CreateFilesetAsync(volumeID, fileTime, cancellationToken)
                        .ConfigureAwait(false);

                    await m_database.Transaction
                        .CommitAsync(cancellationToken)
                        .ConfigureAwait(false);

                    return fs;
                });
        }

        public Task LinkFilesetToVolumeAsync(long filesetid, long volumeid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .LinkFilesetToVolumeAsync(filesetid, volumeid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task WriteFilesetAsync(FilesetVolumeWriter fsw, long filesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .WriteFilesetAsync(fsw, filesetid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task PushTimestampChangesToPreviousVersionAsync(long filesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .PushTimestampChangesToPreviousVersionAsync(filesetid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task UpdateFilesetAndMarkAsFullBackupAsync(long filesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .UpdateFullBackupStateInFilesetAsync(filesetid, true, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task UpdateFilesetLabelAsync(long filesetid, string label, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .UpdateFilesetLabelAsync(filesetid, label, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        /// <summary>
        /// Copies the label of a fileset to another, for a fileset that replaces another.
        /// </summary>
        /// <param name="fromFilesetId">The fileset to copy from.</param>
        /// <param name="toFilesetId">The fileset to copy to.</param>
        /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that completes when the label is copied.</returns>
        public Task CopyFilesetLabelAsync(long fromFilesetId, long toFilesetId, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .CopyFilesetLabelAsync(fromFilesetId, toFilesetId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<KeyValuePair<DateTime, string>[]> GetFilesetLabelsAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetFilesetLabelsAsync(cancellationToken)
                    .ToArrayAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<IAsyncEnumerable<string>> GetMissingIndexFilesAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(() => m_database.GetMissingIndexFilesAsync(cancellationToken));
        }

        public Task UpdateChangeStatisticsAsync(BackupResults result, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .UpdateChangeStatisticsAsync(result, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(long Previous, long Changed, long Deleted)> CountChangedContentAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .CountChangedContentAsync(cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task VerifyConsistencyAsync(int blocksize, int blockhashSize, bool verifyfilelists, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .VerifyConsistencyAsync(blocksize, blockhashSize, verifyfilelists, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task RefreshQueryStatisticsAsync(CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .RefreshQueryStatisticsAsync(cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task RemoveRemoteVolumeAsync(string remoteFilename, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .RemoveRemoteVolumeAsync(remoteFilename, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<RemoteVolumeEntry> GetRemoteVolumeFromFilesetIDAsync(long filesetID, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetRemoteVolumeFromFilesetIDAsync(filesetID, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task CreateChangeJournalDataAsync(IEnumerable<USNJournalDataEntry> journalData, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .CreateChangeJournalDataAsync(journalData, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task MoveChangeJournalDataToPreviousFilesetAsync(long filesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .MoveChangeJournalDataToPreviousFilesetAsync(filesetid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task CreateSourceProviderStateAsync(string scope, string configHash, IReadOnlyDictionary<string, string> rows, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .CreateSourceProviderStateAsync(scope, configHash, rows, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<(long Count, long Size)> GetFileCountAndSizeBelowPathAsync(long filesetId, string folderPath, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .GetFileCountAndSizeBelowPathAsync(filesetId, folderPath, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task MoveSourceProviderStateToPreviousFilesetAsync(long filesetid, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .MoveSourceProviderStateToPreviousFilesetAsync(filesetid, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<bool> SetPreviousFilesetLabelAsync(long filesetid, string label, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .SetPreviousFilesetLabelAsync(filesetid, label, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<long> PruneSourceProviderStateAsync(int filesetsToKeep, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .PruneSourceProviderStateAsync(filesetsToKeep, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

        public Task<bool> IsBlocklistHashKnownAsync(string hash, CancellationToken cancellationToken)
        {
            return RunOnMainAsync(async () =>
                await m_database
                    .IsBlocklistHashKnownAsync(hash, cancellationToken)
                    .ConfigureAwait(false)
            );
        }

    }
}

