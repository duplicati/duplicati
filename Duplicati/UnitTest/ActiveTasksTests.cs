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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Endpoints.V1.Backup;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Program = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the controls meant for every running task reach each of them, so they keep working
/// once more than one task can run at a time
/// </summary>
[TestFixture]
public class ActiveTasksTests
{
    /// <summary>
    /// A task that records the controls it gets
    /// </summary>
    private sealed class RecordingTask(long taskId) : IQueuedTask
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public long TaskID => taskId;
        public string? BackupID => taskId.ToString();
        public Duplicati.Server.Serialization.DuplicatiOperation Operation => Duplicati.Server.Serialization.DuplicatiOperation.BackupOrSync;
        public Func<Task>? OnStarting { get; set; }
        public Func<Exception?, Task>? OnFinished { get; set; }
        public DateTime? TaskStarted { get; set; }
        public DateTime? TaskFinished { get; set; }

        public Task UpdateThrottleSpeedsAsync(string? uploadSpeed, string? downloadSpeed)
        {
            Calls.Enqueue($"throttle {uploadSpeed}");
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Calls.Enqueue("stop");
            return Task.CompletedTask;
        }

        public Task AbortAsync()
        {
            Calls.Enqueue("abort");
            return Task.CompletedTask;
        }

        public Task PauseAsync(bool alsoTransfers)
        {
            Calls.Enqueue("pause");
            return Task.CompletedTask;
        }

        public Task ResumeAsync()
        {
            Calls.Enqueue("resume");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A queue that runs the given tasks at once. The current task is the first of them,
    /// as code that only knows of one task would see it.
    /// </summary>
    private sealed class TwoTaskQueueRunnerService(params IQueuedTask[] active) : IQueueRunnerService
    {
        /// <summary>
        /// True when the queue's slot is empty and the tasks only run side by side
        /// </summary>
        public bool SlotIsEmpty { get; init; }

        public IReadOnlyList<IQueuedTask> GetActiveTasks() => active;
        public IQueuedTask? GetCurrentTask() => SlotIsEmpty || active.Length == 0 ? null : active[0];
        public List<IQueuedTask> GetCurrentTasks() => new();
        public bool GetIsActive() => active.Length > 0;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => 0;
        public long AddTask(IQueuedTask task, bool skipQueue) => 0;
        public void Terminate(bool wait) { }
        public void Resume() { }
        public void Pause() { }
        public IList<Tuple<long, string?>> GetQueueWithIds() => new List<Tuple<long, string?>>();
        public void CancelCurrentTaskLockWait(long taskID) { }
        public Task<IList<IQueuedTask>> RemoveWaitingTasksAsync() => Task.FromResult<IList<IQueuedTask>>([]);
        public Task<bool> RemoveWaitingTaskAsync(long taskId) => Task.FromResult(false);
        public bool MoveWaitingTask(long taskId, int position) => false;
        public Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task) => Task.FromResult<IBasicResults?>(null);
    }

    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-active-tasks-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Dispose();
        try
        {
            if (Directory.Exists(_tempDataFolder))
                Directory.Delete(_tempDataFolder, true);
        }
        catch
        {
        }
    }

    [Test]
    public void ANewSpeedLimitReachesEveryRunningTask()
    {
        var first = new RecordingTask(1);
        var second = new RecordingTask(2);
        _connection.SetServiceProvider(new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(new NotificationUpdateService())
            .AddSingleton(new EventPollNotify())
            .AddSingleton<IQueueRunnerService>(new TwoTaskQueueRunnerService(first, second))
            .AddSingleton(new LiveControls(_connection))
            .BuildServiceProvider());

        _connection.ApplicationSettings.UploadSpeedLimit = "1MB";

        Assert.That(first.Calls, Does.Contain("throttle 1MB"), "The first task should get the new limit.");
        Assert.That(second.Calls, Does.Contain("throttle 1MB"), "The second task should get the new limit.");
    }

    [Test]
    public void APauseAndAResumeReachEveryRunningTask()
    {
        var first = new RecordingTask(1);
        var second = new RecordingTask(2);
        var queue = new TwoTaskQueueRunnerService(first, second);

        Program.LiveControl_StateChanged(queue, _connection, new EventPollNotify(), null!, new LiveControls.LiveControlEvent
        {
            State = LiveControls.LiveControlState.Paused,
            TransfersPaused = true,
            WaitTimeExpiration = DateTime.UtcNow.AddMinutes(5)
        });
        Program.LiveControl_StateChanged(queue, _connection, new EventPollNotify(), null!, new LiveControls.LiveControlEvent
        {
            State = LiveControls.LiveControlState.Running,
            TransfersPaused = false,
            WaitTimeExpiration = DateTime.UtcNow
        });

        Assert.That(first.Calls, Is.EqualTo(new[] { "pause", "resume" }), "The first task should be paused and resumed.");
        Assert.That(second.Calls, Is.EqualTo(new[] { "pause", "resume" }), "The second task should be paused and resumed.");
    }

    [Test]
    public async Task StoppingAndAbortingFindEveryRunningTaskAsync()
    {
        var first = new RecordingTask(1);
        var second = new RecordingTask(2);
        var service = new TaskQueueService(new TwoTaskQueueRunnerService(first, second));

        await service.StopTaskAsync(2);
        await service.AbortTaskAsync(2);

        Assert.That(second.Calls, Is.EqualTo(new[] { "stop", "abort" }), "The second running task should be stopped and aborted.");
        Assert.That(first.Calls, Is.Empty, "The other running task should not be touched.");
    }

    [Test]
    public async Task StoppingAllTasksStopsEveryRunningTaskAsync()
    {
        var first = new RecordingTask(1);
        var second = new RecordingTask(2);
        var service = new TaskQueueService(new TwoTaskQueueRunnerService(first, second));

        await service.StopAllTasksAsync(false);

        Assert.That(first.Calls, Is.EqualTo(new[] { "stop" }), "The first task should be stopped.");
        Assert.That(second.Calls, Is.EqualTo(new[] { "stop" }), "The second task should be stopped.");
    }

    [Test]
    public void EveryRunningTaskIsReportedAsRunning()
    {
        var first = new RecordingTask(1);
        var second = new RecordingTask(2);
        var service = new TaskQueueService(new TwoTaskQueueRunnerService(first, second));

        Assert.That(service.GetTaskInfo(2).Status, Is.EqualTo("Running"), "The task info should show the second task as running.");
        Assert.That(service.GetTaskQueue().Select(x => (x.ID, x.Status)),
            Is.EqualTo(new[] { (1L, "Running"), (2L, "Running") }), "The queue should list both tasks as running.");
        Assert.That(service.GetTaskQueueDetails().Select(x => (x.TaskID, x.Status)),
            Is.EqualTo(new[] { (1L, "Running"), (2L, "Running") }), "The queue details should list both tasks as running.");
    }

    /// <summary>
    /// A backup with the ID of the second running task, which code that only knows of one task does not see as running
    /// </summary>
    private static Duplicati.Server.Database.Backup SecondBackup() => new() { ID = "2", Name = "second", TargetURL = "file:///tmp/x" };

    [Test]
    public void ABackupOfAnyRunningTaskIsActive()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(1), new RecordingTask(2));

        Assert.That(BackupGet.ExecuteGetIsActive(queue, SecondBackup()).Active, Is.True, "The second running backup should be reported as active.");
    }

    [Test]
    public void StartingABackupThatRunsReturnsTheRunningTask()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(1), new RecordingTask(2));
        var service = new BackupTaskService(_connection, null!, queue);

        var started = service.StartBackup(SecondBackup(), false);

        Assert.That((started.TaskID, started.AlreadyQueued), Is.EqualTo((2L, true)), "Starting a backup that runs should return its task.");
    }

    [Test]
    public void TheDestinationsOfAnyRunningBackupCannotBeSwapped()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(1), new RecordingTask(2));

        Assert.Throws<ConflictException>(() => BackupPost.ExecuteMakePrimary(SecondBackup(), _connection, queue, null),
            "The destinations of the second running backup should not be swapped.");
    }

    [Test]
    public void DeletingAnyRunningBackupWithoutForceIsRefused()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(1), new RecordingTask(2));

        var result = BackupPutDelete.ExecuteDelete(SecondBackup(), null!, queue, new LiveControls(_connection), false, false, false, null);

        Assert.That((result.Status, result.Reason, result.ID), Is.EqualTo(("failed", "backup-in-progress", (long?)2)),
            "Deleting the second running backup should be refused.");
    }

    /// <summary>
    /// A progress report for a task
    /// </summary>
    private sealed class TaskProgress(long taskId) : IProgressEventData
    {
        public string? BackupID => taskId.ToString();
        public long TaskID => taskId;
        public string BackendAction => "";
        public string? BackendPath => null;
        public long BackendFileSize => 0;
        public long BackendFileProgress => 0;
        public long BackendSpeed => 0;
        public bool BackendIsBlocking => false;
        public string? CurrentFilename => null;
        public long CurrentFilesize => 0;
        public long CurrentFileoffset => 0;
        public bool CurrentFilecomplete => false;
        public string Phase => "Backup_ProcessingFiles";
        public float OverallProgress => 0.5f;
        public long ProcessedFileCount => 0;
        public long ProcessedFileSize => 0;
        public long TotalFileCount => 0;
        public long TotalFileSize => 0;
        public bool StillCounting => false;
        public ActiveTransfer[]? ActiveTransfers => null;
        public int RemoteSyncDestinationIndex => 0;
        public int RemoteSyncDestinationCount => 0;
        public TimeSpan? EstimatedTimeToCompletion => null;
    }

    private sealed class ProgressProvider(long taskId) : IProgressStateProviderService
    {
        public Func<IProgressEventData>? GenerateProgressState { get; set; } = () => new TaskProgress(taskId);
    }

    private sealed class NoSampler : ISystemResourceSampler
    {
        public SystemStatusMachineDto SampleMachine() => null!;
        public IEnumerable<SystemStatusProcessDto> SampleProcesses() => [];
    }

    [Test]
    public void TheProgressOfATaskRunningSideBySideIsReported()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(2)) { SlotIsEmpty = true };
        var service = new SystemStatusService(new NoSampler(), new ProgressProvider(2), queue, new TaskQueueService(queue));

        Assert.That(service.GetSystemStatus().Progress?.TaskID, Is.EqualTo(2), "The progress of the running task should be reported.");
    }

    [Test]
    public void ATaskRunningSideBySideIsShownAsTheActiveTask()
    {
        var queue = new TwoTaskQueueRunnerService(new RecordingTask(2)) { SlotIsEmpty = true };
        var service = new StatusService(new LiveControls(_connection), null!, null!, queue, null!, null!, null!, null!, null!);

        Assert.That(service.GetActiveTaskInfo(), Is.EqualTo(new Tuple<long, string?>(2, "2")), "The running task should be the active task.");
        Assert.That(service.MapStateToIcon(), Is.EqualTo(SuggestedStatusIcon.Active), "The icon should show a running task.");
    }
}
