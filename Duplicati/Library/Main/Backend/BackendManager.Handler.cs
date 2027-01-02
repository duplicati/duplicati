using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Backend;

partial class BackendManager
{
    /// <summary>
    /// Wrapper class for making a backend disposable and reclaimable.
    /// Backends are pooled by the URL they were created for, so that a backend
    /// bound to a sub-folder URL is only reused for operations targeting that
    /// same sub-folder (see <see cref="Handler.CreateBackend"/>).
    /// </summary>
    private sealed class ReclaimableBackend : IDisposable
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<ReclaimableBackend>();

        /// <summary>
        /// The backend being wrapped
        /// </summary>
        public IBackend Backend { get; }
        /// <summary>
        /// The URL the backend was created for; used as the pool key so the
        /// backend is returned to the queue for the same URL.
        /// </summary>
        private readonly string backendUrl;
        /// <summary>
        /// The URL-keyed pool where the backend should be returned to
        /// </summary>
        private readonly ConcurrentDictionary<string, ConcurrentQueue<IBackend>> pool;
        /// <summary>
        /// Whether the backend should be reused
        /// </summary>
        private bool reuse;
        /// <summary>
        /// Whether the backend wrapper has been disposed
        /// </summary>
        private bool disposed;

        /// <summary>
        /// Creates a new instance of the <see cref="ReclaimableBackend"/> class
        /// </summary>
        /// <param name="backend">The backend to wrap</param>
        /// <param name="backendUrl">The URL the backend was created for</param>
        /// <param name="pool">The URL-keyed pool where the backend should be returned to</param>
        /// <param name="reuse">Whether the backend should be reused or disposed</param>
        public ReclaimableBackend(IBackend backend, string backendUrl, ConcurrentDictionary<string, ConcurrentQueue<IBackend>> pool, bool reuse)
        {
            Backend = backend;
            this.backendUrl = backendUrl;
            this.pool = pool;
            this.reuse = reuse;
        }

        /// <summary>
        /// Prevents the backend from being reclaimed
        /// </summary>
        public void PreventReuse()
        {
            reuse = false;
        }

        /// <summary>
        /// Disposes the backend wrapper
        /// </summary>
        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;

            if (reuse)
            {
                // Return the backend to the pool queue for the URL it was created for.
                if (!pool.TryGetValue(backendUrl, out var queue))
                {
                    queue = new ConcurrentQueue<IBackend>();
                    queue = pool.GetOrAdd(backendUrl, queue);
                }
                queue.Enqueue(Backend);
            }
            else
                try { Backend.Dispose(); }
                catch (Exception ex) { Logging.Log.WriteWarningMessage(LOGTAG, "BackendDisposeError", ex, "Failed to dispose backend instance: {0}", ex.Message); }
        }
    }

    /// <summary>
    /// The handler for processing backend operations
    /// </summary>
    private class Handler : IDisposable
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<Handler>();

        /// <summary>
        /// The list of active downloads
        /// </summary>
        private readonly List<Task> activeDownloads = [];
        /// <summary>
        /// The list of active uploads
        /// </summary>
        private readonly List<Task> activeUploads = [];
        /// <summary>
        /// The pool of backends currently created, keyed by the URL each backend was
        /// created for. The base URL is the default key; backends bound to a sub-folder
        /// URL (for non-folder-enabled backends, see
        /// <see cref="BackendManager.ApplyPathTranslation"/>) are keyed by that
        /// sub-folder URL so they are only reused for operations targeting the same
        /// sub-folder.
        /// </summary>
        private readonly ConcurrentDictionary<string, ConcurrentQueue<IBackend>> backendPool = new();
        /// <summary>
        /// The URL of the backend
        /// </summary>
        private readonly string backendUrl;
        /// <summary>
        /// The context for the handler
        /// </summary>
        private readonly ExecuteContext context;
        /// <summary>
        /// The maximum number of parallel downloads
        /// </summary>
        private readonly int maxParallelDownloads;
        /// <summary>
        /// The maximum number of parallel uploads
        /// </summary>
        private readonly int maxParallelUploads;
        /// <summary>
        /// The maximum number of retries
        /// </summary>
        private readonly int maxRetries;
        /// <summary>
        /// The delay between retries
        /// </summary>
        private readonly TimeSpan retryDelay;
        /// <summary>
        /// Whether to retry with exponential backoff
        /// </summary>
        private readonly bool retryWithExponentialBackoff;
        /// <summary>
        /// Whether to allow backend reuse
        /// </summary>
        private readonly bool allowBackendReuse;
        /// <summary>
        /// Whether any files have been uploaded
        /// </summary>
        private bool anyUploaded;
        /// <summary>
        /// Whether any files have been downloaded
        /// </summary>
        private bool anyDownloaded;
        /// <summary>
        /// Whether a listing has found files, which shows the folder was there
        /// </summary>
        private bool anyListed;

        /// <summary>
        /// Creates and runs with an instance of the <see cref="Handler"/> class
        /// </summary>
        /// <param name="requestChannel">The channel for pending operations</param>
        /// <param name="backendUrl">The URL of the backend</param>
        /// <param name="context">The execution context</param>
        /// <returns>An awaitable task</returns>
        public static Task RunHandlerAsync(IReadChannel<PendingOperationBase> requestChannel, string backendUrl, ExecuteContext context)
            => AutomationExtensions.RunTask(new { requestChannel },
                async self =>
                {
                    using var handler = new Handler(backendUrl, context);
                    await handler.RunAsync(self.requestChannel);
                });

        /// <summary>
        /// Creates a new instance of the <see cref="Handler"/> class
        /// </summary>
        /// <param name="backendUrl">The URL of the backend</param>
        /// <param name="context">The execution context</param>
        private Handler(string backendUrl, ExecuteContext context)
        {
            this.backendUrl = backendUrl;
            this.context = context;

            // TODO Currently, only the restore process uses parallel downloads. If others need it as well, maybe use another option.
            maxParallelDownloads = Math.Max(1, context.Options.RestoreVolumeDownloaders);
            maxParallelUploads = GetMaxParallelUploads(context.Options.GetAsynchronousConcurrentUploadLimit(backendUrl));
            maxRetries = context.Options.NumberOfRetries;
            retryDelay = context.Options.RetryDelay;
            retryWithExponentialBackoff = context.Options.RetryWithExponentialBackoff;
            allowBackendReuse = !context.Options.NoConnectionReuse;

        }

        /// <summary>
        /// Creates a new backend instance or reuses an existing one. The backend is
        /// created for (and pooled by) the URL the operation targets: the base backend
        /// URL by default, or the operation's <see cref="PendingOperationBase.BackendUrlOverride"/>
        /// when set (used to point non-folder backends at a sub-folder).
        /// </summary>
        /// <param name="op">The operation the backend is created for, used to resolve the target URL.</param>
        /// <returns>The backend instance</returns>
        private ReclaimableBackend CreateBackend(PendingOperationBase op)
        {
            var url = op.BackendUrlOverride ?? backendUrl;

            // Reuse a pooled backend for this URL if one is available; otherwise create one.
            var queue = backendPool.GetOrAdd(url, _ => new ConcurrentQueue<IBackend>());
            queue.TryDequeue(out var backend);
            if (backend == null)
                backend = DynamicLoader.BackendLoader.GetBackend(url, context.Options.RawOptions)
                    ?? throw new UserInformationException(string.Format("Backend not supported: {0}", Library.Utility.Utility.GetUrlWithoutCredentials(url)), "BackendNotSupported");

            return new ReclaimableBackend(
                backend,
                url,
                backendPool,
                allowBackendReuse
            );
        }

        /// <summary>
        /// Reclaims completed tasks
        /// </summary>
        /// <param name="tasks">The list of tasks to reclaim</param>
        /// <returns>An awaitable task</returns>
        private static async Task ReclaimCompletedTasksAsync(List<Task> tasks)
        {
            for (int i = tasks.Count - 1; i >= 0; i--)
            {
                if (tasks[i].IsCompleted)
                {
                    var t = tasks[i];
                    tasks.RemoveAt(i);
                    // Make sure the task is awaited so we capture any exceptions
                    await t.ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Reclaims completed tasks from uploads and downloads
        /// </summary>
        /// <returns>An awaitable task</returns>
        private async Task ReclaimCompletedTasksAsync()
        {
            await ReclaimCompletedTasksAsync(activeUploads);
            await ReclaimCompletedTasksAsync(activeDownloads);
        }

        /// <summary>
        /// Gets the number of uploads allowed at once; zero means no limit, as the option's help says
        /// </summary>
        /// <param name="limit">The configured upload limit</param>
        /// <returns>The number of uploads allowed at once</returns>
        private static int GetMaxParallelUploads(int limit)
            => limit == 0 ? int.MaxValue : Math.Max(1, limit);

        /// <summary>
        /// Ensures that there are at most N - 1 active tasks
        /// </summary>
        /// <param name="n">The maximum number of active tasks</param>
        /// <param name="tasks">The list of active tasks</param>
        /// <returns>An awaitable task</returns>
        private static async Task EnsureAtMostNActiveTasksAsync(int n, List<Task> tasks)
        {
            while (tasks.Count >= n)
            {
                await Task.WhenAny(tasks).ConfigureAwait(false);
                await ReclaimCompletedTasksAsync(tasks).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Ensures that there are at most N - 1 active tasks
        /// </summary>
        /// <param name="uploads">The number of active uploads</param>
        /// <param name="downloads">The number of active downloads</param>
        /// <returns>An awaitable task</returns>        
        private async Task EnsureAtMostNActiveTasksAsync(int uploads, int downloads)
        {
            context.ProgressHandler?.SetIsBlocking(true);
            await EnsureAtMostNActiveTasksAsync(uploads, activeUploads).ConfigureAwait(false);
            await EnsureAtMostNActiveTasksAsync(downloads, activeDownloads).ConfigureAwait(false);
            context.ProgressHandler?.SetIsBlocking(false);
        }

        /// <summary>
        /// Runs the handler
        /// </summary>
        /// <param name="requestChannel">The channel for pending operations</param>
        /// <returns>An awaitable task</returns>
        private async Task RunAsync(IReadChannel<PendingOperationBase> requestChannel)
        {
            using var tcs = new CancellationTokenSource();
            try
            {
                while (true)
                {
                    // Get next operation
                    var op = await requestChannel.ReadAsync().ConfigureAwait(false);

                    try
                    {
                        // Clean up completed uploads, if any
                        await ReclaimCompletedTasksAsync().ConfigureAwait(false);

                        // Allow PUT operations to be queued, if requested
                        if (op is PutOperation putOp && !putOp.WaitForComplete)
                        {
                            // Wait for any active downloads to complete before starting an upload
                            await EnsureAtMostNActiveTasksAsync(maxParallelUploads, 1).ConfigureAwait(false);

                            // Operation is accepted into queue, so we can signal completion
                            putOp.SetComplete(true);
                            activeUploads.Add(ExecuteWithRetryAsync(putOp, tcs.Token));
                        }
                        else if (op is GetOperation getOp)
                        {
                            // Wait for any active uploads to complete before starting a download
                            await EnsureAtMostNActiveTasksAsync(1, maxParallelDownloads).ConfigureAwait(false);

                            // Operation is accepted into queue, so we can signal completion
                            activeDownloads.Add(ExecuteWithRetryAsync(getOp, tcs.Token));
                        }
                        else
                        {
                            // Wait for all of the active uploads and downloads to complete
                            await EnsureAtMostNActiveTasksAsync(1, 1).ConfigureAwait(false);

                            // Execute the operation
                            await ExecuteWithRetryAsync(op, tcs.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerHandlerFailure", ex, "Error in handler: {0}", ex.Message);
                        // If we fail, the task may "hang", so we ensure it is completed here
                        op.SetFailed(ex);
                        throw;
                    }
                }
            }
            finally
            {
                // Terminate any active uploads and downloads. Exceptions thrown by the downloads should be captured by the callers.
                await tcs.CancelAsync();

                await WaitForPendingItemsAsync("upload", activeUploads).ConfigureAwait(false);
                await WaitForPendingItemsAsync("download", activeDownloads).ConfigureAwait(false);

                // Dispose of any remaining backends across all pooled URLs.
                DrainBackendPool();
            }
        }

        /// <summary>
        /// Disposes every backend currently held in the URL-keyed pool, across all URLs.
        /// </summary>
        private void DrainBackendPool()
        {
            foreach (var queue in backendPool.Values)
                while (queue.TryDequeue(out var backend))
                    try { backend.Dispose(); }
                    catch (Exception ex) { Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", ex, "Failed to dispose backend instance: {0}", ex.Message); }
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="description"></param>
        /// <param name="tasks"></param>
        /// <returns></returns>
        private static async Task WaitForPendingItemsAsync(string description, List<Task> tasks)
        {
            // If we have tasks that have completed successfully, remove them from the list
            // as they should not trigger any warnings
            for (var i = tasks.Count - 1; i >= 0; i--)
                if (tasks[i].IsCompletedSuccessfully)
                    tasks.RemoveAt(i);

            if (tasks.Count > 0)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeWhileActive", null, "Terminating {0} active {1}s", tasks.Count, description);

                // Wait for all active tasks to complete
                await Task.WhenAny(Task.Delay(1000), Task.WhenAll(tasks)).ConfigureAwait(false);
                for (int i = tasks.Count - 1; i >= 0; i--)
                {
                    var t = tasks[i];
                    if (t.IsCompleted)
                    {
                        tasks.RemoveAt(i);
                        if (t.IsCanceled)
                            Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", t.Exception, "Error in active {0}: Cancelled", description);
                        else if (t.IsFaulted)
                            Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", t.Exception, "Error in active {0}: {1}", description, t.Exception?.Message ?? "null");
                        else
                            Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", null, "{0} was active during termination, but completed successfully", description);
                    }
                    else
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", null, "{0} was active during termination, but had state: {1}", description, t.Status);
                    }

                    if (tasks.Count > 0)
                        Logging.Log.WriteWarningMessage(LOGTAG, "BackendManagerDisposeError", null, "Terminating, but {0} active {1}(s) are still active", tasks.Count, description);
                }
            }
        }

        /// <summary>
        /// Tries to create a folder, handling errors. The folder is created at the
        /// URL the operation targets (its <see cref="PendingOperationBase.BackendUrlOverride"/>,
        /// or the base backend URL), so that auto-creating folders works for non-folder
        /// backends pointed at a sub-folder too.
        /// </summary>
        /// <param name="op">The operation whose target folder should be created.</param>
        /// <returns><c>true</c> if the folder was created, <c>false</c> otherwise</returns>
        private async Task<bool> TryCreateFolderAsync(PendingOperationBase op)
        {
            using var backend = CreateBackend(op);
            try
            {
                // If we successfully create the folder, we can re-use the connection
                await backend.Backend.CreateFolderAsync(context.TaskReader.TransferToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                // Failure should not reuse the backend
                backend.PreventReuse();
                Logging.Log.WriteWarningMessage(LOGTAG, "FolderCreateError", ex, "Failed to create folder: {0}", ex.Message);
            }

            return false;
        }

        /// <summary>
        /// Executes an operation with retries and error handling
        /// </summary>
        /// <param name="op">The operation to execute</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task ExecuteWithRetryAsync(PendingOperationBase op, CancellationToken cancellationToken)
        {
            // Once in this method, we MUST set the op result,
            // or the program will hang waiting for the operation to complete

            int retries = 0;
            Exception? lastException = null;

            // The size and hash of the content of an earlier download that failed verification
            string? previousFailedVerification = null;

            do
            {
                try
                {
                    // Happy case is execute and return
                    await ExecuteAsync(op, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    retries++;
                    lastException = ex;
                    Logging.Log.WriteRetryMessage(LOGTAG, $"Retry{op.Operation}", ex, "Operation {0} with file {1} attempt {2} of {3} failed with message: {4}", op.Operation, op.RemoteFilename, retries, maxRetries, ex.Message);

                    // If we are cancelled, stop retrying
                    if (op.CancelToken.IsCancellationRequested || context.TaskReader.ProgressToken.IsCancellationRequested || context.TaskReader.TransferToken.IsCancellationRequested)
                    {
                        op.SetCancelled();
                        return;
                    }

                    // Object locking or hard links being unavailable is a permanent condition, so retrying cannot help
                    // A file that is refused for not being encrypted is refused by its name, which stays the same
                    // A link whose source file is gone will not appear by waiting; the caller uploads the file instead
                    // A file that has the name of a folder stays there until it is deleted
                    // A folder that was never open to us will not open by waiting either
                    if (Library.Utility.ExceptionExtensions.FlattenException(ex).Any(x => x is ObjectLockNotSupportedException or HardLinkNotSupportedException or FolderIsAFileException or GetOperation.UnencryptedRemoteFileException
                        || (op is CreateHardLinkOperation && x is FileMissingException or System.IO.FileNotFoundException)
                        || (x is FolderAccessDeniedException && !(anyDownloaded || anyUploaded || anyListed))))
                    {
                        context.Statwriter.SendEvent(op.Operation, BackendEventType.Failed, op.RemoteFilename, op.Size);
                        break;
                    }

                    // A download that fails verification can be a transfer error, so it is tried again.
                    // A transfer error does not give the same wrong content twice, so when it does,
                    // the remote file itself is damaged and more attempts cannot help.
                    var failedVerification = op is GetOperation getOp && Library.Utility.ExceptionExtensions.FlattenException(ex).Any(x => x is SharpAESCrypt.HashMismatchException)
                        ? getOp.FailedVerificationSignature
                        : null;
                    if (failedVerification != null)
                    {
                        if (failedVerification == previousFailedVerification)
                        {
                            lastException = new SharpAESCrypt.HashMismatchException(Strings.Controller.RemoteFileDamagedError(op.RemoteFilename, ex.Message));
                            Logging.Log.WriteWarningMessage(LOGTAG, "RemoteFileDamaged", null, "Not retrying the download of {0}: two downloads gave the same wrong content", op.RemoteFilename);
                            context.Statwriter.SendEvent(op.Operation, BackendEventType.Failed, op.RemoteFilename, op.Size);
                            break;
                        }

                        previousFailedVerification = failedVerification;
                    }

                    // Refresh DNS name if we fail to connect in order to prevent issues with incorrect DNS entries
                    var dnsFailure = Library.Utility.ExceptionExtensions.FlattenException(ex)
                    .Any(x =>
                        (x is System.Net.WebException wex && wex.Status == System.Net.WebExceptionStatus.NameResolutionFailure)
                        ||
                        (x is System.Net.Sockets.SocketException sockEx && sockEx.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound)
                    );
                    if (dnsFailure)
                    {
                        try
                        {
                            using (var backend = CreateBackend(op))
                                foreach (var name in await backend.Backend.GetDNSNamesAsync(context.TaskReader.TransferToken).ConfigureAwait(false) ?? [])
                                    if (!string.IsNullOrWhiteSpace(name))
                                        await System.Net.Dns.GetHostEntryAsync(name);
                        }
                        catch
                        {
                        }
                    }

                    context.Statwriter.SendEvent(op.Operation, retries <= maxRetries ? BackendEventType.Retrying : BackendEventType.Failed, op.RemoteFilename, op.Size);

                    // Check if we can recover from the error
                    var recovered = false;

                    // Check if this was a folder missing exception and we are allowed to autocreate folders.
                    // A folder that held files has gone away, as an unplugged drive does, and creating it again
                    // would send the backup to a new, empty folder in its place.
                    if (!(anyDownloaded || anyUploaded || anyListed) && context.Options.AutocreateFolders && Library.Utility.ExceptionExtensions.FlattenException(ex).Any(x => x is FolderMissingException))
                    {
                        if (await TryCreateFolderAsync(op).ConfigureAwait(false))
                            recovered = true;
                    }

                    // We did not recover, so wait or give up
                    // A server that rate limits the requests may say how long to wait, and retrying sooner only extends the limit
                    // Waiting gives a server time to recover, which does nothing for content that failed verification
                    var delay = recovered || retries > maxRetries || failedVerification != null
                        ? TimeSpan.Zero
                        : Library.Utility.Utility.GetRetryDelay(retryDelay, retries, retryWithExponentialBackoff, ex, DateTimeOffset.UtcNow);
                    if (delay > TimeSpan.Zero)
                    {
                        using var ct = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.TaskReader.ProgressToken, context.TaskReader.TransferToken, context.TaskReader.StopToken);
                        try
                        {
                            await Task.Delay(delay, ct.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // The wait ended because of a stop or an abort, which is handled below
                        }
                    }
                }

                // The operation has failed for good, also if there is a stop
                if (retries > maxRetries)
                    break;

                // An abort cancels the wait instead of returning false
                bool proceed;
                try
                {
                    proceed = await context.TaskReader.ProgressRendevouzAsync().ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
                }
                catch (OperationCanceledException)
                {
                    op.SetCancelled();
                    return;
                }

                if (!proceed)
                {
                    // An upload that is not waited for is already reported as done, so the failure has to be raised here
                    if (op is PutOperation && !op.WaitForComplete)
                        break;

                    op.SetCancelled();
                    return;
                }

            } while (true);

            // If we have a last exception, we failed
            if (lastException != null)
            {
                op.SetFailed(lastException);
                (op as IDisposable)?.Dispose();

                // Stop processing tasks if the operation failed and is not being waited for
                // Delete operations can be retried later, so we don't stop processing
                if (!op.WaitForComplete && op is not DeleteOperation)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastException).Throw();
            }
        }

        /// <summary>
        /// Fan-out for executing operations.
        /// This method requires manual updates when new operation types are added,
        /// but avoids a reflection-based dispatch.
        /// </summary>
        /// <param name="op">The operation to execute</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task ExecuteAsync(PendingOperationBase op, CancellationToken cancellationToken)
        {
            await context.TaskReader.ProgressRendevouzAsync().ConfigureAwait(false);
            using (new Logging.Timer(LOGTAG, $"RemoteOperation{op.Operation}", $"RemoteOperation{op.Operation}"))
                switch (op)
                {
                    case PutOperation putOp:
                        await ExecuteAsync(putOp, cancellationToken).ConfigureAwait(false);
                        anyUploaded = true;
                        return;
                    case GetOperation getOp:
                        await ExecuteAsync(getOp, cancellationToken).ConfigureAwait(false);
                        anyDownloaded = true;
                        return;
                    case DeleteOperation deleteOp:
                        await ExecuteAsync(deleteOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case ListOperation listOp:
                        await ExecuteAsync(listOp, cancellationToken).ConfigureAwait(false);
                        var listing = listOp.GetResultAsync();
                        if (listing.IsCompletedSuccessfully && listing.Result.Count > 0)
                            anyListed = true;
                        return;
                    case QuotaInfoOperation quotaOp:
                        await ExecuteAsync(quotaOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case CreateFolderOperation createFolderOp:
                        await ExecuteAsync(createFolderOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case WaitForEmptyOperation waitOp:
                        waitOp.SetComplete(true);
                        return;
                    case SetObjectLockOperation setLockOp:
                        await ExecuteAsync(setLockOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case GetObjectLockOperation getLockOp:
                        await ExecuteAsync(getLockOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case CreateHardLinkOperation linkOp:
                        await ExecuteAsync(linkOp, cancellationToken).ConfigureAwait(false);
                        return;
                    case DeleteFolderOperation deleteFolderOp:
                        await ExecuteAsync(deleteFolderOp, cancellationToken).ConfigureAwait(false);
                        return;
                    default:
                        throw new NotImplementedException($"Operation type {op.GetType()} is not supported");
                }
        }

        /// <summary>
        /// Executes a specific operation
        /// </summary>
        /// <typeparam name="TResult">The return value type of the operation</typeparam>
        /// <param name="op">The operation to execute</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task ExecuteAsync<TResult>(PendingOperation<TResult> op, CancellationToken cancellationToken)
        {
            using var backend = CreateBackend(op);
            using var token = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, op.CancelToken, context.TaskReader.TransferToken);

            try
            {
                // Start processing the operation. The token is passed to the backend, and a backend
                // that observes it ends the call itself; one that does not would otherwise hold this
                // handler, the queue behind it and the whole operation until the destination gives up.
                // A stop is a request to let go now, so the call is left to end on its own; reuse of
                // the backend instance is prevented below and it is disposed, which closes the
                // connection the call is stuck on where the backend implements that.
                var task = op.ExecuteAsync(backend.Backend, token.Token);

                if (typeof(TResult) == typeof(bool) && !op.WaitForComplete)
                {
                    // Operation is accepted into queue, so we can signal completion
                    op.SetComplete((TResult)(object)true);
                    await task.UntilCancelledAsync(token.Token).ConfigureAwait(false);
                }
                else
                {
                    if (!op.WaitForComplete)
                        throw new NotImplementedException($"WaitForComplete is required for operations returning a value: {op.GetType().FullName}");

                    // Wait for the operation to complete
                    op.SetComplete(await task.UntilCancelledAsync(token.Token).ConfigureAwait(false));
                }
            }
            catch
            {
                // If the operation fails, we prevent reuse of the backend
                backend.PreventReuse();
                throw;
            }
        }

        public void Dispose()
        {
            DrainBackendPool();
        }
    }
}
