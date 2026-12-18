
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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Server.Serialization.Interface;

namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// A cached task result
/// </summary>
/// <param name="TaskID">The task ID</param>
/// <param name="BackupId">The backup ID</param>
/// <param name="TaskStarted">The time the task started</param>
/// <param name="TaskFinished">The time the task finished</param>
/// <param name="Exception">The exception that was thrown</param>
/// <param name="ErrorMessage">The errors reported by a task that finished without throwing, or <c>null</c> if it reported none</param>
/// <param name="Summary">The summary of the results of a task that finished without throwing, or <c>null</c> if it has no results</param>
/// <param name="Operation">The operation the task performed</param>
/// <param name="Skipped">True if the task was skipped before it started, so the operation did not run</param>
public sealed record CachedTaskResult(long TaskID, string? BackupId, DateTime? TaskStarted, DateTime? TaskFinished, Exception? Exception, string? ErrorMessage, TaskResultSummary? Summary, Duplicati.Server.Serialization.DuplicatiOperation Operation, bool Skipped);

/// <summary>
/// Class to encapsulate a thread that runs a list of queued operations
/// </summary>
/// <typeparam name="Tx">The type to operate on</typeparam>
public interface IQueueRunnerService
{
    /// <summary>
    /// Returns a copy of the current tasks in the queue
    /// </summary>
    /// <returns>A list of queued tasks</returns>
    List<IQueuedTask> GetCurrentTasks();
    /// <summary>
    /// Gets a flag indicating if the queue is currently executing a task
    /// </summary>
    /// <returns>True if the queue is executing a task, false otherwise</returns>
    bool GetIsActive();
    /// <summary>
    /// Returns the currently executing task in the queue
    /// </summary>
    /// <returns>The currently executing task, or null if no task is executing</returns>
    IQueuedTask? GetCurrentTask();
    /// <summary>
    /// Returns the tasks that the queue runs now, in the order they started. The queue runs up to
    /// the number of tasks the server settings allow at a time, one by default. Tasks started with
    /// <see cref="RunImmediatelyAsync"/> are not included.
    /// </summary>
    /// <returns>The running tasks, which is empty if no task is running</returns>
    IReadOnlyList<IQueuedTask> GetActiveTasks()
        => GetCurrentTask() is { } task ? [task] : [];

    /// <summary>
    /// Starts the waiting tasks that may run now, such as after the number of tasks that may run
    /// at a time was raised
    /// </summary>
    void StartWaitingTasks() { }

    /// <summary>
    /// Gets the cached task results for a given task ID
    /// </summary>
    /// <param name="taskID">The task ID</param>
    /// <returns>The cached task result</returns>
    CachedTaskResult? GetCachedTaskResults(long taskID);

    /// <summary>
    /// Adds a task to the queue
    /// </summary>
    /// <param name="task">The task to add</param>
    long AddTask(IQueuedTask task);
    /// <summary>
    /// Adds a task to the queue, optionally skipping the queue
    /// </summary>
    /// <param name="task">The task to add</param>
    /// <param name="skipQueue">Whether to skip the queue</param>
    long AddTask(IQueuedTask task, bool skipQueue);
    /// <summary>
    /// Removes the tasks that wait in the queue, so they do not run. Each is reported as
    /// finished and skipped, and its finish callback is called.
    /// </summary>
    /// <returns>The removed tasks</returns>
    Task<IList<IQueuedTask>> RemoveWaitingTasksAsync();
    /// <summary>
    /// Removes a task that waits in the queue, so it does not run. It is reported as finished
    /// and skipped, and its finish callback is called, as with <see cref="RemoveWaitingTasksAsync"/>.
    /// </summary>
    /// <param name="taskId">The task to remove</param>
    /// <returns>True if the task waited in the queue and was removed</returns>
    Task<bool> RemoveWaitingTaskAsync(long taskId);
    /// <summary>
    /// Moves a task that waits in the queue to another place in the queue
    /// </summary>
    /// <param name="taskId">The task to move</param>
    /// <param name="position">The place to move it to among the waiting tasks, where 0 runs next; a place past the end moves it last</param>
    /// <returns>True if the task waited in the queue and was moved</returns>
    bool MoveWaitingTask(long taskId, int position);
    /// <summary>
    /// Removes a task from the queue
    /// </summary>
    /// <param name="wait">Whether to wait for the task to finish</param>
    void Terminate(bool wait);
    /// <summary>
    /// Resumes processing items in the queue
    /// </summary>
    void Resume();
    /// <summary>
    /// Pauses processing items in the queue
    /// </summary>
    void Pause();

    /// <summary>
    /// Gets the IDs of the tasks in the worker queue
    /// </summary>
    /// <returns>A list of tuples containing the task ID and backup ID</returns>
    IList<Tuple<long, string?>> GetQueueWithIds();

    /// <summary>
    /// Cancels the database lock wait for the currently running task, if its ID matches
    /// <paramref name="taskID"/> and it is still waiting to acquire the database lock.
    /// If the task has already acquired the lock and is executing, this has no effect —
    /// call <see cref="IQueuedTask.AbortAsync"/> or <see cref="IQueuedTask.StopAsync"/>
    /// to interrupt a running task. This method is intended to be called *before*
    /// <see cref="IQueuedTask.AbortAsync"/>/<see cref="IQueuedTask.StopAsync"/> so that
    /// a task blocked on lock acquisition is unblocked rather than left stuck.
    /// </summary>
    /// <param name="taskID">The ID of the currently running task whose lock wait should be cancelled.</param>
    void CancelCurrentTaskLockWait(long taskID);

    /// <summary>
    /// Runs a task immediately, bypassing the queue.
    /// If the task's backup database is already in use by a queued task (e.g. a running backup),
    /// this method throws <see cref="Duplicati.Library.Interface.DatabaseLockedException"/> immediately
    /// rather than waiting or causing a concurrent "database is locked" error.
    /// <para>
    /// Only tasks that expose a database path via <see cref="Duplicati.Library.RestAPI.Runner.GetEffectiveDBPath"/>
    /// (i.e. <see cref="Duplicati.Library.RestAPI.IRunnerData"/>-backed tasks) are protected by the
    /// database lock. In production all tasks are <see cref="Duplicati.Library.RestAPI.IRunnerData"/>
    /// instances; non-runner <see cref="IQueuedTask"/> implementations (test mocks) return a
    /// <c>null</c> path and bypass locking.
    /// </para>
    /// </summary>
    /// <param name="task">The task to run</param>
    /// <exception cref="Duplicati.Library.Interface.DatabaseLockedException">Thrown when the backup database is already in use.</exception>
    Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task);
}
