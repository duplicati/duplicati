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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The task state the server reports through <c>GET /api/v1/task/{id}</c>. The queue runner
/// stamps <c>TaskFinished</c> before it clears the current task, so for a moment a task is
/// both current and finished; a client that stops waiting on <c>TaskFinished</c> - the web
/// UI does - must see the outcome then, not "Running".
/// </summary>
[TestFixture]
[Category("TaskQueue")]
public class TaskQueueServiceTests
{
    private sealed class MockQueueRunnerService : IQueueRunnerService
    {
        public IQueuedTask? CurrentTask { get; set; }
        public List<IQueuedTask> QueuedTasks { get; set; } = new();
        public Dictionary<long, CachedTaskResult> Results { get; } = new();
        public List<string> Calls { get; } = new();

        public IQueuedTask? GetCurrentTask() => CurrentTask;
        // A copy, as the runner gives
        public List<IQueuedTask> GetCurrentTasks() => [.. QueuedTasks];
        public bool GetIsActive() => CurrentTask != null;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => Results.TryGetValue(taskID, out var r) ? r : null;
        public long AddTask(IQueuedTask task) => 0;
        public long AddTask(IQueuedTask task, bool skipQueue) => 0;
        public void Terminate(bool wait) { }
        public void Resume() { }
        public void Pause() { }
        public IList<Tuple<long, string?>> GetQueueWithIds() => new List<Tuple<long, string?>>();
        public void CancelCurrentTaskLockWait(long taskID) { }
        public Task<IList<IQueuedTask>> RemoveWaitingTasksAsync()
        {
            Calls.Add("remove waiting");
            IList<IQueuedTask> removed = [.. QueuedTasks];
            QueuedTasks.Clear();
            return Task.FromResult(removed);
        }
        public Task<bool> RemoveWaitingTaskAsync(long taskId)
        {
            Calls.Add($"remove waiting {taskId}");
            return Task.FromResult(QueuedTasks.RemoveAll(x => x.TaskID == taskId) > 0);
        }
        public bool MoveWaitingTask(long taskId, int position)
        {
            Calls.Add($"move waiting {taskId} to {position}");
            var index = QueuedTasks.FindIndex(x => x.TaskID == taskId);
            if (index < 0)
                return false;
            var task = QueuedTasks[index];
            QueuedTasks.RemoveAt(index);
            QueuedTasks.Insert(Math.Min(position, QueuedTasks.Count), task);
            return true;
        }
        public Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task) => Task.FromResult<IBasicResults?>(null);
    }

    private sealed class MockQueuedTask : IQueuedTask
    {
        public long TaskID { get; set; }
        public string? BackupID { get; set; }
        public DuplicatiOperation Operation { get; set; }
        public Func<Task>? OnStarting { get; set; }
        public Func<Exception?, Task>? OnFinished { get; set; }
        public DateTime? TaskStarted { get; set; }
        public DateTime? TaskFinished { get; set; }
        public List<string>? Calls { get; set; }

        public int ThrottleShares { get; set; } = 1;
        public Task UpdateThrottleSpeedsAsync(string? uploadSpeed, string? downloadSpeed) => Task.CompletedTask;
        public Task StopAsync() { Calls?.Add($"stop {TaskID}"); return Task.CompletedTask; }
        public Task AbortAsync() { Calls?.Add($"abort {TaskID}"); return Task.CompletedTask; }
        public Task PauseAsync(bool alsoTransfers) => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
    }

    private static readonly DateTime Started = new(2026, 9, 13, 4, 14, 47, DateTimeKind.Utc);
    private static readonly DateTime Finished = Started.AddMilliseconds(342);

    /// <summary>
    /// The window the runner leaves open: the task is still the current one, its TaskFinished
    /// is set, and its result is already cached. The state must carry the outcome, the way
    /// GetTaskQueue reports the same task, so a client that stops at TaskFinished sees a
    /// failure and its message.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void GetTaskInfo_CurrentTaskThatHasFinished_ReportsTheCachedOutcome(bool failed)
    {
        var runner = new MockQueueRunnerService();
        var task = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, TaskFinished = Finished };
        runner.CurrentTask = task;
        runner.Results[7] = new CachedTaskResult(7, "1", Started, Finished, failed ? new InvalidOperationException("The passphrase is wrong") : null, null, null, DuplicatiOperation.BackupOrSync, false);

        var state = new TaskQueueService(runner).GetTaskInfo(7);

        Assert.That(state.Status, Is.EqualTo(failed ? "Failed" : "Completed"), "A finished task must not be reported as running.");
        Assert.That(state.TaskStarted, Is.EqualTo(Started));
        Assert.That(state.TaskFinished, Is.EqualTo(Finished));
        Assert.That(state.ErrorMessage, Is.EqualTo(failed ? "The passphrase is wrong" : null));
        Assert.That(state.Exception, failed ? Does.Contain("InvalidOperationException") : Is.Null);
    }

    [Test]
    public void GetTaskInfo_CurrentTaskStillRunning_ReportsRunning()
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started };

        var state = new TaskQueueService(runner).GetTaskInfo(7);

        Assert.That(state.Status, Is.EqualTo("Running"));
        Assert.That(state.TaskStarted, Is.EqualTo(Started));
        Assert.That(state.TaskFinished, Is.Null);
        Assert.That(state.ErrorMessage, Is.Null);
    }

    /// <summary>
    /// The runner stamps a task that fails as finished before its failure is cached. Until the
    /// result is cached, the task is still running: without the result it would be reported as
    /// completed, and a client that stops at TaskFinished would take a failure for a success.
    /// </summary>
    [Test]
    public void GetTaskInfo_CurrentTaskFinishedWithoutCachedResult_ReportsRunning()
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, TaskFinished = Finished };
        var service = new TaskQueueService(runner);

        var state = service.GetTaskInfo(7);

        Assert.That(state.Status, Is.EqualTo("Running"));
        Assert.That(state.TaskFinished, Is.Null);
    }

    /// <summary>
    /// GetTaskQueue reports the same task the same way as GetTaskInfo.
    /// </summary>
    [Test]
    public void GetTaskQueue_CurrentTaskFinishedWithoutCachedResult_ReportsRunning()
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, TaskFinished = Finished };
        var service = new TaskQueueService(runner);

        var state = service.GetTaskQueue().Single();

        Assert.That(state.Status, Is.EqualTo("Running"));
        Assert.That(state.TaskFinished, Is.Null);
    }

    [Test]
    public void GetTaskInfo_QueuedTask_ReportsWaiting()
    {
        var runner = new MockQueueRunnerService();
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 7, BackupID = "1" });

        var state = new TaskQueueService(runner).GetTaskInfo(7);

        Assert.That(state.Status, Is.EqualTo("Waiting"));
        Assert.That(state.TaskStarted, Is.Null);
        Assert.That(state.TaskFinished, Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void GetTaskInfo_FinishedTaskNoLongerCurrent_ReportsFromTheCache(bool failed)
    {
        var runner = new MockQueueRunnerService();
        runner.Results[7] = new CachedTaskResult(7, "1", Started, Finished, failed ? new InvalidOperationException("The passphrase is wrong") : null, null, null, DuplicatiOperation.BackupOrSync, false);

        var state = new TaskQueueService(runner).GetTaskInfo(7);

        Assert.That(state.Status, Is.EqualTo(failed ? "Failed" : "Completed"));
        Assert.That(state.TaskFinished, Is.EqualTo(Finished));
        Assert.That(state.ErrorMessage, Is.EqualTo(failed ? "The passphrase is wrong" : null));
    }

    /// <summary>
    /// The queue listing (<c>GET /api/v1/tasks</c>) must say the same as the single-task
    /// state: the task at the front is running, the ones behind it are waiting.
    /// </summary>
    [Test]
    public void GetTaskQueue_QueuedTasksBehindTheRunningOne_ReportWaiting()
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started };
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2" });
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 9, BackupID = "1" });

        var queue = new TaskQueueService(runner).GetTaskQueue().ToList();

        Assert.That(queue.Select(x => x.ID), Is.EqualTo(new long[] { 7, 8, 9 }));
        Assert.That(queue.Select(x => x.Status), Is.EqualTo(new[] { "Running", "Waiting", "Waiting" }), "Only the task at the front is running; the rest have not started.");
        Assert.That(queue.Skip(1).Select(x => x.TaskStarted), Is.All.Null);
    }

    [Test]
    public void GetTaskQueue_NoCurrentTask_ReportsEveryQueuedTaskWaiting()
    {
        var runner = new MockQueueRunnerService();
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2" });
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 9, BackupID = "1" });

        var queue = new TaskQueueService(runner).GetTaskQueue().ToList();

        Assert.That(queue.Select(x => x.Status), Is.EqualTo(new[] { "Waiting", "Waiting" }), "Nothing is running, so nothing may be reported as running.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void GetTaskQueue_CurrentTaskThatHasFinished_ReportsTheCachedOutcome(bool failed)
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, TaskFinished = Finished };
        runner.Results[7] = new CachedTaskResult(7, "1", Started, Finished, failed ? new InvalidOperationException("The passphrase is wrong") : null, null, null, DuplicatiOperation.BackupOrSync, false);

        var state = new TaskQueueService(runner).GetTaskQueue().Single();

        Assert.That(state.Status, Is.EqualTo(failed ? "Failed" : "Completed"));
        Assert.That(state.TaskFinished, Is.EqualTo(Finished));
        Assert.That(state.ErrorMessage, Is.EqualTo(failed ? "The passphrase is wrong" : null));
    }

    /// <summary>
    /// The queue details used by the system status page list the running task first,
    /// followed by the waiting tasks, with the operation of each.
    /// </summary>
    [Test]
    public void GetTaskQueueDetails_ListsRunningTaskFirst()
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", Operation = DuplicatiOperation.BackupOrSync, TaskStarted = Started };
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2", Operation = DuplicatiOperation.Verify });

        var queue = new TaskQueueService(runner).GetTaskQueueDetails().ToList();

        Assert.That(queue.Select(x => x.TaskID), Is.EqualTo(new long[] { 7, 8 }));
        Assert.That(queue.Select(x => x.Status), Is.EqualTo(new[] { "Running", "Waiting" }));
        Assert.That(queue.Select(x => x.Operation), Is.EqualTo(new[] { "BackupOrSync", "Verify" }));
        Assert.That(queue[0].TaskStarted, Is.EqualTo(Started));
        Assert.That(queue[1].TaskStarted, Is.Null);
    }

    /// <summary>
    /// Stopping all tasks removes the waiting ones before it stops the running one, so none of
    /// them starts when the running one stops. A waiting task is not asked to stop, as a queued
    /// task ignores that.
    /// </summary>
    [TestCase(false, "stop 7")]
    [TestCase(true, "abort 7")]
    public async Task StopAllTasks_RemovesTheWaitingTasksBeforeStoppingTheRunningOne(bool abort, string expected)
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, Calls = runner.Calls };
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2", Calls = runner.Calls });
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 9, BackupID = "3", Calls = runner.Calls });

        await new TaskQueueService(runner).StopAllTasksAsync(abort);

        Assert.That(runner.Calls, Is.EqualTo(new[] { "remove waiting", expected }));
        Assert.That(runner.QueuedTasks, Is.Empty);
    }

    [Test]
    public async Task StopAllTasks_WithNothingRunning_RemovesTheWaitingTasks()
    {
        var runner = new MockQueueRunnerService();
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2", Calls = runner.Calls });

        await new TaskQueueService(runner).StopAllTasksAsync(false);

        Assert.That(runner.Calls, Is.EqualTo(new[] { "remove waiting" }));
        Assert.That(runner.QueuedTasks, Is.Empty);
    }

    /// <summary>
    /// Stopping or aborting a task that waits in the queue takes it out of the queue, and leaves
    /// the running task and the other waiting tasks alone (issue #3710)
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StopTask_WaitingTask_RemovesItFromTheQueue(bool abort)
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, Calls = runner.Calls };
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2", Calls = runner.Calls });
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 9, BackupID = "3", Calls = runner.Calls });
        var service = new TaskQueueService(runner);

        if (abort)
            await service.AbortTaskAsync(8);
        else
            await service.StopTaskAsync(8);

        Assert.That(runner.Calls, Is.EqualTo(new[] { "remove waiting 8" }));
        Assert.That(runner.QueuedTasks.Select(x => x.TaskID), Is.EqualTo(new long[] { 9 }));
    }

    /// <summary>
    /// The running task is stopped as before, and is not looked for in the queue
    /// </summary>
    [TestCase(false, "stop 7")]
    [TestCase(true, "abort 7")]
    public async Task StopTask_RunningTask_StopsIt(bool abort, string expected)
    {
        var runner = new MockQueueRunnerService();
        runner.CurrentTask = new MockQueuedTask { TaskID = 7, BackupID = "1", TaskStarted = Started, Calls = runner.Calls };
        runner.QueuedTasks.Add(new MockQueuedTask { TaskID = 8, BackupID = "2", Calls = runner.Calls });
        var service = new TaskQueueService(runner);

        if (abort)
            await service.AbortTaskAsync(7);
        else
            await service.StopTaskAsync(7);

        Assert.That(runner.Calls, Is.EqualTo(new[] { expected }));
        Assert.That(runner.QueuedTasks, Has.Count.EqualTo(1));
    }

    [Test]
    public void StopTask_UnknownTask_IsNotFound()
    {
        var runner = new MockQueueRunnerService();
        Assert.ThrowsAsync<Duplicati.WebserverCore.Exceptions.NotFoundException>(() => new TaskQueueService(runner).StopTaskAsync(42));
    }
}
