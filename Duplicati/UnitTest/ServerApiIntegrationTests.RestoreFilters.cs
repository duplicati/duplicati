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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The filters given to the restore endpoint leave out files below the restored paths (issue #8371)
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("SelectionFilter")]
    public async Task ARestoreAppliesTheFilters_Async()
    {
        foreach (var name in new[] { "site/index.txt", "site/skipped.txt", "site/uploads/photo.txt", "site/uploads/logo.txt", "other/other.txt" })
        {
            var path = Path.Combine(DATAFOLDER, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, name).ConfigureAwait(false);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.SelectionFiltersExtension));

            const string passphrase = "integration-passphrase";
            var backupId = await CreateBackupAsync(httpClient, passphrase).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var site = Util.AppendDirSeparator(Path.Combine(DATAFOLDER, "site"));
            var uploads = Util.AppendDirSeparator(site + "uploads");
            RestoreInputDto Request(params string[] filters)
                => new([site + "*"], filters, passphrase, "now", RESTOREFOLDER, true, false, false, null, null);

            var refused = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/restore", Request(uploads), JsonOptions).ConfigureAwait(false);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "A filter without a sign is not ignored");

            var response = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/restore",
                Request("+" + uploads + "logo.txt", "-" + uploads, "-" + site + "skipped.txt"), JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false);
            await WaitForTaskCompletionAsync(httpClient, task!.ID).ConfigureAwait(false);
            await AssertTaskCompletedAsync(httpClient, task.ID).ConfigureAwait(false);

            Assert.That(
                Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(File.ReadAllText),
                Is.EquivalentTo(new[] { "site/index.txt", "site/uploads/logo.txt" }));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The purge endpoint applies the filters inside the paths, and still takes the paths in the filters when
    /// there are no paths, as the requests from before the paths were added do
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("SelectionFilter")]
    public async Task APurgeAppliesTheFilters_Async()
    {
        foreach (var name in new[] { "site/index.txt", "site/uploads/photo.txt", "other/other.txt", "other/kept.txt" })
        {
            var path = Path.Combine(DATAFOLDER, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, name).ConfigureAwait(false);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            const string passphrase = "integration-passphrase";
            var backupId = await CreateBackupAsync(httpClient, passphrase).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var site = Util.AppendDirSeparator(Path.Combine(DATAFOLDER, "site"));
            var uploads = Util.AppendDirSeparator(site + "uploads");
            Task<System.Net.Http.HttpResponseMessage> PurgeAsync(object body)
                => httpClient.PostAsJsonAsync("/api/v2/backup/purge-files", body, JsonOptions);

            foreach (var (body, message) in new (object, string)[]
            {
                (new { BackupId = backupId }, "Nothing to purge"),
                (new { BackupId = backupId, Paths = Array.Empty<string>(), Filters = new[] { "-" + uploads } }, "No paths"),
                (new { BackupId = backupId, Paths = new[] { "" }, Filters = new[] { "-" + uploads } }, "A blank path"),
                (new { BackupId = backupId, Paths = new[] { site + "*" }, Filters = new[] { uploads } }, "A filter without a sign")
            })
            {
                var refused = await PurgeAsync(body).ConfigureAwait(false);
                // The v2 endpoints report the failure in the body
                using var result = System.Text.Json.JsonDocument.Parse(await refused.Content.ReadAsStringAsync().ConfigureAwait(false));
                Assert.That(result.RootElement.GetProperty("Success").GetBoolean(), Is.False, message);
                Assert.That(result.RootElement.GetProperty("StatusCode").GetString(), Is.EqualTo("HTTP-400"), message);
            }

            foreach (var body in new object[]
            {
                new { BackupId = backupId, Paths = new[] { site + "*" }, Filters = new[] { "-" + uploads } },
                new { BackupId = backupId, Filters = new[] { Path.Combine(DATAFOLDER, "other", "other.txt") } }
            })
            {
                var response = await PurgeAsync(body).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false);
                await WaitForTaskCompletionAsync(httpClient, task!.ID).ConfigureAwait(false);
                await AssertTaskCompletedAsync(httpClient, task.ID).ConfigureAwait(false);
            }

            var restore = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/restore",
                new RestoreInputDto(null, null, passphrase, "now", RESTOREFOLDER, true, false, false, null, null), JsonOptions).ConfigureAwait(false);
            restore.EnsureSuccessStatusCode();
            var restoreTask = await restore.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false);
            await WaitForTaskCompletionAsync(httpClient, restoreTask!.ID).ConfigureAwait(false);
            await AssertTaskCompletedAsync(httpClient, restoreTask.ID).ConfigureAwait(false);

            Assert.That(
                Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(File.ReadAllText),
                Is.EquivalentTo(new[] { "site/uploads/photo.txt", "other/kept.txt" }));
        }).ConfigureAwait(false);
    }
}
