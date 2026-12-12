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
using Duplicati.Library.RestAPI;
using Duplicati.Server;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Provides functionality to manage and retrieve information about tasks in the task queue.
/// </summary>
/// <param name="queueRunnerService">The service responsible for running and managing tasks in the queue.</param>
public class TaskQueueService(IQueueRunnerService queueRunnerService) : ITaskQueueService
{

    /// <inheritdoc/>
    public GetTaskStateDto GetTaskInfo(long taskid)
    {
        // A task moves from the queue to running, so the queue is read first. In the other order
        // a task that starts between the two reads is in neither, and would be reported as unknown.
        var tasks = queueRunnerService.GetCurrentTasks();
        var task = queueRunnerService.GetActiveTasks().FirstOrDefault(x => x.TaskID == taskid);

        if (task != null)
        {
            // The runner stamps TaskFinished before it clears the current task, so a task
            // can be current and finished at the same time. A task that fails is stamped
            // before its failure is cached, so until the result is cached the task is still
            // reported as running, without TaskFinished, as a task without a result would
            // otherwise be reported as completed.
            var finished = task.TaskFinished == null ? null : queueRunnerService.GetCachedTaskResults(taskid);
            if (finished == null)
                return new Dto.GetTaskStateDto("Running", taskid, task.TaskStarted, null);

            // Report the cached result the way GetTaskQueue does, so a client that stops
            // waiting at TaskFinished sees the outcome and not "Running" without one
            return new GetTaskStateDto(
                Status: finished.Exception == null ? "Completed" : "Failed",
                ID: taskid,
                TaskStarted: task.TaskStarted,
                TaskFinished: task.TaskFinished,
                ErrorMessage: finished.Exception?.Message ?? finished.ErrorMessage,
                Exception: finished.Exception?.ToString(),
                FailedDestinations: (finished.Exception as RemoteDestinationDeleteException)?.FailedDestinations
            );
        }

        // The list of waiting tasks was read first, so a task in it can have run to the end since.
        // A task with a result has finished, whatever the list says.
        var res = queueRunnerService.GetCachedTaskResults(taskid);
        if (res != null)
            return new GetTaskStateDto(
                Status: res.Exception == null ? "Completed" : "Failed",
                ID: taskid,
                TaskStarted: res.TaskStarted,
                TaskFinished: res.TaskFinished,
                ErrorMessage: res.Exception?.Message ?? res.ErrorMessage,
                Exception: res.Exception?.ToString(),
                FailedDestinations: (res.Exception as RemoteDestinationDeleteException)?.FailedDestinations
            );

        if (tasks.FirstOrDefault(x => x.TaskID == taskid) == null)
            throw new NotFoundException("No such task found");

        return new GetTaskStateDto("Waiting", taskid, null, null);
    }

    /// <inheritdoc/>
    public IEnumerable<GetTaskStateDto> GetTaskQueue()
    {
        var active = queueRunnerService.GetActiveTasks();
        var n = queueRunnerService.GetCurrentTasks();
        n.InsertRange(0, active);

        return n.Select(x =>
        {
            var res = queueRunnerService.GetCachedTaskResults(x.TaskID);

            // The tasks at the front are the running ones; the ones behind them have not started.
            // A finished task (the runner stamps TaskFinished before clearing it) is reported
            // from its result once that is cached, the way GetTaskInfo does
            var finished = x.TaskFinished != null && res != null;
            var status = finished
                ? (res!.Exception == null ? "Completed" : "Failed")
                : active.Contains(x) ? "Running" : "Waiting";

            return new GetTaskStateDto(
                Status: status,
                ID: x.TaskID,
                TaskStarted: x.TaskStarted,
                TaskFinished: finished ? x.TaskFinished : null,
                ErrorMessage: res?.Exception?.Message ?? res?.ErrorMessage,
                Exception: res?.Exception?.ToString(),
                FailedDestinations: (res?.Exception as RemoteDestinationDeleteException)?.FailedDestinations
            );
        });
    }

    /// <inheritdoc/>
    public IEnumerable<SystemStatusQueueItemDto> GetTaskQueueDetails()
    {
        var active = queueRunnerService.GetActiveTasks();
        var n = queueRunnerService.GetCurrentTasks();
        n.InsertRange(0, active);

        return n.Select(x => new SystemStatusQueueItemDto(
            TaskID: x.TaskID,
            BackupID: x.BackupID,
            BackupName: (x as Runner.IRunnerData)?.Backup?.Name,
            Operation: x.Operation.ToString(),
            Status: active.Contains(x) ? "Running" : "Waiting",
            TaskStarted: x.TaskStarted
        )).ToList();
    }

    /// <inheritdoc/>
    public void MoveTask(long taskid, int position)
    {
        if (position < 0)
            throw new BadRequestException("The position cannot be negative");

        // The running task, or one that has finished, is not in the queue and cannot move
        if (!queueRunnerService.MoveWaitingTask(taskid, position))
            throw new NotFoundException("No such task waits in the queue");
    }

    public Task StopTaskAsync(long taskid)
        => StopOrAbortTaskAsync(taskid, false);

    /// <inheritdoc/>
    public Task AbortTaskAsync(long taskid)
        => StopOrAbortTaskAsync(taskid, true);

    /// <inheritdoc/>
    public async Task StopAllTasksAsync(bool abort)
    {
        // The waiting tasks go first, so none of them starts when the running ones stop
        await queueRunnerService.RemoveWaitingTasksAsync().ConfigureAwait(false);

        await Task.WhenAll(queueRunnerService.GetActiveTasks().Select(task => StopOrAbortRunningTaskAsync(task, abort))).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops or aborts a task based on the provided task ID.
    /// </summary>
    /// <param name="taskid">The ID of the task to stop or abort.</param>
    /// <param name="abort">If true, the task will be aborted; otherwise, it will be stopped gracefully.</param>
    private async Task StopOrAbortTaskAsync(long taskid, bool abort)
    {
        // A task that waits in the queue has not started, so stopping it takes it out of the
        // queue. One that has started since is not in the queue, and is stopped below.
        if (!queueRunnerService.GetActiveTasks().Any(x => x.TaskID == taskid) && await queueRunnerService.RemoveWaitingTaskAsync(taskid).ConfigureAwait(false))
            return;

        var tasks = queueRunnerService.GetCurrentTasks();
        tasks.InsertRange(0, queueRunnerService.GetActiveTasks());

        var task = tasks.FirstOrDefault(x => x.TaskID == taskid);
        if (task == null)
            throw new NotFoundException("No such task found");

        await StopOrAbortRunningTaskAsync(task, abort).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops or aborts a task, and lets it go if it still waits for its database
    /// </summary>
    /// <param name="task">The task to stop or abort.</param>
    /// <param name="abort">If true, the task will be aborted; otherwise, it will be stopped gracefully.</param>
    private async Task StopOrAbortRunningTaskAsync(IQueuedTask task, bool abort)
    {
        queueRunnerService.CancelCurrentTaskLockWait(task.TaskID);

        if (abort)
            await task.AbortAsync().ConfigureAwait(false);
        else
            await task.StopAsync().ConfigureAwait(false);
    }
}