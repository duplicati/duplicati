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

namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// Produces system information.
/// </summary>
public interface IProgressStateProviderService
{
    /// <summary>
    /// Handler for progress state generation of the task that started last.
    /// It is not cleared when the task completes, so it keeps the last progress of that task.
    /// </summary>
    Func<Server.Serialization.Interface.IProgressEventData>? GenerateProgressState { get; set; }

    /// <summary>
    /// Registers the progress of a running task, and makes it the one <see cref="GenerateProgressState"/> reports.
    /// </summary>
    /// <param name="taskId">The ID of the task</param>
    /// <param name="generator">The handler that reports the progress of the task</param>
    void AddTaskProgress(long taskId, Func<Server.Serialization.Interface.IProgressEventData> generator);

    /// <summary>
    /// Removes the progress of a task that has finished. <see cref="GenerateProgressState"/> is left as it is.
    /// </summary>
    /// <param name="taskId">The ID of the task</param>
    /// <returns>The handler that reported the progress of the task, or null if the task had none</returns>
    Func<Server.Serialization.Interface.IProgressEventData>? RemoveTaskProgress(long taskId);

    /// <summary>
    /// Gets the progress of a running task.
    /// </summary>
    /// <param name="taskId">The ID of the task</param>
    /// <returns>The progress of the task, or null if the task is not running or reports no progress</returns>
    Server.Serialization.Interface.IProgressEventData? GetTaskProgress(long taskId);
}
