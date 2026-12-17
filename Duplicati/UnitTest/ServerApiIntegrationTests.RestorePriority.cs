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
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// A restore waits for the running task only: it goes before the backups that wait in the
    /// queue, after the restores asked for before it (issue #5942)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ARestoreGoesBeforeTheWaitingBackups_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Restore priority sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var first = await CreateBackupAsync(httpClient, "integration-passphrase", $"Priority one {Guid.NewGuid():N}", Path.Combine(this.TARGETFOLDER, "one")).ConfigureAwait(false);
            var second = await CreateBackupAsync(httpClient, "integration-passphrase", $"Priority two {Guid.NewGuid():N}", Path.Combine(this.TARGETFOLDER, "two")).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{first}/run").ConfigureAwait(false);

            async Task<long> PostAsync(HttpResponseMessage response)
            {
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false))!.ID;
            }

            Task<long> RestoreAsync(string folder) => httpClient.PostAsJsonAsync(
                    $"/api/v1/backup/{first}/restore",
                    new RestoreInputDto(null, null, "integration-passphrase", "now", Path.Combine(this.RESTOREFOLDER, folder), true, false, false, null, null),
                    JsonOptions)
                .ContinueWith(x => PostAsync(x.Result)).Unwrap();

            // A paused server keeps everything in the queue, in the order it was put there
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var backupOne = await PostAsync(await httpClient.PostAsync($"/api/v1/backup/{first}/run", null).ConfigureAwait(false)).ConfigureAwait(false);
            var backupTwo = await PostAsync(await httpClient.PostAsync($"/api/v1/backup/{second}/run", null).ConfigureAwait(false)).ConfigureAwait(false);
            var restoreOne = await RestoreAsync("one").ConfigureAwait(false);
            var restoreTwo = await RestoreAsync("two").ConfigureAwait(false);

            var queued = await httpClient.GetFromJsonAsync<List<GetTaskStateDto>>("/api/v1/tasks", JsonOptions).ConfigureAwait(false);
            Assert.That(queued!.Select(x => x.ID), Is.EqualTo(new[] { restoreOne, restoreTwo, backupOne, backupTwo }));

            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            foreach (var id in new[] { restoreOne, restoreTwo, backupOne, backupTwo })
            {
                var state = await WaitForTaskToFinishAsync(httpClient, id).ConfigureAwait(false);
                Assert.That(state.Status, Is.EqualTo("Completed"), $"Task {id}: {state.ErrorMessage}");
            }

            var restored = Directory.GetFiles(Path.Combine(this.RESTOREFOLDER, "one"), "sample.txt", SearchOption.AllDirectories);
            Assert.That(restored.Select(File.ReadAllText), Is.EqualTo(new[] { "Restore priority sample" }));
        }).ConfigureAwait(false);
    }
}
