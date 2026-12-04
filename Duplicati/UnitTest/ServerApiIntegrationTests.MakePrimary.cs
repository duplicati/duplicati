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
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.Library.RestAPI;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// A secondary destination that is made the main destination swaps place with it and keeps the key
    /// of the place, and the job then backs up to it with the database it has. A key the job does
    /// not have is refused and leaves the job as it is.
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("PrimaryDestinationSwap")]
    public async Task ASecondaryDestinationIsMadeTheMainDestination_Async()
    {
        var (primary, secondary) = PrepareCopyToTempFolders();
        var sample = Path.Combine(this.DATAFOLDER, "sample.txt");
        File.WriteAllText(sample, "First version");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(PrimaryDestinationSwap.ApiExtension));
            var backupId = await CreateBackupWithLaggingDestinationAsync(httpClient, primary, secondary).ConfigureAwait(false);
            var jobBefore = await httpClient.GetStringAsync($"/api/v1/backup/{backupId}").ConfigureAwait(false);

            foreach (var (key, helpId) in new[] { ("no-such-key", "MakePrimaryDestinationUnknown"), (RemoteDestinationDelete.PrimaryKey, "MakePrimaryDestinationUnknown"), ("", "MakePrimaryDestinationEmpty") })
            {
                var refused = await httpClient.PostAsync($"/api/v1/backup/{backupId}/make-primary?{PrimaryDestinationSwap.QueryParameter}={Uri.EscapeDataString(key)}", null).ConfigureAwait(false);
                var refusedBody = await refused.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{key}: {refusedBody}");
                using var json = JsonDocument.Parse(refusedBody);
                Assert.That(GetStringProperty(json.RootElement, "helpId"), Is.EqualTo(helpId), $"{key}: {refusedBody}");
            }
            Assert.That(await httpClient.GetStringAsync($"/api/v1/backup/{backupId}").ConfigureAwait(false), Is.EqualTo(jobBefore), "A refused key should not change the job");

            var response = await httpClient.PostAsync($"/api/v1/backup/{backupId}/make-primary?{PrimaryDestinationSwap.QueryParameter}={Uri.EscapeDataString(LaggingDestinationKey)}", null).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

            var (mainUrl, additional) = await GetJobDestinationsAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(mainUrl, Is.EqualTo(BuildFileBackendUrl(secondary)));
            Assert.That(additional, Is.EqualTo(new[] { (LaggingDestinationKey, BuildFileBackendUrl(primary)) }));

            // The next backup is written to the new main destination, and copied to the old one
            File.WriteAllText(sample, "Second version");
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            Assert.That((await ListFilesetTimesAsync(httpClient, backupId).ConfigureAwait(false)).Length, Is.EqualTo(2));
            string[] Volumes(string folder) => Directory.EnumerateFiles(folder, "duplicati-*").Select(Path.GetFileName).Order().ToArray()!;
            Assert.That(Volumes(secondary).Count(x => x.Contains(".dlist.")), Is.EqualTo(2));
            Assert.That(Volumes(primary), Is.EqualTo(Volumes(secondary)));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the URL of the main destination of a job, and the keys and URLs of its secondary destinations
    /// </summary>
    private static async Task<(string MainUrl, (string Key, string Url)[] Additional)> GetJobDestinationsAsync(HttpClient httpClient, string backupId)
    {
        var backup = await httpClient.GetFromJsonAsync<JsonElement>($"/api/v1/backup/{backupId}", JsonOptions).ConfigureAwait(false);
        JsonElement Get(JsonElement element, string name)
            => element.EnumerateObject().First(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

        var job = Get(backup, "Backup");
        return (
            Get(job, "TargetURL").GetString()!,
            Get(job, "AdditionalTargetURLs").EnumerateArray().Select(x => (Get(x, "UrlKey").GetString()!, Get(x, "TargetUrl").GetString()!)).ToArray());
    }
}
