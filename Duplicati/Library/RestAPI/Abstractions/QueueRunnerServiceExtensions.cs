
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
#nullable enable

using System.Linq;
using Duplicati.Server.Serialization.Interface;

namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// Helpers for finding the running tasks of a queue
/// </summary>
public static class QueueRunnerServiceExtensions
{
    /// <summary>
    /// Returns the running task of a backup
    /// </summary>
    /// <param name="queueRunnerService">The queue</param>
    /// <param name="backupId">The ID of the backup</param>
    /// <returns>The running task of the backup, or null if it has none</returns>
    public static IQueuedTask? GetActiveTaskForBackup(this IQueueRunnerService queueRunnerService, string? backupId)
        => backupId == null ? null : queueRunnerService.GetActiveTasks().FirstOrDefault(x => x.BackupID == backupId);
}
