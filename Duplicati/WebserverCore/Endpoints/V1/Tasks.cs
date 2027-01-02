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
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;

namespace Duplicati.WebserverCore.Endpoints.V1;

public class Tasks : IEndpointV1
{
    private enum TaskStopState
    {
        Stop,
        Abort
    }
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/tasks", ([FromServices] ITaskQueueService taskQueueService) => taskQueueService.GetTaskQueue()).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);
        group.MapPost("/tasks/stop", ([FromQuery] bool? abort, [FromServices] ITaskQueueService taskQueueService) => taskQueueService.StopAllTasksAsync(abort ?? false)).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Backup);
        group.MapGet("/task/{taskid}", ([FromRoute] long taskId, [FromServices] ITaskQueueService taskQueueService) => taskQueueService.GetTaskInfo(taskId)).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);
        group.MapPost("/task/{taskid}/stop", ([FromRoute] long taskId, [FromServices] ITaskQueueService taskQueueService) => taskQueueService.StopTaskAsync(taskId)).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Backup);
        group.MapPost("/task/{taskid}/abort", ([FromRoute] long taskId, [FromServices] ITaskQueueService taskQueueService) => taskQueueService.AbortTaskAsync(taskId)).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Backup);
        group.MapPost("/task/{taskid}/move", ([FromRoute] long taskId, [FromQuery] int position, [FromServices] ITaskQueueService taskQueueService) => taskQueueService.MoveTask(taskId, position)).RequireAuthorization();
    }
}
