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
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// Stopping all tasks removes the tasks that wait in the queue: they are reported as finished
    /// at once, and do not run when the queue goes on (issue #3179)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task StoppingAllTasksRemovesTheWaitingTasks_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Stop all sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var first = await CreateBackupAsync(httpClient, "integration-passphrase", $"Stop all one {Guid.NewGuid():N}", Path.Combine(this.TARGETFOLDER, "one")).ConfigureAwait(false);
            var second = await CreateBackupAsync(httpClient, "integration-passphrase", $"Stop all two {Guid.NewGuid():N}", Path.Combine(this.TARGETFOLDER, "two")).ConfigureAwait(false);

            // A paused server keeps the runs in the queue
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var taskIds = new List<long>();
            foreach (var id in new[] { first, second })
            {
                var response = await httpClient.PostAsync($"/api/v1/backup/{id}/run", null).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                taskIds.Add((await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false))!.ID);
            }

            var queued = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            Assert.That(queued!.Select(x => x.ID), Is.EquivalentTo(taskIds), "Both runs should wait in the queue");

            var stop = await httpClient.PostAsync("/api/v1/tasks/stop", null).ConfigureAwait(false);
            Assert.That(stop.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var left = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            Assert.That(left, Is.Empty, "No task should be left in the queue");
            foreach (var taskId in taskIds)
            {
                var state = await GetTaskStateAsync(httpClient, taskId).ConfigureAwait(false);
                Assert.That(state.Status, Is.EqualTo("Completed"), "A removed task should be reported as finished, so a client waiting for it goes on");
                Assert.That(state.TaskStarted, Is.Null, "A removed task never started");
                Assert.That(state.TaskFinished, Is.Not.Null);
            }

            // When the queue goes on, there is nothing left to run
            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            using (var serverState = JsonDocument.Parse(await httpClient.GetStringAsync("/api/v1/serverstate").ConfigureAwait(false)))
                Assert.That(serverState.RootElement.GetProperty("ActiveTask").ValueKind, Is.EqualTo(JsonValueKind.Null), "No backup should run after the queue was cleared");
            foreach (var id in new[] { first, second })
            {
                var log = await httpClient.GetFromJsonAsync<List<Dictionary<string, JsonElement>>>($"/api/v1/backup/{id}/log", JsonOptions).ConfigureAwait(false);
                Assert.That(log, Is.Empty, $"Backup {id} should not have run");
            }
        }).ConfigureAwait(false);
    }
}
