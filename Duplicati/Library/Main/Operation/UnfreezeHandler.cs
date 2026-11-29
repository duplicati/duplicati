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
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation
{
    /// <summary>
    /// Asks the destination to bring back the remote volumes a restore of the selected files reads,
    /// when they are in archive storage such as Amazon S3 Glacier or the Azure archive tier (#6228).
    /// Bringing them back can take hours, so the command returns once it has asked; running it again
    /// shows the progress, and the restore can be run once every volume is available.
    /// </summary>
    internal class UnfreezeHandler
    {
        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<UnfreezeHandler>();

        /// <summary>
        /// The options for the operation
        /// </summary>
        private readonly Options m_options;
        /// <summary>
        /// The results of the operation
        /// </summary>
        private readonly UnfreezeResults m_result;

        /// <summary>
        /// Creates a new handler
        /// </summary>
        /// <param name="options">The options for the operation</param>
        /// <param name="result">The results of the operation</param>
        public UnfreezeHandler(Options options, UnfreezeResults result)
        {
            m_options = options;
            m_result = result;
        }

        /// <summary>
        /// Asks for the remote volumes the restore of the selected files reads to be brought back
        /// </summary>
        /// <param name="backendUrl">The destination</param>
        /// <param name="paths">The paths to restore, as given to the restore command</param>
        /// <param name="filter">The filter to restore with</param>
        /// <returns>An awaitable task</returns>
        public async Task RunAsync(string backendUrl, string[]? paths, IFilter? filter)
        {
            var token = m_result.TaskControl.ProgressToken;
            var (fileCount, fileSize, volumes) = await ListRestoreVolumesHandler.GetRestoreVolumesAsync(m_options, paths, filter, token).ConfigureAwait(false);
            m_result.FileCount = fileCount;
            m_result.FileSize = fileSize;
            if (volumes.Count == 0)
                return;

            var created = await CreateBackendAsync(backendUrl, m_options, token).ConfigureAwait(false);
            using var backend = created.Backend;
            var archiveBackend = created.ArchiveBackend;
            var results = await AskForVolumesAsync(m_options, archiveBackend, volumes, token).ConfigureAwait(false);
            m_result.Volumes = results;

            // The volumes are not readable yet, so a restore run now fails; this is reported as a
            // warning, so a script can wait for the command to finish without one
            var waiting = results.Count(x => x.State != ArchiveRestoreState.Available);
            if (waiting > 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "VolumesNotAvailable", null, "{0} of {1} remote volumes cannot be read yet. Run the command again to see the progress, and run the restore once all of them are available.", waiting, results.Count);
        }

        /// <summary>
        /// For a restore with --unfreeze: asks for the remote volumes the restore reads to be brought
        /// back, and waits until all of them can be read. Bringing them back can take hours or days,
        /// so the states are checked again every --unfreeze-check-interval, with no limit.
        /// </summary>
        /// <param name="options">The options of the restore</param>
        /// <param name="backendUrl">The destination</param>
        /// <param name="paths">The paths to restore, as given to the restore command</param>
        /// <param name="filter">The filter to restore with</param>
        /// <param name="taskControl">The control of the restore, to abort or stop the wait</param>
        /// <returns>False if the restore was stopped while it waited, so nothing is to be restored</returns>
        internal static async Task<bool> UnfreezeAndWaitAsync(Options options, string backendUrl, string[]? paths, IFilter? filter, Common.ITaskControl taskControl)
        {
            var token = taskControl.ProgressToken;
            var (_, _, volumes) = await ListRestoreVolumesHandler.GetRestoreVolumesAsync(options, paths, filter, token).ConfigureAwait(false);
            if (volumes.Count == 0)
                return true;

            var created = await CreateBackendAsync(backendUrl, options, token).ConfigureAwait(false);
            using var backend = created.Backend;
            var archiveBackend = created.ArchiveBackend;
            var results = await AskForVolumesAsync(options, archiveBackend, volumes, token).ConfigureAwait(false);

            // A dry run asks for nothing, so there is nothing to wait for
            if (options.Dryrun)
                return true;

            var waiting = results.Where(x => x.State != ArchiveRestoreState.Available).Select(x => x.Name).ToList();
            using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(token, taskControl.StopToken);
            while (waiting.Count > 0)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "WaitingForUnfreeze", "{0} of {1} remote volumes are being brought back from archive storage, checking again in {2}", waiting.Count, results.Count, options.UnfreezeCheckInterval);
                try
                {
                    await Task.Delay(options.UnfreezeCheckInterval, waitToken.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "UnfreezeWaitStopped", null, "The restore was stopped while {0} of {1} remote volumes were being brought back from archive storage, so nothing was restored. They keep being brought back, and the restore can be run again.", waiting.Count, results.Count);
                    return false;
                }

                var stillWaiting = new List<string>(waiting.Count);
                foreach (var name in waiting)
                {
                    token.ThrowIfCancellationRequested();
                    var state = await archiveBackend.GetArchiveRestoreStateAsync(name, token).ConfigureAwait(false);

                    // Archived again: the request was lost, or the copy expired before the restore started
                    if (state == ArchiveRestoreState.Archived)
                    {
                        await archiveBackend.RequestArchiveRestoreAsync(name, token).ConfigureAwait(false);
                        Logging.Log.WriteInformationMessage(LOGTAG, "UnfreezeVolumeAgain", "{0} was in archive storage again, asked for it to be brought back again", name);
                        state = ArchiveRestoreState.RestoreInProgress;
                    }

                    if (state != ArchiveRestoreState.Available)
                        stillWaiting.Add(name);
                }
                waiting = stillWaiting;
            }

            Logging.Log.WriteInformationMessage(LOGTAG, "UnfreezeComplete", "All {0} remote volumes the restore reads can be read", results.Count);
            return true;
        }

        /// <summary>
        /// Creates the backend for the destination, which must be able to bring files back from archive storage
        /// </summary>
        /// <param name="backendUrl">The destination</param>
        /// <param name="options">The options</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>The backend, to dispose, and its archive capability</returns>
        private static async Task<(IBackend Backend, IArchiveRestoreEnabledBackend ArchiveBackend)> CreateBackendAsync(string backendUrl, Options options, CancellationToken token)
        {
            var backend = DynamicLoader.BackendLoader.GetBackend(backendUrl, options.RawOptions)
                ?? throw new UserInformationException(string.Format("Backend not supported: {0}", Library.Utility.Utility.GetUrlWithoutCredentials(backendUrl)), "BackendNotSupported");

            try
            {
                if (await backend.GetCapabilityAsync<IArchiveRestoreEnabledBackend>(token).ConfigureAwait(false) is not { } archiveBackend)
                    throw new UserInformationException("This destination cannot be asked to bring files back from archive storage. Use the list-restore-volumes command to list the files a restore reads, and bring them back with the tools of the storage provider.", "ArchiveRestoreNotSupported");

                return (backend, archiveBackend);
            }
            catch
            {
                backend.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Gets the state of each volume, and asks for the archived ones to be brought back
        /// </summary>
        /// <param name="options">The options, with the dry run setting</param>
        /// <param name="archiveBackend">The destination</param>
        /// <param name="volumes">The volumes the restore reads</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>The state of each volume after asking</returns>
        private static async Task<List<IUnfreezeVolume>> AskForVolumesAsync(Options options, IArchiveRestoreEnabledBackend archiveBackend, IEnumerable<IListRestoreVolume> volumes, CancellationToken token)
        {
            var results = new List<IUnfreezeVolume>();
            foreach (var volume in volumes)
            {
                token.ThrowIfCancellationRequested();

                var state = await archiveBackend.GetArchiveRestoreStateAsync(volume.Name, token).ConfigureAwait(false);
                var requested = false;
                if (state == ArchiveRestoreState.Archived)
                {
                    if (options.Dryrun)
                    {
                        Logging.Log.WriteDryrunMessage(LOGTAG, "WouldUnfreezeVolume", "Would ask for {0} to be brought back from archive storage", volume.Name);
                    }
                    else
                    {
                        await archiveBackend.RequestArchiveRestoreAsync(volume.Name, token).ConfigureAwait(false);
                        Logging.Log.WriteInformationMessage(LOGTAG, "UnfreezeVolume", "Asked for {0} to be brought back from archive storage", volume.Name);
                        requested = true;
                        state = ArchiveRestoreState.RestoreInProgress;
                    }
                }

                results.Add(new UnfreezeVolume(volume.Name, volume.Size, state, requested));
            }

            return results;
        }
    }
}
