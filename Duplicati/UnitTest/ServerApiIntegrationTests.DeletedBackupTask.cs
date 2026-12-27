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
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// A backup can be deleted while one of its tasks waits. The task then has nothing to run on,
    /// and must not write to the destination
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ATaskOfADeletedBackupDoesNotRun_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Deleted sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var target = Path.Combine(this.TARGETFOLDER, "deleted");
            var id = await CreateBackupAsync(httpClient, "integration-passphrase", $"Deleted {Guid.NewGuid():N}", target).ConfigureAwait(false);

            // A paused server keeps both in the queue
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var run = await httpClient.PostAsync($"/api/v1/backup/{id}/run", null).ConfigureAwait(false);
            run.EnsureSuccessStatusCode();
            var taskId = (await run.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false))!.ID;
            var delete = await httpClient.DeleteAsync($"/api/v1/backup/{id}").ConfigureAwait(false);
            delete.EnsureSuccessStatusCode();

            // The delete is moved before the backup
            var queued = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            var deleteId = queued!.Select(x => x.ID).Single(x => x != taskId);
            (await httpClient.PostAsync($"/api/v1/task/{deleteId}/move?position=0", null).ConfigureAwait(false)).EnsureSuccessStatusCode();

            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var state = await WaitForTaskToFinishAsync(httpClient, taskId).ConfigureAwait(false);

            Assert.That(state.Status, Is.EqualTo("Failed"));
            Assert.That(state.ErrorMessage, Does.Contain("was deleted before the task started"));
            Assert.That(Directory.Exists(target) ? Directory.GetFiles(target) : [], Is.Empty, "The task wrote to the destination");
        }).ConfigureAwait(false);
    }
}
