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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// A task that waits in the queue can be moved to another place, and the queue runs in the
    /// new order (issue #3710)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task MovingAWaitingTaskChangesTheOrderOfTheQueue_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Move sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(Duplicati.WebserverCore.Services.SystemInfoProvider.MoveWaitingTaskExtension),
                "A client should be able to tell that the server moves a waiting task");

            var backups = new List<string>();
            foreach (var name in new[] { "one", "two", "three" })
                backups.Add(await CreateBackupAsync(httpClient, "integration-passphrase", $"Move {name} {Guid.NewGuid():N}", Path.Combine(this.TARGETFOLDER, name)).ConfigureAwait(false));

            // A paused server keeps the runs in the queue
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var taskIds = new List<long>();
            foreach (var id in backups)
            {
                var response = await httpClient.PostAsync($"/api/v1/backup/{id}/run", null).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                taskIds.Add((await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false))!.ID);
            }

            // The last one runs next
            var move = await httpClient.PostAsync($"/api/v1/task/{taskIds[2]}/move?position=0", null).ConfigureAwait(false);
            Assert.That(move.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var queued = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            Assert.That(queued!.Select(x => x.ID), Is.EqualTo(new[] { taskIds[2], taskIds[0], taskIds[1] }));

            // A place past the end moves it last
            move = await httpClient.PostAsync($"/api/v1/task/{taskIds[0]}/move?position=10", null).ConfigureAwait(false);
            Assert.That(move.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            queued = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            Assert.That(queued!.Select(x => x.ID), Is.EqualTo(new[] { taskIds[2], taskIds[1], taskIds[0] }));

            Assert.That((await httpClient.PostAsync($"/api/v1/task/{taskIds[0]}/move?position=-1", null).ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That((await httpClient.PostAsync($"/api/v1/task/{taskIds.Max() + 1000}/move?position=0", null).ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            // The queue runs in the new order
            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            foreach (var taskId in taskIds)
                await WaitForTaskCompletionAsync(httpClient, taskId).ConfigureAwait(false);

            var started = new List<(long TaskId, DateTime Started)>();
            foreach (var taskId in taskIds)
                started.Add((taskId, (await GetTaskStateAsync(httpClient, taskId).ConfigureAwait(false)).TaskStarted!.Value));
            Assert.That(started.OrderBy(x => x.Started).Select(x => x.TaskId), Is.EqualTo(new[] { taskIds[2], taskIds[1], taskIds[0] }));
        }).ConfigureAwait(false);
    }
}
