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
using System.Collections.Concurrent;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Provides a way to generate progress state.
/// </summary>
public class ProgressStateProviderService : IProgressStateProviderService
{
    /// <summary>
    /// The progress handlers of the running tasks, by task ID.
    /// </summary>
    private readonly ConcurrentDictionary<long, Func<IProgressEventData>> _taskProgress = new();

    /// <summary>
    /// The current progress state generator function.
    /// </summary>
    public Func<IProgressEventData>? GenerateProgressState { get; set; }

    /// <inheritdoc />
    public void AddTaskProgress(long taskId, Func<IProgressEventData> generator)
    {
        _taskProgress[taskId] = generator;
        GenerateProgressState = generator;
    }

    /// <inheritdoc />
    public Func<IProgressEventData>? RemoveTaskProgress(long taskId)
        => _taskProgress.TryRemove(taskId, out var generator) ? generator : null;

    /// <inheritdoc />
    public IProgressEventData? GetTaskProgress(long taskId)
        => _taskProgress.TryGetValue(taskId, out var generator) ? generator() : null;
}
