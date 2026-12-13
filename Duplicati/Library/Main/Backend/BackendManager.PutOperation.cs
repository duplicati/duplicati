using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using Duplicati.StreamUtil;
using Newtonsoft.Json;

namespace Duplicati.Library.Main.Backend;

#nullable enable

partial class BackendManager
{
    /// <summary>
    /// Represents a pending PUT operation
    /// </summary>
    private class PutOperation : PendingOperation<bool>
    {
        /// <summary>
        /// Different states of the operation
        /// </summary>
        private enum OperationState
        {
            /// <summary>
            /// The operation is not started
            /// </summary>
            None,
            /// <summary>
            /// The upload has started
            /// </summary>
            Uploading,
            /// <summary>
            /// The upload has completed
            /// </summary>
            Uploaded,
            /// <summary>
            /// The operation has completed
            /// </summary>
            Completed
        }

        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<PutOperation>();

        /// <summary>
        /// The operation type
        /// </summary>
        public override BackendActionType Operation => BackendActionType.Put;
        /// <summary>
        /// The remote filename backing field
        /// </summary>
        private string remoteFilename;
        /// <summary>
        /// The remote filename
        /// </summary>
        public override string RemoteFilename => remoteFilename;
        /// <summary>
        /// The local temporary file
        /// </summary>
        public required TempFile? LocalTempfile { get; set; }
        /// <summary>
        /// Flag indicating if the file is not to be encrypted
        /// </summary>
        public required bool Unencrypted { get; set; }
        /// <summary>
        /// The modification time to record on the remote file, if the backend supports it
        /// </summary>
        public DateTime? LastModifiedUtc { get; set; }
        /// <summary>
        /// The local filename as a string
        /// </summary>
        // Set from the creation of the operation until the file is deleted after the upload
        public string LocalFilename => LocalTempfile!;
        /// <summary>
        /// Flag to indicate if the file is not tracked in the database
        /// </summary>
        public required bool TrackedInDb { get; init; }
        /// <summary>
        /// A callback that is invoked when the database needs to be updated
        /// </summary>
        public required Func<Task> OnDbUpdate { get; init; }
        /// <summary>
        /// The encryption and hashing task, the return value indicates if the hash and size was updated
        /// </summary>
        private Task<(string Hash, long Size)>? encryptionAndHashingTask;
        /// <summary>
        /// The state of the operation
        /// </summary>
        private OperationState operationState = OperationState.None;
        /// <summary>
        /// True if the local file is already encrypted, as it was encrypted while it was written
        /// </summary>
        public bool AlreadyEncrypted { get; init; }

        /// <summary>
        /// The pending index operation, if any
        /// </summary>
        private (IndexVolumeWriter Writer, PutOperation Operation)? indexOperation;
        /// <summary>
        /// The original index file, if any
        /// </summary>
        public required IndexVolumeWriter? OriginalIndexFile { get; init; }
        /// <summary>
        /// A callback that is invoked when the index volume is finished
        /// </summary>
        public required Func<Task>? IndexVolumeFinishedCallback { get; init; }
        /// <summary>
        /// Checks if a remote name is already in use, before the file is renamed after a failed upload.
        /// Only set for files whose name is not unique by itself.
        /// </summary>
        public Func<string, CancellationToken, Task<bool>>? IsRemoteNameTaken { get; init; }
        /// <summary>
        /// The number of names tried when renaming after a failed upload, as when probing for a dlist name
        /// </summary>
        private const int MaxRenameTries = 60;
        /// <summary>
        /// The default callback for database updates (no-op)
        /// </summary>
        public static Func<Task> OnDbUpdateDefault = () => Task.CompletedTask;

        /// <summary>
        /// Creates a new put operation
        /// </summary>
        /// <param name="context">The execution context</param>
        /// <param name="waitForComplete">True if the operation should wait for completion</param>
        /// <param name="cancelToken">The cancellation token</param>
        public PutOperation(string remotefilename, ExecuteContext context, bool waitForComplete, CancellationToken cancelToken)
            : base(context, waitForComplete, cancelToken)
        {
            remoteFilename = remotefilename;
        }

        /// <summary>
        /// Starts the encryption of the file
        /// </summary>
        public void StartEncryptionAndHashing()
        {
            if (encryptionAndHashingTask != null)
                throw new Exception("Encryption already started");

            // Run detached to allow encrypting while waiting in upload queue
            encryptionAndHashingTask = Task.Run(() =>
            {
                if (!Context.Options.NoEncryption && !Unencrypted && !AlreadyEncrypted)
                {
                    using var enc = DynamicLoader.EncryptionLoader.GetModule(Context.Options.EncryptionModule, Context.Options.Passphrase, Context.Options.RawOptions);
                    if (enc == null)
                        throw new Exception(Strings.BackendMananger.EncryptionModuleNotFound(Context.Options.EncryptionModule));

                    var tempfile = new TempFile();
                    enc.Encrypt(LocalFilename, tempfile);
                    DeleteLocalFile();
                    LocalTempfile = tempfile;
                }

                // A file that is not recorded has no use for the hash, which reads the whole file.
                // The size is still known, so it is reported and checked by the verification of the upload.
                if (!TrackedInDb)
                    return (string.Empty, new System.IO.FileInfo(LocalFilename).Length);

                return CalculateHashAndSize();

            });
        }

        /// <summary>
        /// Deletes the local temporary file
        /// </summary>
        private void DeleteLocalFile()
        {
            try { LocalTempfile?.Dispose(); }
            catch (Exception ex) { Logging.Log.WriteWarningMessage(LOGTAG, "DeleteTemporaryFileError", ex, $"Failed to dispose temporary file: {LocalTempfile}"); }
            finally { LocalTempfile = null; }
        }

        /// <summary>
        /// Calculates the hash and size of the file
        /// </summary>
        /// <returns>The hash and size of the file</returns>
        private (string Hash, long Size) CalculateHashAndSize()
        {
            var hash = CalculateFileHash(LocalFilename, Context.Options);
            var size = new System.IO.FileInfo(LocalFilename).Length;

            return (hash, size);

        }

        /// <summary>
        /// Executes the operation
        /// </summary>
        /// <param name="backend">The backend to use</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        public override async Task<bool> ExecuteAsync(IBackend backend, CancellationToken cancelToken)
        {
            // This operation is slightly more complex than the others, as it involves two files.
            // To keep the rest of the code simpler, the upload treats the pair as a single operation
            // for the caller, but internally it is two separate operations.

            // If there is a retry, this function needs to handle a retry in various states
            // And, if the block file has been renamed, the index file needs to be rewritten

            if (operationState == OperationState.Completed)
                throw new Exception("Operation already completed");

            // If this is a retry after the block has uploaded, pass the operating to the index file upload
            if (operationState == OperationState.Uploaded && indexOperation != null)
            {
                await indexOperation.Value.Operation.ExecuteAsync(backend, cancelToken).ConfigureAwait(false);
                indexOperation.Value.Writer.Dispose();
                operationState = OperationState.Completed;
                return true;
            }

            // Check if the operation is in a valid state
            if (operationState == OperationState.Uploaded)
                throw new Exception("Operation already uploaded");

            if (this.encryptionAndHashingTask == null)
                throw new Exception("Encryption not started");

            // On retry attempts, we get the same value, without recalculating
            (var hash, var size) = await encryptionAndHashingTask.ConfigureAwait(false);

            // On first upload attempt, calculate the hash and size
            if (operationState == OperationState.None && TrackedInDb)
            {
                Context.Database.LogRemoteVolumeUpdated(RemoteFilename, RemoteVolumeState.Uploading, size, hash);
                await OnDbUpdate().ConfigureAwait(false);
            }

            // First attempt here, finish the index file now that all information is known
            if (OriginalIndexFile != null && indexOperation == null)
            {
                Context.Database.LogRemoteVolumeUpdated(OriginalIndexFile.RemoteFilename, RemoteVolumeState.Uploading, -1, null);
                await OnDbUpdate().ConfigureAwait(false);

                // Prepare an upload operation for the index file
                var req2 = new PutOperation(OriginalIndexFile.RemoteFilename, Context, false, cancelToken)
                {
                    LocalTempfile = OriginalIndexFile.TempFile,
                    TrackedInDb = TrackedInDb,
                    Unencrypted = Unencrypted,
                    IndexVolumeFinishedCallback = null,
                    OriginalIndexFile = null,
                    OnDbUpdate = OnDbUpdate
                };


                OriginalIndexFile.FinishVolume(hash, size);
                if (IndexVolumeFinishedCallback != null)
                    await IndexVolumeFinishedCallback();
                OriginalIndexFile.Close();

                indexOperation = (OriginalIndexFile, req2);
            }

            // If we have previously attempted to upload, we need to rename the file
            if (operationState == OperationState.Uploading && TrackedInDb)
            {
                await RenameFileAfterErrorAsync(size, cancelToken).ConfigureAwait(false);
                await OnDbUpdate().ConfigureAwait(false);
            }

            // Flag for next attempt, if any
            operationState = OperationState.Uploading;

            await PerformUploadAsync(backend, hash, size, cancelToken).ConfigureAwait(false);

            operationState = OperationState.Uploaded;

            // Upload completed, prepare the index file if any
            if (indexOperation != null)
            {
                // TODO: It would be better if we encrypt the index file while uploading the block file
                // since most operations work correctly. But if the upload of the block file fails
                // we need to deal with decryption, or keep the unencrypted file around
                indexOperation.Value.Operation.StartEncryptionAndHashing();
                await indexOperation.Value.Operation.ExecuteAsync(backend, cancelToken).ConfigureAwait(false);
                indexOperation.Value.Writer.Dispose();
            }

            operationState = OperationState.Completed;
            return true;
        }

        /// <summary>
        /// Performs the actual upload of a file
        /// </summary>
        /// <param name="backend">The backend to upload to</param>
        /// <param name="hash">The hash of the file</param>
        /// <param name="size">The size of the file</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task PerformUploadAsync(IBackend backend, string hash, long size, CancellationToken cancelToken)
        {
            // The effective remote name is the name passed to the backend. For
            // folder-enabled backends it equals RemoteFilename (the full relative
            // path); for non-folder backends the backend is pointed at the file's
            // sub-folder (via BackendUrlOverride) and this is just the filename.
            var effectiveName = GetEffectiveRemoteName();

            Context.Database.LogRemoteOperation("put", RemoteFilename, JsonConvert.SerializeObject(new { Size = size, Hash = hash }));
            Context.Statwriter.SendEvent(BackendActionType.Put, BackendEventType.Started, RemoteFilename, size);
            if (TrackedInDb)
                await OnDbUpdate().ConfigureAwait(false);

            var begin = DateTime.Now;
            try
            {
                Context.ProgressHandler.BeginTransfer(BackendActionType.Put, size, RemoteFilename);
                if (LastModifiedUtc.HasValue && await backend.GetCapabilityAsync<IModificationTimeEnabledBackend>(cancelToken).ConfigureAwait(false) is { } timeBackend)
                {
                    using var fs = System.IO.File.OpenRead(LocalFilename);
                    using var ts = new ThrottleEnabledStream(fs, Context.UploadThrottleManager, Context.DownloadThrottleManager);
                    using var sts = Context.CreateSharedThrottleStream(ts);
                    using var pgs = new ProgressReportingStream(sts ?? (System.IO.Stream)ts, pg => Context.ProgressHandler.HandleProgress(pg, RemoteFilename));
                    await timeBackend.PutAsync(effectiveName, pgs, LastModifiedUtc.Value, cancelToken).ConfigureAwait(false);
                }
                else if (await backend.GetCapabilityAsync<IStreamingBackend>(cancelToken).ConfigureAwait(false) is { } streamingBackend && streamingBackend.SupportsStreaming && !Context.Options.DisableStreamingTransfers)
                {
                    using var fs = System.IO.File.OpenRead(LocalFilename);
                    using var ts = new ThrottleEnabledStream(fs, Context.UploadThrottleManager, Context.DownloadThrottleManager);
                    using var sts = Context.CreateSharedThrottleStream(ts);
                    using var pgs = new ProgressReportingStream(sts ?? (System.IO.Stream)ts, pg => Context.ProgressHandler.HandleProgress(pg, RemoteFilename));
                    await streamingBackend.PutAsync(effectiveName, pgs, cancelToken).ConfigureAwait(false);
                }
                else if (await backend.GetCapabilityAsync<IStreamWrappingBackend>(cancelToken).ConfigureAwait(false) is { SupportsStreamWrapping: true } wrappingBackend && !Context.Options.DisableStreamingTransfers)
                {
                    await wrappingBackend.PutAsync(effectiveName, LocalFilename, Context.CreateStreamWrapper(size, RemoteFilename), cancelToken).ConfigureAwait(false);
                }
                else
                {
                    Context.ReportIgnoredThrottle(backend, isUpload: true);
                    await backend.PutAsync(effectiveName, LocalFilename, cancelToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Context.ProgressHandler.EndTransfer(BackendActionType.Put, RemoteFilename);
            }

            var duration = DateTime.Now - begin;
            Logging.Log.WriteProfilingMessage(LOGTAG, "UploadSpeed", "Uploaded {0} in {1}, {2}/s", Library.Utility.Utility.FormatSizeString(size), duration, Library.Utility.Utility.FormatSizeString((long)(size / duration.TotalSeconds)));

            if (TrackedInDb)
            {
                Context.Database.LogRemoteVolumeUpdated(RemoteFilename, RemoteVolumeState.Uploaded, size, hash);
                await OnDbUpdate().ConfigureAwait(false);
            }

            Context.Statwriter.SendEvent(BackendActionType.Put, BackendEventType.Completed, RemoteFilename, size);

            if (Context.Options.ListVerifyUploads)
            {
                // The backend is bound to the file's folder (for non-folder backends) or
                // the root (for folder-enabled backends using a flat verify), so the
                // listing returns names comparable to the effective remote name.
                // A backend that can look up a single file does so instead of listing the folder.
                var f = (await backend.GetCapabilityAsync<IFileInfoEnabledBackend>(cancelToken).ConfigureAwait(false)) is { } fileInfoBackend
                    ? await fileInfoBackend.GetFileInfoAsync(effectiveName, cancelToken).ConfigureAwait(false)
                    : await backend.ListAsync(cancelToken).FirstOrDefaultAsync(n => n.Name.Equals(effectiveName, StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                if (f == null)
                    throw new Exception(string.Format($"List verify failed, file was not found after upload: {RemoteFilename}"));
                else if (f.Size != size && f.Size >= 0)
                    throw new Exception(string.Format($"List verify failed for file: {f.Name}, size was {f.Size} but expected to be {size}"));
            }

            // Create and upload a parity companion file (best-effort) while the
            // just-uploaded local file is still on disk.
            await MaybeCreateAndUploadParityAsync(backend, cancelToken).ConfigureAwait(false);

            DeleteLocalFile();
        }

        /// <summary>
        /// If parity is enabled and this operation is a data volume (block or fileset),
        /// creates a parity companion file for the just-uploaded local file and uploads it.
        /// This is best-effort: any failure is logged and does not fail the backup.
        /// </summary>
        /// <param name="backend">The backend to upload to</param>
        /// <param name="cancelToken">The cancellation token</param>
        private async Task MaybeCreateAndUploadParityAsync(IBackend backend, CancellationToken cancelToken)
        {
            var parityModule = Context.Options.ParityModule;
            if (string.IsNullOrEmpty(parityModule))
                return;

            // Only protect data volumes (dblock/dlist). Skip index files, parity
            // companions themselves, and anything that does not parse as a volume.
            var parsed = VolumeBase.ParseFilename(RemoteFilename);
            if (parsed == null || parsed.IsParity)
                return;
            if (parsed.FileType != RemoteVolumeType.Blocks && parsed.FileType != RemoteVolumeType.Files)
                return;
            if (LocalTempfile == null)
                return;

            try
            {
                // The shared parity instance lives for the whole operation, so the
                // availability probe and any "not found" warning happen once, not per volume.
                var parity = Context.Parity.Get();
                if (parity == null || !parity.IsAvailable)
                    return;

                var parityName = VolumeBase.GenerateParityFilename(RemoteFilename, parity.FilenameExtension);
                var parityTemp = new TempFile();
                try
                {
                    await parity.CreateAsync(LocalFilename, parityTemp, cancelToken).ConfigureAwait(false);
                }
                catch
                {
                    parityTemp.Dispose();
                    throw;
                }

                // Upload the parity file as an unencrypted, untracked companion,
                // inline on the currently-held backend (never re-queued).
                // The parity protects the already-encrypted data volume (parity is created
                // from the encrypted file on disk), so the parity file itself needs no
                // encryption: it cannot leak information about the source data.
                var parityOp = new PutOperation(parityName, Context, false, cancelToken)
                {
                    LocalTempfile = parityTemp,
                    Unencrypted = true,
                    TrackedInDb = false,
                    OriginalIndexFile = null,
                    IndexVolumeFinishedCallback = null,
                    OnDbUpdate = OnDbUpdateDefault,
                    // The parity file lives in the same folder as this data volume, and
                    // reuses the currently-held backend, so its effective name is the
                    // data volume's effective name with the parity extension appended.
                    // This is correct for both folder and non-folder backends.
                    EffectiveRemoteName = GetEffectiveRemoteName() + "." + parity.FilenameExtension
                };
                parityOp.StartEncryptionAndHashing();
                await parityOp.ExecuteAsync(backend, cancelToken).ConfigureAwait(false);

                Logging.Log.WriteVerboseMessage(LOGTAG, "ParityCreated", "Created parity file {0} for {1}", parityName, RemoteFilename);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "ParityCreationFailed", ex, "Failed to create parity file for {0}: {1}", RemoteFilename, ex.Message);
            }
        }

        /// <summary>
        /// Renames the remote target file after an error, and updates the index file, if any
        /// </summary>
        /// <param name="Size">The size of the file</param>
        /// <param name="cancelToken">The cancellation token</param>
        private async Task RenameFileAfterErrorAsync(long Size, CancellationToken cancelToken)
        {
            var p = VolumeBase.ParseFilename(RemoteFilename)
                ?? throw new InvalidOperationException($"The file {RemoteFilename} is not a volume and cannot be renamed");
            var guid = VolumeWriterBase.GenerateGuid();
            var time = p.Time.Ticks == 0 ? p.Time : p.Time.AddSeconds(1);
            var newname = VolumeBase.GenerateFilename(p.FileType, p.Prefix, guid, time, p.CompressionModule, p.EncryptionModule);
            var oldname = RemoteFilename;

            // A dlist name has no random part, so the next second can be the name of another
            // dlist file. Uploading under it would replace that file, and renaming the volume
            // to it would rename the other volume's entry.
            if (IsRemoteNameTaken != null)
            {
                var tries = 1;
                while (await IsRemoteNameTaken(newname, cancelToken).ConfigureAwait(false))
                {
                    if (++tries > MaxRenameTries)
                        throw new UserInformationException($"Failed to find an unused filename to retry the upload of {oldname}, tried {MaxRenameTries} names from {VolumeBase.GenerateFilename(p.FileType, p.Prefix, guid, p.Time.AddSeconds(1), p.CompressionModule, p.EncryptionModule)}", "FailedToFindUnusedFilename");

                    time = time.AddSeconds(1);
                    newname = VolumeBase.GenerateFilename(p.FileType, p.Prefix, guid, time, p.CompressionModule, p.EncryptionModule);
                }
            }

            Context.Statwriter.SendEvent(BackendActionType.Put, BackendEventType.Rename, oldname, Size);
            Context.Statwriter.SendEvent(BackendActionType.Put, BackendEventType.Rename, newname, Size);
            Logging.Log.WriteInformationMessage(LOGTAG, "RenameRemoteTargetFile", "Renaming \"{0}\" to \"{1}\"", oldname, newname);
            Context.Database.LogRemoteVolumeRenamed(oldname, newname);
            remoteFilename = newname;

            // If there is an index file attached to the block file,
            // it references the block filename, so we create a new index file
            // which is a copy of the current, but with the new name
            if (indexOperation != null)
            {
                IndexVolumeWriter? wr = null;
                try
                {
                    var hashsize = HashFactory.HashSizeBytes(Context.Options.BlockHashAlgorithm);
                    wr = new IndexVolumeWriter(Context.Options);
                    using (var rd = new IndexVolumeReader(p.CompressionModule, indexOperation.Value.Operation.LocalFilename, Context.Options, hashsize))
                        wr.CopyFrom(rd, x => x == oldname ? newname : x);
                    indexOperation.Value.Writer.Dispose();
                    indexOperation = (wr, indexOperation.Value.Operation);
                    indexOperation.Value.Operation.LocalTempfile?.Dispose();
                    indexOperation.Value.Operation.LocalTempfile = wr.TempFile;
                    wr.Close();
                }
                catch
                {
                    wr?.Dispose();
                    throw;
                }
            }
        }
    }
}