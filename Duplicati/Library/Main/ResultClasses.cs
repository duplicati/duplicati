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
using System.Text.Json.Serialization;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main.Operation.Common;
using Newtonsoft.Json;

namespace Duplicati.Library.Main
{
    internal interface IBackendWriter : IParsedBackendStatistics
    {
        bool ReportedQuotaError { get; set; }
        bool ReportedQuotaWarning { get; set; }

        /// <summary>
        /// Called after each completed upload with the number of bytes uploaded so far in the operation
        /// </summary>
        Action<long>? UploadCompleted { get; set; }

        /// <summary>
        /// The operation the backend is working for, which decides whether running out of room
        /// at the destination is something it can suffer from.
        /// </summary>
        OperationMode MainOperation { get; }

        /// <summary>
        /// The backend sends this event when performing an action
        /// </summary>
        /// <param name="action">The action performed</param>
        /// <param name="type">The event type</param>
        /// <param name="path">Path to the resource</param>
        /// <param name="size">Size of the file or progress</param>
        /// <param name="updateProgress">Whether this event should update the backend progress count</param>
        void SendEvent(BackendActionType action, BackendEventType type, string? path, long size, bool updateProgress = true);

        /// <summary>
        /// Gets the backend progress updater.
        /// </summary>
        /// <value>The backend progress updater.</value>
        IBackendProgressUpdater BackendProgressUpdater { get; }
    }

    internal interface ISetCommonOptions
    {
        bool Interrupted { get; set; }
        bool Fatal { get; set; }
        DateTime EndTime { get; set; }
        DateTime BeginTime { get; set; }
        IMessageSink? MessageSink { get; set; }
        OperationMode MainOperation { get; }
    }

    internal interface ITaskControlProvider
    {
        ITaskControl TaskControl { get; }
    }

    internal interface IBackendWriterProvider
    {
        IBackendWriter BackendWriter { get; }
    }

    internal class BackendWriter : BasicResults, IBackendWriter, IBackendStatstics, IParsedBackendStatistics
    {
        public BackendWriter(BasicResults p) : base(p) { }

        protected long m_remoteCalls = 0;
        protected long m_bytesUploaded = 0;
        protected long m_bytesDownloaded = 0;
        protected long m_filesUploaded = 0;
        protected long m_filesDownloaded = 0;
        protected long m_filesDeleted = 0;
        protected long m_foldersCreated = 0;
        protected long m_retryAttemptCount = 0;

        public long RemoteCalls { get { return m_remoteCalls; } }
        public long BytesUploaded { get { return m_bytesUploaded; } }
        public long BytesDownloaded { get { return m_bytesDownloaded; } }
        public long FilesUploaded { get { return m_filesUploaded; } }
        public long FilesDownloaded { get { return m_filesDownloaded; } }
        public long FilesDeleted { get { return m_filesDeleted; } }
        public long FoldersCreated { get { return m_foldersCreated; } }
        public long RetryAttempts { get { return m_retryAttemptCount; } }

        public long UnknownFileSize { get; set; }
        public long UnknownFileCount { get; set; }
        public long KnownFileCount { get; set; }
        public long KnownFileSize { get; set; }
        public long KnownFilesets { get; set; }
        public DateTime LastBackupDate { get; set; }
        public long BackupListCount { get; set; }
        public long TotalQuotaSpace { get; set; }
        public long FreeQuotaSpace { get; set; }
        public long AssignedQuotaSpace { get; set; }

        public bool ReportedQuotaError { get; set; }
        public bool ReportedQuotaWarning { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public Action<long>? UploadCompleted { get; set; }

        // A backend writer is always created for a result
        public override OperationMode MainOperation { get { return m_parent!.MainOperation; } }

        public void SendEvent(BackendActionType action, BackendEventType type, string? path, long size, bool updateProgress = true)
        {
            if (type == BackendEventType.Started)
            {
                System.Threading.Interlocked.Increment(ref m_remoteCalls);
            }
            else if (type == BackendEventType.Retrying)
            {
                System.Threading.Interlocked.Increment(ref m_retryAttemptCount);
            }
            else if (type == BackendEventType.Completed)
            {
                switch (action)
                {
                    case BackendActionType.CreateFolder:
                        System.Threading.Interlocked.Increment(ref m_foldersCreated);
                        break;
                    case BackendActionType.List:
                        break;
                    case BackendActionType.Delete:
                        System.Threading.Interlocked.Increment(ref m_filesDeleted);
                        break;
                    case BackendActionType.Get:
                        System.Threading.Interlocked.Increment(ref m_filesDownloaded);
                        System.Threading.Interlocked.Add(ref m_bytesDownloaded, size);
                        break;
                    case BackendActionType.Put:
                        System.Threading.Interlocked.Increment(ref m_filesUploaded);
                        var uploaded = System.Threading.Interlocked.Add(ref m_bytesUploaded, size);
                        UploadCompleted?.Invoke(uploaded);
                        break;
                }
            }

            base.AddBackendEvent(action, type, path, size, updateProgress);
        }

        IBackendProgressUpdater IBackendWriter.BackendProgressUpdater { get { return base.BackendProgressUpdater; } }
    }


    internal abstract class BasicResults : IBasicResults, ISetCommonOptions, Logging.ILogDestination, ITaskControlProvider, IBackendWriterProvider
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        protected static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(BasicResults));

        /// <summary>
        /// Max number of elements to be serialized to JSON
        /// </summary>
        protected static readonly int SERIALIZATION_LIMIT = 20;

        protected readonly BasicResults? m_parent;
        protected System.Threading.Thread? m_callerThread;

        public virtual ParsedResultType ParsedResult
        {
            get
            {
                if (Fatal)
                    return ParsedResultType.Fatal;
                if (Errors != null && Errors.Any())
                    return ParsedResultType.Error;
                else if (Warnings != null && Warnings.Any())
                    return ParsedResultType.Warning;
                else
                    return ParsedResultType.Success;
            }
        }
        public bool Interrupted { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public bool Fatal { get; set; }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public string Version { get { return string.Format("{0} ({1})", AutoUpdater.UpdaterManager.SelfVersion.Version, AutoUpdater.UpdaterManager.SelfVersion.Displayname); } }

        public DateTime EndTime { get; set; }
        public DateTime BeginTime { get; set; }
        public TimeSpan Duration { get { return EndTime.Ticks == 0 ? new TimeSpan(0) : EndTime - BeginTime; } }

        public abstract OperationMode MainOperation { get; }

        protected readonly Library.Utility.FileBackedStringList m_messages;
        protected readonly Library.Utility.FileBackedStringList m_warnings;
        protected readonly Library.Utility.FileBackedStringList m_errors;
        protected Library.Utility.FileBackedStringList? m_retryAttempts;

        protected IMessageSink? m_messageSink;

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IMessageSink? MessageSink
        {
            get { return m_messageSink; }
            set
            {
                m_messageSink = value;
                if (value != null)
                {
                    value.SetOperationProgress(this.OperationProgressUpdater);
                    value.SetBackendProgress(this.BackendProgressUpdater);
                }
            }
        }

        // Set when the result has no parent
        protected internal readonly IOperationProgressUpdaterAndReporter? m_operationProgressUpdater;
        internal IOperationProgressUpdaterAndReporter OperationProgressUpdater
        {
            get
            {
                if (m_parent != null)
                    return m_parent.OperationProgressUpdater;
                else
                    return m_operationProgressUpdater!;
            }
        }

        // Set when the result has no parent
        protected internal readonly IBackendProgressUpdaterAndReporter? m_backendProgressUpdater;
        internal IBackendProgressUpdaterAndReporter BackendProgressUpdater
        {
            get
            {
                if (m_parent != null)
                    return m_parent.BackendProgressUpdater;
                else
                    return m_backendProgressUpdater!;
            }
        }

        private static bool m_is_reporting = false;

        public void AddBackendEvent(BackendActionType action, BackendEventType type, string? path, long size, bool updateProgress = true)
        {
            if (m_parent != null)
            {
                m_parent.AddBackendEvent(action, type, path, size, updateProgress);
            }
            else
            {
                lock (Logging.Log.Lock)
                {
                    if (m_is_reporting)
                        return;

                    try
                    {
                        m_is_reporting = true;

                        // Because the backend manager keeps track of the current transfer, we don't need to do it here.
                        // if (type == BackendEventType.Started && updateProgress)
                        //     this.BackendProgressUpdater.StartAction(action, path, size);

                        Logging.Log.WriteInformationMessage(LOGTAG, "BackendEvent", "Backend event: {0} - {1}: {2} ({3})", action, type, path, size <= 0 ? "" : Library.Utility.Utility.FormatSizeString(size));

                        // This is a bit hard to use, but there might be multiple in-flight transfers
                        // The message sink(s) get all messages for all transfers
                        if (MessageSink != null)
                            MessageSink.BackendEvent(action, type, path, size);
                    }
                    finally
                    {
                        m_is_reporting = false;
                    }
                }
            }

        }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<string> Messages { get { return m_messages; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int MessagesActualLength { get { return m_messages == null ? 0 : (int)Math.Min(int.MaxValue, m_messages.Count); } }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<string> Warnings { get { return m_warnings; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int WarningsActualLength { get { return m_warnings == null ? 0 : (int)Math.Min(int.MaxValue, m_warnings.Count); } }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<string> Errors { get { return m_errors; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int ErrorsActualLength { get { return m_errors == null ? 0 : (int)Math.Min(int.MaxValue, m_errors.Count); } }

        [JsonProperty(PropertyName = "Messages")]
        [JsonPropertyName("Messages")]
        public IEnumerable<string> LimitedMessages { get { return Messages.Take(SERIALIZATION_LIMIT); } }
        [JsonProperty(PropertyName = "Warnings")]
        [JsonPropertyName("Warnings")]
        public IEnumerable<string> LimitedWarnings { get { return Warnings.Take(SERIALIZATION_LIMIT); } }
        [JsonProperty(PropertyName = "Errors")]
        [JsonPropertyName("Errors")]
        public IEnumerable<string> LimitedErrors { get { return Errors.Take(SERIALIZATION_LIMIT); } }

        // Set when the result has no parent
        protected readonly TaskControl? m_taskController;
        public ITaskControl TaskControl => m_parent?.TaskControl ?? m_taskController!;

        /// <summary>
        /// Gets the outermost result of the operation. Nested results forward their
        /// messages to it, so it is the one that holds the message, warning and error lists.
        /// </summary>
        internal BasicResults RootResults
        {
            get
            {
                var result = this;
                while (result.m_parent != null)
                    result = result.m_parent;
                return result;
            }
        }
        protected BasicResults()
        {
            this.BeginTime = DateTime.UtcNow;
            this.m_parent = null;
            m_messages = new Library.Utility.FileBackedStringList();
            m_warnings = new Library.Utility.FileBackedStringList();
            m_errors = new Library.Utility.FileBackedStringList();
            m_retryAttempts = new Library.Utility.FileBackedStringList();
            m_backendStatistics = new BackendWriter(this);
            m_callerThread = System.Threading.Thread.CurrentThread;
            m_backendProgressUpdater = new BackendProgressUpdater();
            m_operationProgressUpdater = new OperationProgressUpdater();
            m_taskController = new Duplicati.Library.Main.Operation.Common.TaskControl();
        }

        protected BasicResults(BasicResults p)
        {
            this.BeginTime = DateTime.UtcNow;
            this.m_parent = p;
            m_messages = new Library.Utility.FileBackedStringList();
            m_warnings = new Library.Utility.FileBackedStringList();
            m_errors = new Library.Utility.FileBackedStringList();
        }

        /// <summary>
        /// Whether messages written to this result are passed on to the parent result. A nested result is
        /// normally a step of the parent operation and reports through it; a result that is reported on its
        /// own, such as the restore test after a backup, keeps its messages, and the log target collects them in it in place of the parent.
        /// </summary>
        protected virtual bool ForwardsMessagesToParent => true;

        // Set when the result has no parent
        protected readonly IBackendStatstics? m_backendStatistics;
        public IBackendStatstics BackendStatistics
        {
            get
            {
                if (this.m_parent != null)
                    return this.m_parent.BackendStatistics;

                return m_backendStatistics!;
            }
        }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IBackendWriter BackendWriter { get { return (IBackendWriter)this.BackendStatistics; } }

        /// <summary>
        /// Returns a <see cref="System.String"/> that represents the current <see cref="Duplicati.Library.Main.BasicResults"/>.
        /// </summary>
        /// <returns>A <see cref="System.String"/> that represents the current <see cref="Duplicati.Library.Main.BasicResults"/>.</returns>
        public override string ToString()
        {
            return Library.Utility.Utility.PrintSerializeObject(
                this,
                filter: (prop, item) =>
                    !typeof(IBackendProgressUpdater).IsAssignableFrom(prop.PropertyType) &&
                    !typeof(IMessageSink).IsAssignableFrom(prop.PropertyType) &&
                    !typeof(Delegate).IsAssignableFrom(prop.PropertyType) &&
                    !(prop.Name == "MainOperation" && item is BackendWriter) &&
                    !(prop.Name == "EndTime" && item is BackendWriter) &&
                    !(prop.Name == "Duration" && item is BackendWriter) &&
                    !(prop.Name == "BeginTime" && item is BackendWriter),
                recurseobjects: true
            ).ToString();
        }

        public void WriteMessage(LogEntry entry)
        {
            if (m_parent != null && ForwardsMessagesToParent)
                m_parent.WriteMessage(entry);
            else
            {
                switch (entry.Level)
                {
                    case LogMessageType.Error:
                        m_errors.Add(entry.AsString(false));
                        break;
                    case LogMessageType.Warning:
                        m_warnings.Add(entry.AsString(false));
                        break;
                    case LogMessageType.Information:
                        m_messages.Add(entry.AsString(false));
                        break;
                }
            }
        }
    }

    internal class BackupResults : BasicResults, IBackupResults, IResultsWithVacuum
    {
        public long DeletedFiles { get; internal set; }
        public long DeletedFolders { get; internal set; }
        public long ModifiedFiles { get; internal set; }
        public long ExaminedFiles { get; internal set; }
        public long OpenedFiles { get; internal set; }
        public long AddedFiles { get; internal set; }
        public long SizeOfModifiedFiles { get; internal set; }
        public long SizeOfAddedFiles { get; internal set; }
        public long SizeOfExaminedFiles { get; internal set; }
        public long SizeOfOpenedFiles { get; internal set; }
        public long NotProcessedFiles { get; internal set; }
        public long AddedFolders { get; internal set; }
        public long TooLargeFiles { get; internal set; }
        public long FilesWithError { get; internal set; }
        public long TimestampChangedFiles { get; internal set; }
        public long ModifiedFolders { get; internal set; }
        public long ModifiedSymlinks { get; internal set; }
        public long AddedSymlinks { get; internal set; }
        public long DeletedSymlinks { get; internal set; }
        public bool PartialBackup { get; internal set; }
        public bool Dryrun { get; internal set; }

        public override OperationMode MainOperation { get { return OperationMode.Backup; } }

        public ICompactResults? CompactResults { get; internal set; }
        public IVacuumResults? VacuumResults { get; set; }
        public IDeleteResults? DeleteResults { get; internal set; }
        public IRepairResults? RepairResults { get; internal set; }
        public ITestResults? TestResults { get; internal set; }
        public ISetLockResults? LockResults { get; internal set; }
        /// <summary>
        /// The restore test that ran after the backup, if any. The restore test is reported on its own: the
        /// log target collects its messages here in place of the backup, and its outcome does not change
        /// the <see cref="ParsedResult"/> of the backup.
        /// </summary>
        public IRestoreTestResults? RestoreTestResults { get; internal set; }
        public IRemoteSynchronizationResults[] RemoteSynchronizationResults { get; internal set; } = [];

        public override ParsedResultType ParsedResult
        {
            get
            {
                if ((CompactResults != null && CompactResults.ParsedResult == ParsedResultType.Fatal) ||
                    (LockResults != null && LockResults.ParsedResult == ParsedResultType.Fatal) ||
                    (VacuumResults != null && VacuumResults.ParsedResult == ParsedResultType.Fatal) ||
                    (DeleteResults != null && DeleteResults.ParsedResult == ParsedResultType.Fatal) ||
                    (RepairResults != null && RepairResults.ParsedResult == ParsedResultType.Fatal) ||
                    (TestResults != null && TestResults.ParsedResult == ParsedResultType.Fatal) ||
                    Fatal)
                {
                    return ParsedResultType.Fatal;
                }
                else if ((CompactResults != null && CompactResults.ParsedResult == ParsedResultType.Error) ||
                    (LockResults != null && LockResults.ParsedResult == ParsedResultType.Error) ||
                    (VacuumResults != null && VacuumResults.ParsedResult == ParsedResultType.Error) ||
                    (DeleteResults != null && DeleteResults.ParsedResult == ParsedResultType.Error) ||
                    (RepairResults != null && RepairResults.ParsedResult == ParsedResultType.Error) ||
                    (TestResults != null && TestResults.ParsedResult == ParsedResultType.Error) ||
                    (Errors != null && Errors.Any()) || FilesWithError > 0)
                {
                    return ParsedResultType.Error;
                }
                else if ((CompactResults != null && CompactResults.ParsedResult == ParsedResultType.Warning) ||
                         (LockResults != null && LockResults.ParsedResult == ParsedResultType.Warning) ||
                         (VacuumResults != null && VacuumResults.ParsedResult == ParsedResultType.Warning) ||
                         (DeleteResults != null && DeleteResults.ParsedResult == ParsedResultType.Warning) ||
                         (RepairResults != null && RepairResults.ParsedResult == ParsedResultType.Warning) ||
                         (TestResults != null && TestResults.ParsedResult == ParsedResultType.Warning) ||
                         (Warnings != null && Warnings.Any()) || PartialBackup)
                {
                    return ParsedResultType.Warning;
                }
                else
                {
                    return ParsedResultType.Success;
                }
            }
        }
    }

    internal class RestoreResults : BasicResults, IRestoreResults
    {
        /// <summary>
        /// The list of broken local files - i.e. locally stored files that raised an error during restore.
        /// </summary>
        public Library.Utility.FileBackedStringList BrokenLocalFiles { get; internal set; } = [];
        /// <summary>
        /// The list of broken remote files - i.e. remotely stored files that raised an error during restore.
        /// </summary>
        public Library.Utility.FileBackedStringList BrokenRemoteFiles { get; internal set; } = [];
        public long RestoredFiles { get; internal set; }
        public long SizeOfRestoredFiles { get; internal set; }
        public long SizeOfRestoredData { get; internal set; }
        public long RestoredFolders { get; internal set; }
        public long RestoredSymlinks { get; internal set; }
        public long PatchedFiles { get; internal set; }
        public long DeletedFiles { get; internal set; }
        public long DeletedFolders { get; internal set; }
        public long DeletedSymlinks { get; internal set; }
        public long UnmodifiedFiles { get; internal set; }
        public long SizeOfUnmodifiedFiles { get; internal set; }
        public string? RestorePath { get; internal set; }

        /// <summary>
        /// Number of LRU evictions triggered by low disk space in the temp directory
        /// (disk-pressure path, unlimited cache mode only).
        /// </summary>
        public long CachePressureEvictions { get; internal set; }
        public bool ShouldSerializeCachePressureEvictions() => CachePressureEvictions > 0;

        /// <summary>
        /// Number of volumes re-downloaded after being evicted due to disk pressure.
        /// </summary>
        public long CachePressureRedownloads { get; internal set; }
        public bool ShouldSerializeCachePressureRedownloads() => CachePressureRedownloads > 0;

        /// <summary>
        /// Total number of distinct dblock volumes accessed during the restore.
        /// </summary>
        public long TotalVolumesAccessed { get; internal set; }
        public bool ShouldSerializeTotalVolumesAccessed() => TotalVolumesAccessed > 0;

        public override OperationMode MainOperation { get { return OperationMode.Restore; } }

        public RestoreResults() : base() { }
        public RestoreResults(BasicResults p) : base(p) { }

        public IRecreateDatabaseResults? RecreateDatabaseResults { get; internal set; }

        public override ParsedResultType ParsedResult
        {
            get
            {
                if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Fatal) ||
                    Fatal)
                {
                    return ParsedResultType.Fatal;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Error) ||
                    (Errors != null && Errors.Any()))
                {
                    return ParsedResultType.Error;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Warning) ||
                         (Warnings != null && Warnings.Any()))
                {
                    return ParsedResultType.Warning;
                }
                else
                {
                    return ParsedResultType.Success;
                }
            }
        }
    }

    internal class ListResultFile : IListResultFile
    {
        public string Path { get; private set; }
        public IEnumerable<long> Sizes { get; private set; }
        public ListResultFile(string path, IEnumerable<long> sizes)
        {
            this.Path = path;
            this.Sizes = sizes;
        }
    }

    internal class ListResultFileset : IListResultFileset
    {
        public long Version { get; private set; }
        public int IsFullBackup { get; private set; }
        public DateTime Time { get; private set; }
        public long FileCount { get; private set; }
        public long FileSizes { get; private set; }
        public string? Label { get; private set; }
        public long? SkippedPaths { get; private set; }
        public long? IncompletePaths { get; private set; }
        public ListResultFileset(long version, int isFullBackup, DateTime time, long fileCount, long fileSizes, string? label = null, long? skippedPaths = null, long? incompletePaths = null)
        {
            this.Version = version;
            this.IsFullBackup = isFullBackup;
            this.Time = time;
            this.FileCount = fileCount;
            this.FileSizes = fileSizes;
            this.Label = label;
            this.SkippedPaths = skippedPaths;
            this.IncompletePaths = incompletePaths;
        }
    }

    internal sealed record ListFilesetResultFileset(long Version, DateTime Time, bool? IsFullBackup, long? FileCount, long? FileSizes, string? Label = null) : IListFilesetResultFileset;

    internal sealed record ListFailedPathsResultPath(string Path, string Reason, bool InVersion) : IListFailedPathsResultPath;

    internal class ListFailedPathsResults : BasicResults, IListFailedPathsResults
    {
        public override OperationMode MainOperation => OperationMode.ListFailedPaths;
        public long BackupVersion { get; set; }
        public DateTime Time { get; set; }
        public bool Recorded { get; set; }
        public IEnumerable<IListFailedPathsResultPath> Paths { get; set; } = [];
    }

    internal class SetVersionLabelResults : BasicResults, ISetVersionLabelResults
    {
        public override OperationMode MainOperation => OperationMode.SetVersionLabel;
        public long BackupVersion { get; set; }
        public DateTime Time { get; set; }
        public string? Label { get; set; }
    }


    internal class ListFilesetResults : BasicResults, IListFilesetResults
    {
        public override OperationMode MainOperation => OperationMode.ListFilesets;
        // Set by the operation
        public IEnumerable<IListFilesetResultFileset> Filesets { get; set; } = null!;
        public bool? EncryptedFiles { get; set; }
    }

    internal sealed record PaginatedResults<T>(int Page, int PageSize, int TotalPages, long TotalCount, IEnumerable<T> Items) : IPaginatedResults<T>;

    internal class ListFolderResults : BasicResults, IListFolderResults
    {
        public override OperationMode MainOperation => OperationMode.ListFolder;
        // Set by the operation
        public IPaginatedResults<IListFolderEntry> Entries { get; set; } = null!;
    }

    internal sealed record ListFileVersion(long Version, DateTime Time, string Path, long Size, bool IsDirectory, bool IsSymlink, DateTime LastModified, string? Hash = null, string? MetadataHash = null) : IListFileVersion;

    internal class ListFileVersionsResults : BasicResults, IListFileVersionsResults
    {
        public override OperationMode MainOperation => OperationMode.ListFileVersions;
        // Set by the operation
        public IPaginatedResults<IListFileVersion> FileVersions { get; set; } = null!;
    }

    internal sealed record SearchFileVersion(long FileId, long Version, DateTime Time, string Path, long Size, bool IsDirectory, bool IsSymlink, DateTime LastModified, Range MatchedPathRange, Dictionary<string, string?>? Metadata, string? Hash = null, string? MetadataHash = null) : ISearchFileVersion;

    internal class SearchFilesResults : BasicResults, ISearchFilesResults
    {
        public override OperationMode MainOperation => OperationMode.SearchFiles;
        // Set by the operation
        public IPaginatedResults<ISearchFileVersion> FileVersions { get; set; } = null!;
        // Set by the operation
        public Dictionary<string, Dictionary<string, string?>> ParentMetadata { get; set; } = null!;
    }


    internal class ListResults : BasicResults, IListResults
    {
        // Set by SetResult
        private IEnumerable<IListResultFileset> m_filesets = null!;
        private IEnumerable<IListResultFile>? m_files;
        public bool EncryptedFiles { get; set; }

        public void SetResult(IEnumerable<IListResultFileset> filesets, IEnumerable<IListResultFile>? files)
        {
            m_filesets = filesets;
            m_files = files;
        }

        public IEnumerable<IListResultFileset> Filesets { get { return m_filesets; } }
        // Null when only the filesets are listed; the result sent over IPC has an empty list then
        public IEnumerable<IListResultFile> Files { get { return m_files!; } }

        public override OperationMode MainOperation { get { return OperationMode.List; } }
    }

    internal class ListAffectedResults : BasicResults, IListAffectedResults
    {
        // Set by SetResult
        private IEnumerable<IListResultFileset> m_filesets = null!;
        private IEnumerable<IListResultFile> m_files = null!;
        private IEnumerable<IListResultRemoteLog> m_logs = null!;
        private IEnumerable<IListResultRemoteVolume> m_volumes = null!;

        public void SetResult(IEnumerable<IListResultFileset> filesets, IEnumerable<IListResultFile> files, IEnumerable<IListResultRemoteLog> logs, IEnumerable<IListResultRemoteVolume> volumes)
        {
            m_filesets = filesets;
            m_files = files;
            m_logs = logs;
            m_volumes = volumes;
        }

        public IEnumerable<IListResultFileset> Filesets { get { return m_filesets; } }
        public IEnumerable<IListResultFile> Files { get { return m_files; } }
        public IEnumerable<IListResultRemoteLog> LogMessages { get { return m_logs; } }
        public IEnumerable<IListResultRemoteVolume> RemoteVolumes { get { return m_volumes; } }

        public override OperationMode MainOperation { get { return OperationMode.ListAffected; } }
    }

    /// <summary>
    /// A remote volume that a restore reads
    /// </summary>
    /// <param name="Name">The name of the remote volume</param>
    /// <param name="Size">The size of the remote volume, or -1 if it is not known</param>
    internal sealed record ListRestoreVolume(string Name, long Size) : IListRestoreVolume;

    internal class ListRestoreVolumesResults : BasicResults, IListRestoreVolumesResults
    {
        public IEnumerable<IListRestoreVolume> Volumes { get; set; } = [];
        public long FileCount { get; set; }
        public long FileSize { get; set; }

        public override OperationMode MainOperation { get { return OperationMode.ListRestoreVolumes; } }
    }

    /// <summary>
    /// A remote volume that a restore reads, with whether it can be read now
    /// </summary>
    /// <param name="Name">The name of the remote volume</param>
    /// <param name="Size">The size of the remote volume, or -1 if it is not known</param>
    /// <param name="State">Whether the volume can be read, after any request made</param>
    /// <param name="Requested">Whether the volume was asked to be brought back</param>
    internal sealed record UnfreezeVolume(string Name, long Size, ArchiveRestoreState State, bool Requested) : IUnfreezeVolume;

    internal class UnfreezeResults : BasicResults, IUnfreezeResults
    {
        public IEnumerable<IUnfreezeVolume> Volumes { get; set; } = [];
        public long FileCount { get; set; }
        public long FileSize { get; set; }

        public override OperationMode MainOperation { get { return OperationMode.Unfreeze; } }
    }

    internal class DeleteResults : BasicResults, IDeleteResults
    {
        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<Tuple<long, DateTime>>? DeletedSets { get; private set; }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int DeletedSetsActualLength { get { return DeletedSets == null ? 0 : DeletedSets.Count(); } }

        [JsonProperty(PropertyName = "DeletedSets")]
        [JsonPropertyName("DeletedSets")]
        public IEnumerable<Tuple<long, DateTime>>? LimitedDeletedSets { get { return DeletedSets?.Take(SERIALIZATION_LIMIT); } }

        public bool Dryrun { get; private set; }

        public void SetResults(IEnumerable<Tuple<long, DateTime>> deletedSets, bool dryrun)
        {
            EndTime = DateTime.UtcNow;
            DeletedSets = deletedSets;
            Dryrun = dryrun;
        }

        public override OperationMode MainOperation { get { return OperationMode.Delete; } }

        public DeleteResults() : base() { }
        public DeleteResults(BasicResults p) : base(p) { }

        private ICompactResults? m_compactResults;

        public ICompactResults? CompactResults
        {
            get
            {
                if (m_parent != null && this.m_parent is BackupResults results)
                    return results.CompactResults;

                return m_compactResults;
            }
            internal set
            {
                if (m_parent != null && this.m_parent is BackupResults results)
                    results.CompactResults = value;

                m_compactResults = value;
            }
        }
    }

    internal class RecreateDatabaseResults : BasicResults, IRecreateDatabaseResults
    {
        public override OperationMode MainOperation { get { return OperationMode.Repair; } }

        public RecreateDatabaseResults() : base() { }
        public RecreateDatabaseResults(BasicResults p) : base(p) { }
    }

    internal class CreateLogDatabaseResults : BasicResults, ICreateLogDatabaseResults
    {
        public override OperationMode MainOperation { get { return OperationMode.CreateLogDb; } }
        public string? TargetPath { get; internal set; }
    }

    internal class RestoreControlFilesResults : BasicResults, IRestoreControlFilesResults
    {
        // Set by the operation
        public IEnumerable<string> Files { get; private set; } = null!;

        public override OperationMode MainOperation { get { return OperationMode.RestoreControlfiles; } }
        public void SetResult(IEnumerable<string> files) { this.Files = files; }
    }

    internal class ListRemoteResults : BasicResults, IListRemoteResults
    {
        // Set by the operation
        public IEnumerable<IFileEntry> Files { get; private set; } = null!;

        public override OperationMode MainOperation { get { return OperationMode.ListRemote; } }
        public void SetResult(IEnumerable<IFileEntry> files) { this.Files = files; }
    }

    internal class SetLockResults : BasicResults, ISetLockResults
    {
        public override OperationMode MainOperation => OperationMode.SetLock;

        public long VolumesRead { get; internal set; }
        public long VolumesUpdated { get; internal set; }

        public SetLockResults() : base() { }
        public SetLockResults(BasicResults p) : base(p) { }
    }

    internal class ReadLockInfoResults : BasicResults, IReadLockInfoResults
    {
        public override OperationMode MainOperation => OperationMode.ReadLockInfo;

        public long VolumesRead { get; internal set; }
        public long VolumesUpdated { get; internal set; }

        public ReadLockInfoResults() : base() { }
        public ReadLockInfoResults(BasicResults p) : base(p) { }
    }

    internal class RepairResults : BasicResults, IRepairResults
    {
        public override OperationMode MainOperation { get { return OperationMode.Repair; } }

        public RepairResults() : base() { }
        public RepairResults(BasicResults p) : base(p) { }
        public IRecreateDatabaseResults? RecreateDatabaseResults { get; internal set; }

        /// <summary>
        /// Set once the repair has analysed the list of remote files, so the backend statistics describe the destination
        /// </summary>
        internal bool DestinationAnalysed { get; set; }

        /// <summary>
        /// The backend statistics, once they describe the destination; before that, the counts of the destination are not known
        /// </summary>
        IBackendStatstics? IBackendStatsticsReporter.BackendStatistics => DestinationAnalysed ? BackendStatistics : null;

        public override ParsedResultType ParsedResult
        {
            get
            {
                if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Fatal) ||
                    Fatal)
                {
                    return ParsedResultType.Fatal;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Error) ||
                    (Errors != null && Errors.Any()))
                {
                    return ParsedResultType.Error;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Warning) ||
                         (Warnings != null && Warnings.Any()))
                {
                    return ParsedResultType.Warning;
                }
                else
                {
                    return ParsedResultType.Success;
                }
            }
        }
    }

    internal class CompactResults : BasicResults, ICompactResults, IResultsWithVacuum
    {
        public long DeletedFileCount { get; internal set; }
        public long DownloadedFileCount { get; internal set; }
        public long UploadedFileCount { get; internal set; }
        public long DeletedFileSize { get; internal set; }
        public long DownloadedFileSize { get; internal set; }
        public long UploadedFileSize { get; internal set; }
        public bool Dryrun { get; internal set; }

        public IVacuumResults? VacuumResults { get; set; }

        public override OperationMode MainOperation { get { return OperationMode.Compact; } }

        public CompactResults() : base() { }
        public CompactResults(BasicResults p) : base(p) { }
    }

    /// <summary>
    /// Results from a remote synchronization operation to a single destination.
    /// </summary>
    internal class RemoteSynchronizationResults : BasicResults, IRemoteSynchronizationResults
    {
        /// <summary>
        /// The destination URL or identifier.
        /// </summary>
        public string Destination { get; internal set; } = "";

        /// <summary>
        /// Number of files deleted from the destination.
        /// </summary>
        public long DeletedFileCount { get; internal set; }

        /// <summary>
        /// Number of files renamed at the destination (retention mode).
        /// </summary>
        public long RenamedFileCount { get; internal set; }

        /// <summary>
        /// Number of files copied to the destination.
        /// </summary>
        public long CopiedFileCount { get; internal set; }

        /// <summary>
        /// Number of files verified at the destination.
        /// </summary>
        public long VerifiedFileCount { get; internal set; }

        /// <summary>
        /// Number of files that failed verification.
        /// </summary>
        public long FailedVerificationCount { get; internal set; }

        /// <summary>
        /// Total size of files copied in bytes.
        /// </summary>
        public long CopiedFileSize { get; internal set; }

        public override OperationMode MainOperation { get { return OperationMode.RemoteSynchronization; } }

        public RemoteSynchronizationResults() : base() { }
        public RemoteSynchronizationResults(BasicResults p) : base(p) { }
    }

    internal class ListChangesResults : BasicResults, IListChangesResults
    {
        public override OperationMode MainOperation { get { return OperationMode.ListChanges; } }

        public DateTime BaseVersionTimestamp { get; internal set; }
        public DateTime CompareVersionTimestamp { get; internal set; }
        public long BaseVersionIndex { get; internal set; }
        public long CompareVersionIndex { get; internal set; }

        public IEnumerable<Tuple<ListChangesChangeType, ListChangesElementType, string>>? ChangeDetails { get; internal set; }

        public long AddedFolders { get; internal set; }
        public long AddedSymlinks { get; internal set; }
        public long AddedFiles { get; internal set; }

        public long DeletedFolders { get; internal set; }
        public long DeletedSymlinks { get; internal set; }
        public long DeletedFiles { get; internal set; }

        public long ModifiedFolders { get; internal set; }
        public long ModifiedSymlinks { get; internal set; }
        public long ModifiedFiles { get; internal set; }

        public long PreviousSize { get; internal set; }
        public long CurrentSize { get; internal set; }

        public long AddedSize { get; internal set; }
        public long DeletedSize { get; internal set; }

        public void SetResult(
            DateTime baseVersionTime, long baseVersionIndex, DateTime compareVersionTime, long compareVersionIndex,
            long addedFolders, long addedSymlinks, long addedFiles,
            long deletedFolders, long deletedSymlinks, long deletedFiles,
            long modifiedFolders, long modifiedSymlinks, long modifiedFiles,
            long addedSize, long deletedSize, long previousSize, long currentSize,
            IEnumerable<Tuple<ListChangesChangeType, ListChangesElementType, string>>? changeDetails
        )
        {
            this.BaseVersionTimestamp = baseVersionTime;
            this.BaseVersionIndex = baseVersionIndex;
            this.CompareVersionTimestamp = compareVersionTime;
            this.CompareVersionIndex = compareVersionIndex;

            this.AddedFolders = addedFolders;
            this.AddedSymlinks = addedSymlinks;
            this.AddedFiles = addedFiles;

            this.DeletedFolders = deletedFolders;
            this.DeletedSymlinks = deletedSymlinks;
            this.DeletedFiles = deletedFiles;

            this.ModifiedFolders = modifiedFolders;
            this.ModifiedSymlinks = modifiedSymlinks;
            this.ModifiedFiles = modifiedFiles;

            this.AddedSize = addedSize;
            this.DeletedSize = deletedSize;

            this.PreviousSize = previousSize;
            this.CurrentSize = currentSize;

            this.ChangeDetails = changeDetails;
        }
    }

    internal class TestResults : BasicResults, ITestResults
    {
        public TestResults() : base() { }
        public TestResults(BasicResults p) : base(p) { }

        public override OperationMode MainOperation { get { return OperationMode.Test; } }

        private readonly List<KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>>> m_verifications = new List<KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>>>();
        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>>> Verifications { get { return m_verifications; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int VerificationsActualLength { get { return Verifications == null ? 0 : Verifications.Count(); } }

        [JsonProperty(PropertyName = "Verifications")]
        [JsonPropertyName("Verifications")]
        public IEnumerable<KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>>> LimitedVerifications { get { return Verifications.Take(SERIALIZATION_LIMIT); } }

        public KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>> AddResult(string volume, IEnumerable<KeyValuePair<TestEntryStatus, string>> changes)
        {
            var res = new KeyValuePair<string, IEnumerable<KeyValuePair<TestEntryStatus, string>>>(volume, changes);
            m_verifications.Add(res);
            return res;
        }

        public void RemoveResult(string volume)
        {
            var item = m_verifications.FirstOrDefault(x => x.Key == volume);
            if (item.Key == volume)
                m_verifications.Remove(item);
        }
    }

    /// <summary>
    /// A file that failed verification during a restore test.
    /// </summary>
    internal sealed record RestoreTestFailure(string Path, RestoreTestFailureReason Reason, string Expected, string Actual) : IRestoreTestFailure;

    /// <summary>
    /// A difference between the backup and the live source found during a restore test.
    /// </summary>
    internal sealed record RestoreTestSourceDifference(string Path, string Reason, string Expected, string Actual) : IRestoreTestSourceDifference;

    /// <summary>
    /// The budget state of a restore test.
    /// </summary>
    internal sealed class RestoreTestBudget : IRestoreTestBudget
    {
        public bool Exceeded { get; internal set; }
        public RestoreTestBudgetReason Reason { get; internal set; } = RestoreTestBudgetReason.None;
    }

    internal class RestoreTestResults : BasicResults, IRestoreTestResults
    {
        public RestoreTestResults() : base() { }
        public RestoreTestResults(BasicResults p) : base(p) { }

        /// <summary>
        /// A restore test after a backup is reported on its own, so its warnings and errors stay here
        /// </summary>
        protected override bool ForwardsMessagesToParent => false;

        public override OperationMode MainOperation { get { return OperationMode.RestoreTest; } }

        public RestoreTestMode Mode { get; internal set; }
        /// <summary>
        /// The backup version that was tested. This hides the software version
        /// reported by the base class, as the backup version is what matters here.
        /// </summary>
        public new long Version { get; internal set; }
        public int Seed { get; internal set; }
        public long FilesTested { get; internal set; }
        public long FilesPassed { get; internal set; }
        public long FilesFailed { get; internal set; }
        public long FilesSkipped { get; internal set; }
        public long BytesRestored { get; internal set; }
        public long DiskImagesTested { get; internal set; }
        public long DiskImagesFailed { get; internal set; }
        public long DiskImagesSkipped { get; internal set; }
        public long BytesDownloaded { get; internal set; }
        public long RemoteVolumesDownloaded { get; internal set; }
        public bool DatabaseRecreated { get; internal set; }
        public IRecreateDatabaseResults? RecreateDatabaseResults { get; internal set; }
        public IRestoreResults? RestoreResults { get; internal set; }

        private readonly List<IRestoreTestFailure> m_failures = new List<IRestoreTestFailure>();
        private readonly List<IRestoreTestSourceDifference> m_sourceDifferences = new List<IRestoreTestSourceDifference>();

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<IRestoreTestFailure> Failures { get { return m_failures; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int FailuresActualLength { get { return m_failures.Count; } }

        [JsonProperty(PropertyName = "Failures")]
        [JsonPropertyName("Failures")]
        public IEnumerable<IRestoreTestFailure> LimitedFailures { get { return m_failures.Take(SERIALIZATION_LIMIT); } }

        [System.Text.Json.Serialization.JsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        public IEnumerable<IRestoreTestSourceDifference> SourceDifferences { get { return m_sourceDifferences; } }

        // ReSharper disable once UnusedMember.Global
        // This is referenced in the logs.
        public int SourceDifferencesActualLength { get { return m_sourceDifferences.Count; } }

        [JsonProperty(PropertyName = "SourceDifferences")]
        [JsonPropertyName("SourceDifferences")]
        public IEnumerable<IRestoreTestSourceDifference> LimitedSourceDifferences { get { return m_sourceDifferences.Take(SERIALIZATION_LIMIT); } }

        public IRestoreTestBudget Budget { get; } = new RestoreTestBudget();

        internal void AddFailure(string path, RestoreTestFailureReason reason, string expected, string actual)
            => m_failures.Add(new RestoreTestFailure(path, reason, expected, actual));

        internal void AddSourceDifference(string path, string reason, string expected, string actual)
            => m_sourceDifferences.Add(new RestoreTestSourceDifference(path, reason, expected, actual));

        internal void SetBudgetExceeded(RestoreTestBudgetReason reason)
        {
            var budget = (RestoreTestBudget)Budget;
            budget.Exceeded = true;
            budget.Reason = reason;
        }

        public override ParsedResultType ParsedResult
        {
            get
            {
                if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Fatal) ||
                    (RestoreResults != null && RestoreResults.ParsedResult == ParsedResultType.Fatal) ||
                    Fatal)
                {
                    return ParsedResultType.Fatal;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Error) ||
                    (RestoreResults != null && RestoreResults.ParsedResult == ParsedResultType.Error) ||
                    FilesFailed > 0 || DiskImagesFailed > 0 || Budget.Exceeded ||
                    (Errors != null && Errors.Any()))
                {
                    return ParsedResultType.Error;
                }
                else if ((RecreateDatabaseResults != null && RecreateDatabaseResults.ParsedResult == ParsedResultType.Warning) ||
                         (RestoreResults != null && RestoreResults.ParsedResult == ParsedResultType.Warning) ||
                         FilesSkipped > 0 || DiskImagesSkipped > 0 || m_sourceDifferences.Count > 0 ||
                         (Warnings != null && Warnings.Any()))
                {
                    return ParsedResultType.Warning;
                }
                else
                {
                    return ParsedResultType.Success;
                }
            }
        }
    }

    internal sealed record FileExtensionSummary(string Extension, long FileCount, long FileSize) : IFileExtensionSummary;

    internal class TestFilterResults : BasicResults, ITestFilterResults
    {
        private readonly Dictionary<string, (long Count, long Size)> m_extensions = new(StringComparer.Ordinal);

        public long FileCount { get; set; }
        public long FileSize { get; set; }
        public override OperationMode MainOperation { get { return OperationMode.TestFilters; } }

        public IEnumerable<IFileExtensionSummary> FileExtensions
            => m_extensions
                .Select(x => new FileExtensionSummary(x.Key, x.Value.Count, x.Value.Size))
                .OrderByDescending(x => x.FileSize)
                .ThenByDescending(x => x.FileCount)
                .ThenBy(x => x.Extension, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Adds a counted file to the total of its extension
        /// </summary>
        /// <param name="path">The path of the file</param>
        /// <param name="size">The size of the file, or a negative number if it could not be read</param>
        public void AddFileExtension(string path, long size)
        {
            var extension = GetExtension(path);
            m_extensions.TryGetValue(extension, out var total);
            m_extensions[extension] = (total.Count + 1, total.Size + Math.Max(0, size));
        }

        /// <summary>
        /// Gets the extension of a file in lower case, with the dot. A name that only starts with a dot,
        /// such as .bashrc, has no extension.
        /// </summary>
        /// <param name="path">The path of the file</param>
        /// <returns>The extension, or an empty string</returns>
        internal static string GetExtension(string path)
        {
            var name = System.IO.Path.GetFileName(path);
            var dot = name.LastIndexOf('.');
            return dot <= 0 || dot == name.Length - 1
                ? string.Empty
                : name.Substring(dot).ToLowerInvariant();
        }
    }

    internal class SystemInfoResults : BasicResults, ISystemInfoResults
    {
        public override OperationMode MainOperation { get { return OperationMode.SystemInfo; } }
        // Set by the operation
        public IEnumerable<string> Lines { get; set; } = null!;
    }

    internal class PurgeFilesResults : BasicResults, IPurgeFilesResults
    {
        public PurgeFilesResults() : base() { }
        public PurgeFilesResults(BasicResults p) : base(p) { }

        public override OperationMode MainOperation { get { return OperationMode.PurgeFiles; } }
        public long RemovedFileCount { get; set; }
        public long RemovedFileSize { get; set; }
        public long RewrittenFileLists { get; set; }
        public long UpdatedFileCount { get; set; }

        public ICompactResults? CompactResults { get; set; }
    }

    internal class ListBrokenFilesResults : BasicResults, IListBrokenFilesResults
    {
        public override OperationMode MainOperation { get { return OperationMode.ListBrokenFiles; } }
        // Set by the operation
        public IEnumerable<Tuple<long, DateTime, IEnumerable<Tuple<string, long>>>> BrokenFiles { get; set; } = null!;
    }

    internal class PurgeBrokenFilesResults : BasicResults, IPurgeBrokenFilesResults
    {
        public override OperationMode MainOperation { get { return OperationMode.PurgeBrokenFiles; } }
        public IPurgeFilesResults? PurgeResults { get; set; }
        public IDeleteResults? DeleteResults { get; set; }
    }

    internal class SendMailResults : BasicResults, ISendMailResults
    {
        public override OperationMode MainOperation { get { return OperationMode.SendMail; } }
        // Set by the operation
        public IEnumerable<string> Lines { get; set; } = null!;
    }

    internal class VacuumResults : BasicResults, IVacuumResults
    {
        public VacuumResults() : base() { }
        public VacuumResults(BasicResults p) : base(p) { }

        public override OperationMode MainOperation { get { return OperationMode.Vacuum; } }
    }

    internal class SyncResults : BasicResults, ISyncResults
    {
        public SyncResults() : base() { }
        public SyncResults(BasicResults p) : base(p) { }

        public override OperationMode MainOperation { get { return OperationMode.Sync; } }

        /// <inheritdoc/>
        public long FoldersCreated { get; internal set; }
        /// <inheritdoc/>
        public long FoldersDeleted { get; internal set; }
        /// <inheritdoc/>
        public long FilesUploaded { get; internal set; }
        /// <inheritdoc/>
        public long UnchangedFiles { get; internal set; }
        /// <inheritdoc/>
        public long FilesDeleted { get; internal set; }
        /// <inheritdoc/>
        public long SourceFiles { get; internal set; }
        /// <inheritdoc/>
        public long SizeOfSourceFiles { get; internal set; }
        /// <inheritdoc/>
        public long SizeOfUploadedFiles { get; internal set; }
        /// <inheritdoc/>
        public long SizeOfDeletedFiles { get; internal set; }
    }
}
