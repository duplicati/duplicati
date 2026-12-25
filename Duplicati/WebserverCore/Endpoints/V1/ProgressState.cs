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
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;

namespace Duplicati.WebserverCore.Endpoints.V1;

public class ProgressState : IEndpointV1
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/progressstate", ([FromServices] IProgressStateProviderService progressStateProviderService, [FromQuery] long? taskid) => Execute(progressStateProviderService, taskid))
        .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);
    }

    /// <summary>
    /// Gets the progress of a task
    /// </summary>
    /// <param name="progressStateProviderService">The source of the progress</param>
    /// <param name="taskId">The ID of the task, or null for the task that started last</param>
    /// <returns>The progress of the task</returns>
    internal static Server.Serialization.Interface.IProgressEventData Execute(IProgressStateProviderService progressStateProviderService, long? taskId)
    {
        if (taskId.HasValue)
        {
            // A task that has finished keeps its last progress only while it is the task that started last
            var progress = progressStateProviderService.GetTaskProgress(taskId.Value)
                ?? progressStateProviderService.GenerateProgressState?.Invoke();
            if (progress == null || progress.TaskID != taskId.Value)
                throw new NotFoundException("No progress for the task");

            return progress;
        }

        var pgState = progressStateProviderService.GenerateProgressState;
        if (pgState == null)
            throw new NotFoundException("No active backup");

        return pgState();
    }
}
