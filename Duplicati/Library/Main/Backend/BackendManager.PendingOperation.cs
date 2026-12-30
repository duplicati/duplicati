using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Operation.Common;
using Duplicati.Library.Utility;
using Duplicati.StreamUtil;

namespace Duplicati.Library.Main.Backend;

#nullable enable

partial class BackendManager
{
    /// <summary>
    /// Execution context for the backend manager
    /// </summary>
    /// <param name="ProgressHandler">The progress handler</param>
    /// <param name="Statwriter">The stat writer</param>
    /// <param name="Database">The database collector</param>
    /// <param name="UploadThrottleManager">The upload throttle manager</param>
    /// <param name="DownloadThrottleManager">The download throttle manager</param>
    /// <param name="TaskReader">The task reader</param>
    /// <param name="IsThrottleDisabled">Whether throttling is disabled</param>
    /// <param name="Options">The options</param>
    /// <param name="Parity">The shared parity module provider for the operation</param>
    /// <param name="SharedUploadThrottleManager">The upload limit shared with other operations, or null</param>
    /// <param name="SharedDownloadThrottleManager">The download limit shared with other operations, or null</param>
    private sealed record ExecuteContext(
        ProgressHandler ProgressHandler,
        IBackendWriter Statwriter,
        DatabaseCollector Database,
        ThrottleManager UploadThrottleManager,
        ThrottleManager DownloadThrottleManager,
        ITaskReader TaskReader,
        bool IsThrottleDisabled,
        Options Options,
        SharedParityProvider Parity,
        ThrottleManager? SharedUploadThrottleManager,
        ThrottleManager? SharedDownloadThrottleManager)
    {
        /// <summary>
        /// Whether the user was told that the limits are not applied, as 0 or 1
        /// </summary>
        private int throttleIgnoredReported;

        /// <summary>
        /// Tells the user, once for the operation, that a limit is set but cannot be applied to
        /// the transfer of a file. Nothing is reported when streaming was turned off with the
        /// option, as the help for it says that the limits are ignored.
        /// </summary>
        /// <param name="backend">The backend that transfers the file without a stream</param>
        /// <param name="isUpload"><c>true</c> for an upload, <c>false</c> for a download</param>
        public void ReportIgnoredThrottle(IBackend backend, bool isUpload)
        {
            var (own, shared) = isUpload
                ? (UploadThrottleManager, SharedUploadThrottleManager)
                : (DownloadThrottleManager, SharedDownloadThrottleManager);
            if (Options.DisableStreamingTransfers || (own.Limit <= 0 && (shared?.Limit ?? 0) <= 0))
                return;

            if (Interlocked.Exchange(ref throttleIgnoredReported, 1) == 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "ThrottleNotSupported", null, Strings.BackendMananger.ThrottleNotSupported(backend.ProtocolKey, "throttle-disabled"));
        }

        /// <summary>
        /// Wraps a stream that is already limited by this operation's limits with the limits
        /// shared with other operations
        /// </summary>
        /// <param name="stream">The stream with this operation's limits</param>
        /// <returns>The wrapped stream, or null when no limit is shared</returns>
        public ThrottleEnabledStream? CreateSharedThrottleStream(Stream stream)
            => SharedUploadThrottleManager == null && SharedDownloadThrottleManager == null
                ? null
                : new ThrottleEnabledStream(stream, SharedUploadThrottleManager ?? new ThrottleManager(), SharedDownloadThrottleManager ?? new ThrottleManager());

        /// <summary>
        /// Creates the function that applies the limits and the progress to each stream a
        /// backend transfers a file with. The streams share the limits. The progress is the
        /// sum of the streams, but never more than the size of the file, as a backend can
        /// transfer more than that, such as a parity.
        /// </summary>
        /// <param name="size">The size of the file, or a negative value if it is not known</param>
        /// <param name="filename">The remote name of the file</param>
        /// <returns>The function</returns>
        public Func<Stream, Stream> CreateStreamWrapper(long size, string filename)
        {
            var total = 0L;
            return stream =>
            {
                var previous = 0L;
                var ts = new ThrottleEnabledStream(stream, UploadThrottleManager, DownloadThrottleManager);
                return new ProgressReportingStream(CreateSharedThrottleStream(ts) ?? ts, progress =>
                {
                    var sum = Interlocked.Add(ref total, progress - Interlocked.Exchange(ref previous, progress));
                    ProgressHandler.HandleProgress(size < 0 ? sum : Math.Min(sum, size), filename);
                });
            };
        }
    }

    /// <summary>
    /// Lazily creates and owns a single parity module instance for the lifetime of a
    /// backend operation (backup/restore/...). Sharing one instance keeps the module's
    /// availability probe and "not found" warning to once per operation, and lets the
    /// instance hold per-operation state. Thread-safe; disposed with the backend manager.
    /// </summary>
    private sealed class SharedParityProvider : IDisposable
    {
        /// <summary>
        /// The options used to construct the parity module
        /// </summary>
        private readonly Options m_options;
        /// <summary>
        /// Lock guarding the lazy creation
        /// </summary>
        private readonly object m_lock = new();
        /// <summary>
        /// Whether the instance creation has been attempted
        /// </summary>
        private bool m_created;
        /// <summary>
        /// The shared parity module instance, or null if parity is disabled/unavailable
        /// </summary>
        private IParity? m_instance;

        /// <summary>
        /// Creates a new shared parity provider
        /// </summary>
        /// <param name="options">The options used to construct the parity module</param>
        public SharedParityProvider(Options options)
        {
            m_options = options;
        }

        /// <summary>
        /// Returns the shared parity module instance, or null if parity is disabled or
        /// the module could not be loaded. The instance is created on first access and
        /// reused for the remainder of the operation.
        /// </summary>
        public IParity? Get()
        {
            lock (m_lock)
            {
                if (!m_created)
                {
                    m_created = true;
                    var module = m_options.ParityModule;
                    if (!string.IsNullOrEmpty(module))
                    {
                        try
                        {
                            m_instance = DynamicLoader.ParityLoader.GetModule(module, m_options.RawOptions);
                        }
                        catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException != null)
                        {
                            // The module is created via reflection; surface the real
                            // constructor exception (e.g. an invalid option value) rather
                            // than the reflection wrapper.
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                        }
                    }
                }

                return m_instance;
            }
        }

        /// <summary>
        /// Disposes the shared parity module instance, if any
        /// </summary>
        public void Dispose()
        {
            lock (m_lock)
            {
                m_instance?.Dispose();
                m_instance = null;
                m_created = true;
            }
        }
    }

    /// <summary>
    /// A base non-generic pending operation
    /// </summary>
    private abstract class PendingOperationBase
    {
        /// <summary>
        /// The execution context
        /// </summary>
        public ExecuteContext Context { get; }
        /// <summary>
        /// Whether to wait for the operation to complete.
        /// If false, the operation is queued and the task is returned after the operation is queued.
        /// </summary>
        public bool WaitForComplete { get; }
        /// <summary>
        /// The cancellation token
        /// </summary>
        public CancellationToken CancelToken { get; set; }
        /// <summary>
        /// The type of operation the pending operation represents
        /// </summary>
        public abstract BackendActionType Operation { get; }
        /// <summary>
        /// The logical remote filename, used for all bookkeeping (database updates,
        /// progress events, logging). This is the full relative path as seen by the
        /// caller (e.g. <c>subfolder/file.txt</c>).
        /// </summary>
        public virtual string RemoteFilename => string.Empty;
        /// <summary>
        /// The remote size, if any
        /// </summary>
        public virtual long Size => -1L;

        /// <summary>
        /// The name actually passed to the backend's put/get/delete call. When null
        /// (the default), <see cref="GetEffectiveRemoteName"/> falls back to
        /// <see cref="RemoteFilename"/> (the full relative path) - this is the
        /// behavior for folder-enabled backends. For backends that do not support
        /// folder operations, <see cref="BackendManager.ApplyPathTranslation"/> sets
        /// this to just the filename part (the backend is pointed at the sub-folder
        /// via <see cref="BackendUrlOverride"/>).
        /// </summary>
        public string? EffectiveRemoteName { get; set; }

        /// <summary>
        /// Returns the remote name to pass to the backend's put/get/delete call:
        /// <see cref="EffectiveRemoteName"/> if set, otherwise <see cref="RemoteFilename"/>.
        /// </summary>
        public string GetEffectiveRemoteName()
            => string.IsNullOrEmpty(EffectiveRemoteName) ? RemoteFilename : EffectiveRemoteName!;

        /// <summary>
        /// The backend URL to use for this operation, or null to use the backend
        /// manager's base backend URL. Set by <see cref="BackendManager.ApplyPathTranslation"/>
        /// for non-folder backends to point the backend at the sub-folder containing
        /// the file, so the flat put/get/delete call resolves to the right location.
        /// </summary>
        public string? BackendUrlOverride { get; set; }

        /// <summary>
        /// Sets the operation as cancelled
        /// </summary>
        public abstract void SetCancelled();
        /// <summary>
        /// Sets the operation as failed
        /// </summary>
        /// <param name="ex">The exception</param>
        public abstract void SetFailed(Exception ex);

        /// <summary>
        /// Creates a new pending operation
        /// </summary>
        /// <param name="context">The execution context</param>
        /// <param name="waitForComplete">Whether to wait for the operation to complete</param>
        /// <param name="cancelToken">The cancellation token</param>
        public PendingOperationBase(ExecuteContext context, bool waitForComplete, CancellationToken cancelToken)
        {
            Context = context;
            WaitForComplete = waitForComplete;
            CancelToken = cancelToken;
        }
    }

    /// <summary>
    /// The basic queued backend operation
    /// </summary>
    /// <remarks>
    /// Creates a new pending operation
    /// </remarks>
    /// <param name="context">The execution context</param>
    /// <param name="waitForComplete">Whether to wait for the operation to complete</param>
    /// <param name="cancelToken">The cancellation token</param>
    private abstract class PendingOperation<TResult>(ExecuteContext context, bool waitForComplete, CancellationToken cancelToken) : PendingOperationBase(context, waitForComplete, cancelToken)
    {
        /// <summary>
        /// A signal for the task completion
        /// </summary>
        private readonly TaskCompletionSource<TResult> taskCompleteSignal = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>
        /// The task that is completed when the operation is done
        /// </summary>
        public Task<TResult> GetResultAsync() => taskCompleteSignal.Task;

        /// <summary>
        /// Sets the operation as complete
        /// </summary>
        public void SetComplete(TResult result)
        {
            taskCompleteSignal.TrySetResult(result);
        }

        /// <summary>
        /// Sets the operation as failed
        /// </summary>
        /// <param name="ex">The exception</param>
        public override void SetFailed(Exception ex)
        {
            taskCompleteSignal.TrySetException(ex);
        }

        /// <summary>
        /// Sets the operation as cancelled
        /// </summary>
        public override void SetCancelled()
        {
            taskCompleteSignal.TrySetCanceled();
        }

        /// <summary>
        /// Executes the operation
        /// </summary>
        /// <param name="backend">The backend to execute the operation on</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        public abstract Task<TResult> ExecuteAsync(IBackend backend, CancellationToken cancelToken);
    }

}