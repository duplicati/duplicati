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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The web UI can save the destination of an existing backup as a connection string. The server
/// sends the URL of that backup with its secrets masked, and the UI sent the masked URL back to
/// create the connection string, which failed with a 500 (#8194).
/// </summary>
public partial class ServerApiIntegrationTests
{
    private const string ConnectionStringSecret = "TopSecret123";

    [TestCase(false)]
    [TestCase(true)]
    [Category("Integration")]
    public async Task TheDestinationOfABackupCanBeSavedAsAConnectionString_Async(bool secondaryDestination)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithSecretAsync(httpClient, secondaryDestination).ConfigureAwait(false);
            var maskedUrl = await GetMaskedUrlAsync(httpClient, backupId, secondaryDestination).ConfigureAwait(false);

            var (created, body) = await PostConnectionStringAsync(httpClient, maskedUrl, backupId).ConfigureAwait(false);
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            var envelope = (JsonNode.Parse(body) as JsonObject)!;
            Assert.That(GetIgnoreCase(envelope, "Success")?.GetValue<bool>(), Is.True, body);
            var data = (GetIgnoreCase(envelope, "Data") as JsonObject)!;
            var connectionStringId = GetIgnoreCase(data, "ID")!.GetValue<long>();

            // A backup that uses the connection string gets the secret that the connection string has stored
            var request = new JsonObject
            {
                ["Backup"] = new JsonObject
                {
                    ["Name"] = $"Uses the saved destination {Guid.NewGuid():N}",
                    ["Description"] = "",
                    ["TargetURL"] = maskedUrl,
                    ["ConnectionStringID"] = connectionStringId,
                    ["Sources"] = new JsonArray(this.DATAFOLDER),
                    ["Settings"] = new JsonArray(new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" }),
                    ["Filters"] = new JsonArray(),
                    ["Metadata"] = new JsonObject()
                }
            };
            var response = await httpClient.PostAsync("/api/v1/backups", new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(response.IsSuccessStatusCode, Is.True, responseBody);
            var usingId = GetIgnoreCase(JsonNode.Parse(responseBody) as JsonObject, "ID")!.GetValue<string>();

            var exported = Encoding.UTF8.GetString(await ExportConfigurationAsync(httpClient, usingId).ConfigureAwait(false));
            Assert.That(exported, Does.Contain(ConnectionStringSecret), "The connection string should hold the secret of the backup, not the mask");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task AMaskedUrlWithoutItsBackupIsRefused_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithSecretAsync(httpClient, false).ConfigureAwait(false);
            var maskedUrl = await GetMaskedUrlAsync(httpClient, backupId, false).ConfigureAwait(false);

            var (response, body) = await PostConnectionStringAsync(httpClient, maskedUrl, null).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.InternalServerError), body);
            var envelope = (JsonNode.Parse(body) as JsonObject)!;
            Assert.That(GetIgnoreCase(envelope, "Success")?.GetValue<bool>(), Is.False, body);
            Assert.That(GetIgnoreCase(envelope, "StatusCode")?.GetValue<string>(), Is.EqualTo("HTTP-400"), body);

            var connectionStrings = await httpClient.GetStringAsync("/api/v2/connection-strings").ConfigureAwait(false);
            Assert.That(connectionStrings, Does.Not.Contain("Saved from a backup"), "Nothing should be stored");
        }).ConfigureAwait(false);
    }

    private async Task<string> CreateBackupWithSecretAsync(HttpClient httpClient, bool secondaryDestination)
    {
        var url = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "secret-target")) + $"?auth-username=user&auth-password={ConnectionStringSecret}";
        var backup = new JsonObject
        {
            ["Name"] = $"Backup with a secret {Guid.NewGuid():N}",
            ["Description"] = "",
            ["TargetURL"] = secondaryDestination ? BuildFileBackendUrl(Path.Combine(BASEFOLDER, "plain-target")) : url,
            ["Sources"] = new JsonArray(this.DATAFOLDER),
            ["Settings"] = new JsonArray(new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" }),
            ["Filters"] = new JsonArray(),
            ["Metadata"] = new JsonObject()
        };
        if (secondaryDestination)
            backup["AdditionalTargetURLs"] = new JsonArray(new JsonObject
            {
                ["UrlKey"] = "secondary-with-secret",
                ["TargetUrl"] = url,
                ["Mode"] = "inline",
                ["Interval"] = "1W",
                ["ConnectionStringID"] = -1,
                ["Options"] = new JsonObject()
            });

        var response = await httpClient.PostAsync("/api/v1/backups", new StringContent(new JsonObject { ["Backup"] = backup }.ToJsonString(), Encoding.UTF8, "application/json")).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.IsSuccessStatusCode, Is.True, body);
        return GetIgnoreCase(JsonNode.Parse(body) as JsonObject, "ID")!.GetValue<string>();
    }

    private static async Task<string> GetMaskedUrlAsync(HttpClient httpClient, string backupId, bool secondaryDestination)
    {
        var job = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
        var backup = (GetIgnoreCase(job, "Backup") as JsonObject)!;
        var url = secondaryDestination
            ? GetIgnoreCase((GetIgnoreCase(backup, "AdditionalTargetURLs") as JsonArray)![0] as JsonObject, "TargetUrl")!.GetValue<string>()
            : GetIgnoreCase(backup, "TargetURL")!.GetValue<string>();
        Assert.That(url, Does.Not.Contain(ConnectionStringSecret), "The server should mask the secret");
        Assert.That(url, Does.Contain("auth-password="));
        return url;
    }

    private static async Task<(HttpResponseMessage Response, string Body)> PostConnectionStringAsync(HttpClient httpClient, string baseUrl, string? backupId)
    {
        var request = new JsonObject
        {
            ["Name"] = "Saved from a backup",
            ["Description"] = null,
            ["BaseUrl"] = baseUrl
        };
        if (backupId != null)
            request["BackupId"] = backupId;

        var response = await httpClient.PostAsync("/api/v2/connection-strings", Json(request)).ConfigureAwait(false);
        return (response, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
