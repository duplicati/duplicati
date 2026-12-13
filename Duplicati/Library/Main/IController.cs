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
using System.Threading.Tasks;
using Duplicati.Library.Utility;
using Duplicati.Library.Interface;
using Duplicati.StreamUtil;

#nullable enable

namespace Duplicati.Library.Main;

/// <summary>
/// Interface for the controller
/// </summary>
public interface IController : IDisposable
{
    /// <summary>
    /// Gets or sets the callback for when an operation is started
    /// </summary>
    Action<IBasicResults>? OnOperationStarted { get; set; }

    /// <summary>
    /// Gets or sets the callback for when an operation is completed
    /// </summary>
    Action<IBasicResults, Exception?>? OnOperationCompleted { get; set; }

    /// <summary>
    /// Sets the time of the last compact operation
    /// </summary>
    /// <param name="lastCompact">The time of the last compact operation</param>
    Task SetLastCompactAsync(DateTime lastCompact);

    /// <summary>
    /// Sets the time of the last vacuum operation
    /// </summary>
    /// <param name="lastVacuum">The time of the last vacuum operation</param>
    Task SetLastVacuumAsync(DateTime lastVacuum);

    /// <summary>
    /// Sets the time of the last restore test, used to decide whether a backup runs a restore test
    /// </summary>
    /// <param name="lastRestoreTest">The time of the last restore test</param>
    Task SetLastRestoreTestAsync(DateTime lastRestoreTest);

    /// <summary>
    /// Aborts the current operation
    /// </summary>
    Task AbortAsync();

    /// <summary>
    /// Performs a backup operation
    /// </summary>
    /// <param name="inputsources">The sources to back up</param>
    /// <param name="filter">An optional filter to apply</param>
    /// <returns>The backup results</returns>
    Task<IBackupResults> BackupAsync(string[] inputsources, IFilter? filter = null);

    /// <summary>
    /// Performs a compact operation
    /// </summary>
    /// <returns>The compact results</returns>
    Task<ICompactResults> CompactAsync();

    /// <summary>
    /// Creates a log database at the specified path
    /// </summary>
    /// <param name="targetpath">The target path for the log database</param>
    /// <returns>The results of the log database creation</returns>
    Task<ICreateLogDatabaseResults> CreateLogDatabaseAsync(string targetpath);

    /// <summary>
    /// Deletes the backup data
    /// </summary>
    /// <returns>The delete results</returns>
    Task<IDeleteResults> DeleteAsync();

    /// <summary>
    /// Deletes all remote files
    /// </summary>
    /// <returns>The results, with the files that could not be deleted as the files</returns>
    Task<IListRemoteResults> DeleteAllRemoteFilesAsync();

    /// <summary>
    /// Lists the backup contents
    /// </summary>
    /// <returns>The list results</returns>
    Task<IListResults> ListAsync();

    /// <summary>
    /// Lists the backup contents filtered by a filter string
    /// </summary>
    /// <param name="filterstring">The filter string</param>
    /// <returns>The list results</returns>
    Task<IListResults> ListAsync(string? filterstring);

    /// <summary>
    /// Lists the backup contents filtered by multiple filter strings and a filter
    /// </summary>
    /// <param name="filterstrings">The filter strings</param>
    /// <param name="filter">The filter to apply</param>
    /// <returns>The list results</returns>
    Task<IListResults> ListAsync(IEnumerable<string>? filterstrings, IFilter? filter);

    /// <summary>
    /// Lists the files affected by the specified arguments
    /// </summary>
    /// <param name="args">The arguments to check</param>
    /// <param name="callback">An optional callback for progress updates</param>
    /// <returns>The list of affected results</returns>
    Task<IListAffectedResults> ListAffectedAsync(List<string>? args, Action<IListAffectedResults>? callback = null);

    /// <summary>
    /// Lists the remote volumes a restore of the selected files reads, from the local database
    /// </summary>
    /// <param name="paths">The paths to restore</param>
    /// <param name="filter">The filter to restore with</param>
    /// <returns>The remote volumes the restore reads</returns>
    Task<IListRestoreVolumesResults> ListRestoreVolumesAsync(string[]? paths, IFilter? filter = null);

    /// <summary>
    /// Asks the destination to bring back the remote volumes a restore of the selected files reads,
    /// when they are in archive storage
    /// </summary>
    /// <param name="paths">The paths to restore</param>
    /// <param name="filter">The filter to restore with</param>
    /// <returns>The remote volumes the restore reads, and whether they can be read</returns>
    Task<IUnfreezeResults> UnfreezeAsync(string[]? paths, IFilter? filter = null);

    /// <summary>
    /// Lists broken files in the backup
    /// </summary>
    /// <param name="filter">The filter to apply</param>
    /// <param name="callbackhandler">An optional callback handler for progress updates</param>
    /// <returns>The list of broken files results</returns>
    Task<IListBrokenFilesResults> ListBrokenFilesAsync(IFilter? filter, Func<long, DateTime, long, string, long, bool>? callbackhandler = null);

    /// <summary>
    /// Lists the changes between two versions
    /// </summary>
    /// <param name="baseVersion">The base version</param>
    /// <param name="targetVersion">The target version</param>
    /// <param name="filterstrings">Optional filter strings</param>
    /// <param name="filter">Optional filter to apply</param>
    /// <param name="callback">Optional callback for progress updates</param>
    /// <returns>The list changes results</returns>
    Task<IListChangesResults> ListChangesAsync(string? baseVersion, string? targetVersion, IEnumerable<string>? filterstrings = null, IFilter? filter = null, Action<IListChangesResults, IEnumerable<Tuple<ListChangesChangeType, ListChangesElementType, string>>>? callback = null);

    /// <summary>
    /// Lists the changes between a version and the current content of the source
    /// </summary>
    /// <param name="inputsources">The source paths, as given to the backup</param>
    /// <param name="filter">The filter to apply, or null</param>
    /// <param name="callback">A callback for the results, or null</param>
    /// <returns>The list changes results, where the source has the version index -1</returns>
    Task<IListChangesResults> CompareSourceAsync(string[] inputsources, IFilter? filter, Action<IListChangesResults, IEnumerable<Tuple<ListChangesChangeType, ListChangesElementType, string>>>? callback);

    /// <summary>
    /// Lists control files in the backup
    /// </summary>
    /// <param name="filterstrings">The filter strings</param>
    /// <param name="filter">The filter to apply</param>
    /// <returns>The list results</returns>
    Task<IListResults> ListControlFilesAsync(IEnumerable<string>? filterstrings, IFilter? filter);

    /// <summary>
    /// Lists all filesets in the backup
    /// </summary>
    /// <returns>The fileset results</returns>
    Task<IListFilesetResults> ListFilesetsAsync();

    /// <summary>
    /// Lists file versions for the specified files
    /// </summary>
    /// <param name="files">The files to list versions for</param>
    /// <param name="offset">The offset to start listing from</param>
    /// <param name="limit">The maximum number of results to return</param>
    /// <returns>The file versions results</returns>
    Task<IListFileVersionsResults> ListFileVersionsAsync(string[]? files, long offset, long limit);

    /// <summary>
    /// Lists the contents of folders in the backup
    /// </summary>
    /// <param name="folders">The folders to list</param>
    /// <param name="offset">The offset to start listing from</param>
    /// <param name="limit">The maximum number of entries to list</param>
    /// <param name="extendedData">Whether to include extended data</param>
    /// <param name="pageRoots">Whether a listing without a folder applies the offset and limit to the roots as well; without it, all the roots are returned</param>
    /// <returns>The folder contents results</returns>
    Task<IListFolderResults> ListFolderAsync(string[]? folders, long offset, long limit, bool extendedData, bool pageRoots = false);

    /// <summary>
    /// Lists remote files in the backend
    /// </summary>
    /// <returns>The list of remote results</returns>
    Task<IListRemoteResults> ListRemoteAsync();

    /// <summary>
    /// Purges broken files from the backup
    /// </summary>
    /// <param name="filter">The filter to apply</param>
    /// <returns>The purge broken files results</returns>
    Task<IPurgeBrokenFilesResults> PurgeBrokenFilesAsync(IFilter? filter);

    /// <summary>
    /// Purges files from the backup
    /// </summary>
    /// <param name="paths">The paths to purge, or <c>null</c> to purge what the filter selects</param>
    /// <param name="filter">The filter to apply inside the paths; an entry it leaves out is not purged</param>
    /// <returns>The purge files results</returns>
    Task<IPurgeFilesResults> PurgeFilesAsync(string[]? paths, IFilter? filter);

    /// <summary>
    /// Reads lock information
    /// </summary>
    /// <returns>The lock information results</returns>
    Task<IReadLockInfoResults> ReadLockInfoAsync();

    /// <summary>
    /// Repairs the backup
    /// </summary>
    /// <param name="filter">An optional filter to apply</param>
    /// <returns>The repair results</returns>
    Task<IRepairResults> RepairAsync(IFilter? filter = null);

    /// <summary>
    /// Restores files from the backup
    /// </summary>
    /// <param name="paths">The paths to restore</param>
    /// <param name="filter">An optional filter that is applied to the entries matching the paths</param>
    /// <returns>The restore results</returns>
    Task<IRestoreResults> RestoreAsync(string[]? paths, IFilter? filter = null);

    /// <summary>
    /// Restores control files from the backup
    /// </summary>
    /// <param name="files">The control files to restore</param>
    /// <param name="filter">An optional filter to apply</param>
    /// <returns>The restore control files results</returns>
    Task<IRestoreControlFilesResults> RestoreControlFilesAsync(IEnumerable<string>? files = null, IFilter? filter = null);



    /// <summary>
    /// Searches for entries in the backup
    /// </summary>
    /// <param name="pathprefixes">The path prefixes to search in</param>
    /// <param name="filter">The filter to apply</param>
    /// <param name="offset">The offset to start searching from</param>
    /// <param name="limit">The maximum number of results to return</param>
    /// <param name="returnExtendedData">Whether to include extended data</param>
    /// <param name="searchMetadata">Whether to also search in metadata JSON</param>
    /// <returns>The search results</returns>
    Task<ISearchFilesResults> SearchEntriesAsync(string[]? pathprefixes, IFilter? filter, bool caseSensitive, long offset, long limit, bool returnExtendedData, bool searchMetadata);

    /// <summary>
    /// Sends an email notification
    /// </summary>
    /// <returns>The send mail results</returns>
    Task<ISendMailResults> SendMailAsync();

    /// <summary>
    /// Sets the locks on the backup
    /// </summary>
    /// <returns>The set lock results</returns>
    Task<ISetLockResults> SetLocksAsync();

    /// <summary>
    /// Updates the label of a backup version.
    /// The version is selected with the --version option and the label
    /// with the --version-name option; an empty label clears the label.
    /// </summary>
    /// <returns>The set version label results</returns>
    Task<ISetVersionLabelResults> SetVersionLabelAsync();

    /// <summary>
    /// Lists the source paths the backup of a version failed on.
    /// The version is selected with the --version option, the newest by default.
    /// </summary>
    /// <returns>The list failed paths results</returns>
    Task<IListFailedPathsResults> ListFailedPathsAsync();

    /// <summary>
    /// Sets the secret provider to use for all operations
    /// </summary>
    /// <param name="secretProvider">The secret provider to use</param>
    Task SetSecretProviderAsync(ISecretProvider? secretProvider);

    /// <summary>
    /// Sets the provider that supplies a backup with the list of paths that changed
    /// since the previous backup, or <c>null</c> to scan everything
    /// </summary>
    /// <param name="changeListProvider">The change list provider to use</param>
    Task SetChangeListProviderAsync(IChangeListProvider? changeListProvider);

    /// <summary>
    /// Sets the throttle speeds for uploads and downloads
    /// </summary>
    /// <param name="maxUploadPrSecond">Maximum upload speed in bytes per second</param>
    /// <param name="maxDownloadPrSecond">Maximum download speed in bytes per second</param>
    Task SetThrottleSpeedsAsync(long maxUploadPrSecond, long maxDownloadPrSecond);

    /// <summary>
    /// Limits the transfers with the given limits as well as the controller's own, so that the
    /// controllers that get the same limits share them, instead of each having all of it
    /// </summary>
    /// <param name="upload">The shared upload limit</param>
    /// <param name="download">The shared download limit</param>
    /// <returns>False if the controller cannot share them, as a controller in another process</returns>
    bool ShareThrottle(ThrottleManager upload, ThrottleManager download);

    /// <summary>
    /// Stops the current operation
    /// </summary>
    Task StopAsync();

    /// <summary>
    /// Pauses the current operation
    /// </summary>
    /// <param name="alsoTransfers">Whether to also pause transfers</param>
    Task PauseAsync(bool alsoTransfers);

    /// <summary>
    /// Resumes a paused operation
    /// </summary>
    Task ResumeAsync();

    /// <summary>
    /// Appends a message sink to the controller
    /// </summary>
    /// <param name="sink">The message sink to append</param>
    Task AppendSinkAsync(IMessageSink sink);

    /// <summary>
    /// Gets system information
    /// </summary>
    /// <returns>The system information results</returns>
    Task<ISystemInfoResults> SystemInfoAsync();

    /// <summary>
    /// Tests the backup by verifying data integrity
    /// </summary>
    /// <param name="samples">The number of samples to test</param>
    /// <returns>The test results</returns>
    Task<ITestResults> TestAsync(long samples = 1);

    /// <summary>
    /// Tests that the backup can be restored by restoring a sample of files
    /// from the remote destination into a scratch folder and verifying them
    /// </summary>
    /// <param name="filter">An optional filter limiting the files that can be selected</param>
    /// <returns>The restore test results</returns>
    Task<IRestoreTestResults> RestoreTestAsync(IFilter? filter = null);

    /// <summary>
    /// Tests the filter against the backup
    /// </summary>
    /// <param name="paths">The paths to test</param>
    /// <param name="filter">An optional filter to apply</param>
    /// <returns>The test filter results</returns>
    Task<ITestFilterResults> TestFilterAsync(string[] paths, IFilter? filter = null);

    /// <summary>
    /// Updates the database with version information
    /// </summary>
    /// <param name="filter">An optional filter to apply</param>
    /// <returns>The recreate database results</returns>
    Task<IRecreateDatabaseResults> UpdateDatabaseWithVersionsAsync(IFilter? filter = null);

    /// <summary>
    /// Performs a vacuum operation on the database
    /// </summary>
    /// <returns>The vacuum results</returns>
    Task<IVacuumResults> VacuumAsync();

    /// <summary>
    /// Performs a sync operation on the source path
    /// </summary>
    /// <param name="sourcePaths">The source paths to sync</param>
    /// <param name="filter">The filter to apply</param>
    /// <returns>The sync results</returns>
    Task<ISyncResults> SyncAsync(string[] sourcePaths, IFilter? filter = null);

    /// <summary>
    /// Lists the versions a sync job has on its destination: one per snapshot folder,
    /// newest first, or a single version for a mirror
    /// </summary>
    /// <returns>The versions, in the shape of a backup's filesets</returns>
    Task<IListFilesetResults> ListSyncVersionsAsync();

    /// <summary>
    /// Lists a folder of a sync job's version, selected by the <c>time</c> or <c>version</c>
    /// option, with the paths of the original sources
    /// </summary>
    /// <param name="sourcePaths">The source folders of the sync job</param>
    /// <param name="folders">The folder to list, or none for the source folders</param>
    /// <param name="offset">The number of entries to skip</param>
    /// <param name="limit">The maximum number of entries to return</param>
    /// <returns>The folder contents</returns>
    Task<IListFolderResults> ListSyncFolderAsync(string[] sourcePaths, string[]? folders, long offset, long limit);

    /// <summary>
    /// Restores files and folders from a sync job's version, selected by the <c>time</c>
    /// or <c>version</c> option, to their original location or the <c>restore-path</c> folder
    /// </summary>
    /// <param name="sourcePaths">The source folders of the sync job</param>
    /// <param name="paths">The files and folders to restore; a folder ends with a separator, optionally followed by <c>*</c></param>
    /// <param name="filter">The filter that is applied to the selected files and folders, if any</param>
    /// <returns>The restore results</returns>
    Task<IRestoreResults> SyncRestoreAsync(string[] sourcePaths, string[]? paths, IFilter? filter);
}
