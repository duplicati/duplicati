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

namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// Interface for a service that provides access to the task queue.
/// </summary>
public interface ITaskQueueService
{
    /// <summary>
    /// Gets the task queue.
    /// </summary>
    /// <returns>A collection of task state DTOs representing the current task queue.</returns>
    IEnumerable<Dto.GetTaskStateDto> GetTaskQueue();

    /// <summary>
    /// Gets the task queue with details about each task, such as the backup and operation.
    /// </summary>
    /// <returns>A collection of queue items, with the running task first.</returns>
    IEnumerable<Dto.SystemStatusQueueItemDto> GetTaskQueueDetails();

    /// <summary>
    /// Gets the task information for a specific task ID.
    /// </summary>
    /// <param name="taskid">The ID of the task to retrieve information for.</param>
    /// <returns>A task state DTO containing the information for the specified task.</returns>
    Dto.GetTaskStateDto GetTaskInfo(long taskid);

    /// <summary>
    /// Stops a task with the specified task ID. This will stop the task if it is currently running,
    /// and remove it from the queue if it is waiting.
    /// </summary>
    /// <param name="taskid">The ID of the task to stop.</param>
    Task StopTaskAsync(long taskid);

    /// <summary>
    /// Aborts a task with the specified task ID. This will immediately terminate the task with minimal waiting for it to finish,
    /// and remove it from the queue if it is waiting.
    /// </summary>
    /// <param name="taskid">The ID of the task to abort.</param>
    Task AbortTaskAsync(long taskid);

    /// <summary>
    /// Stops the running task and removes the tasks that wait in the queue, so none of them run.
    /// </summary>
    /// <param name="abort">If true, the running task is aborted; otherwise, it is stopped after the current file.</param>
    Task StopAllTasksAsync(bool abort);

    /// <summary>
    /// Moves a task that waits in the queue to another place in the queue.
    /// </summary>
    /// <param name="taskid">The ID of the task to move.</param>
    /// <param name="position">The place to move it to among the waiting tasks, where 0 runs next; a place past the end moves it last.</param>
    void MoveTask(long taskid, int position);
}