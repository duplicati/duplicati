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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// Deleting and recreating the local database keeps the log of the earlier runs, which is
    /// often what is needed to find out why the database had to be recreated (issue #2365)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task DeleteAndRecreateKeepsTheLogAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "keep-logs-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            async Task<(List<string> Log, List<string> RemoteLog)> ReadLogsAsync()
            {
                var log = await httpClient.GetFromJsonAsync<List<Dictionary<string, JsonElement>>>($"/api/v1/backup/{backupId}/log?pagesize=100", JsonOptions).ConfigureAwait(false);
                var remote = await httpClient.GetFromJsonAsync<List<Dictionary<string, JsonElement>>>($"/api/v1/backup/{backupId}/remotelog?pagesize=100", JsonOptions).ConfigureAwait(false);
                return (log!.Select(x => x["Message"].GetString()!).ToList(), remote!.Select(x => $"{x["Operation"].GetString()} {x["Path"].GetString()}").ToList());
            }

            var before = await ReadLogsAsync().ConfigureAwait(false);
            var backupResult = before.Log.Single(x => x.Contains("\"MainOperation\":\"Backup\""));
            var uploads = before.RemoteLog.Where(x => x.StartsWith("put ")).ToList();
            Assert.That(uploads, Is.Not.Empty);

            (await httpClient.PostAsync($"/api/v1/backup/{backupId}/deletedb", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/repair").ConfigureAwait(false);

            var after = await ReadLogsAsync().ConfigureAwait(false);
            Assert.That(after.Log, Does.Contain(backupResult), "The result of the backup should still be in the log");
            Assert.That(after.Log.Any(x => x.Contains("\"MainOperation\":\"Repair\"")), Is.True, "The repair adds its own result");
            Assert.That(after.RemoteLog, Is.SupersetOf(uploads), "The uploads of the backup should still be in the remote log");
        }).ConfigureAwait(false);
    }
}
