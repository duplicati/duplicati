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

using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Library.Encryption;
using Duplicati.Library.Main.Database;
using NUnit.Framework;
using ServerProgram = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// A connection string that was encrypted with another key, as an earlier version left it behind
/// when the key was changed, only affects itself and can be given its URL again
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    [TestCase("--settings-encryption-key=the key used by the server now")]
    // The key can be left out once the database is not encrypted
    [TestCase("--disable-db-encryption=true")]
    public async Task AnUnreadableConnectionStringCanBeReplaced_Async(string serverOption)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetDir = Path.Combine(BASEFOLDER, "cs-unreadable-target");
            Directory.CreateDirectory(targetDir);
            var url = BuildFileBackendUrl(targetDir) + "?auth-username=user&auth-password=secret";

            var unreadableId = await CreateConnectionStringAsync(httpClient, "Unreadable CS", url).ConfigureAwait(false);
            var readableId = await CreateConnectionStringAsync(httpClient, "Readable CS", url).ConfigureAwait(false);
            var linkedId = await CreateBackupWithConnectionStringAsync(httpClient, "Linked backup", url, unreadableId, withSchedule: false).ConfigureAwait(false);
            var otherId = await CreateBackupWithConnectionStringAsync(httpClient, "Other backup", url, -1, withSchedule: false).ConfigureAwait(false);

            var connection = (Duplicati.Server.Database.Connection)ServerProgram.DuplicatiWebserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))!;
            connection.ExecuteWithCommand(cmd => cmd
                .SetCommandAndParameters(@"UPDATE ""ConnectionString"" SET ""BaseUrl"" = @Url WHERE ""ID"" = @Id")
                .SetParameterValue("@Url", EncryptedFieldHelper.Encrypt(url, EncryptedFieldHelper.KeyInstance.CreateKey("the key used before this one")))
                .SetParameterValue("@Id", unreadableId)
                .ExecuteNonQuery());

            // Both are listed, and only the unreadable one has no URL
            var list = JsonNode.Parse(await httpClient.GetStringAsync("/api/v2/connection-strings").ConfigureAwait(false)) as JsonObject;
            var urls = (GetIgnoreCase(list, "Data") as JsonArray)?.OfType<JsonObject>()
                .ToDictionary(x => GetIgnoreCase(x, "ID")!.GetValue<long>(), x => GetIgnoreCase(x, "BaseUrl")!.GetValue<string>());
            Assert.That(urls, Is.Not.Null, list?.ToJsonString());
            Assert.That(urls![unreadableId], Is.Empty);
            Assert.That(urls[readableId], Does.Contain("auth-username=user"));

            // The backups can be saved, and keep their own copy of the credentials
            foreach (var backupId in new[] { otherId, linkedId })
            {
                var put = await PutJobAsync(httpClient, backupId, ToInputBody(await GetJobAsync(httpClient, backupId).ConfigureAwait(false))).ConfigureAwait(false);
                Assert.That(put.IsSuccessStatusCode, Is.True, await put.Content.ReadAsStringAsync().ConfigureAwait(false));
                Assert.That(connection.GetBackup(backupId)!.TargetURL, Is.EqualTo(url));
            }

            // Without a URL there is nothing to update the backups with
            var updateBody = new JsonObject { ["BackupIDs"] = new JsonArray(linkedId) }.ToJsonString();
            var refused = await httpClient.PostAsync($"/api/v2/connection-string/{unreadableId}/update-backups", Json((JsonObject)JsonNode.Parse(updateBody)!)).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(refused).ConfigureAwait(false), Is.EqualTo("HTTP-400"));
            Assert.That(connection.GetBackup(linkedId)!.TargetURL, Is.EqualTo(url));

            // With the URL entered again it works as before
            var replaced = await httpClient.PutAsync($"/api/v2/connection-string/{unreadableId}", Json(new JsonObject
            {
                ["Name"] = "Unreadable CS",
                ["Description"] = "",
                ["BaseUrl"] = url
            })).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(replaced).ConfigureAwait(false), Is.EqualTo("OK"));
            Assert.That(connection.GetConnectionString(unreadableId)!.BaseUrl, Is.EqualTo(url));
        }, null, "127.0.0.1", [serverOption]).ConfigureAwait(false);
    }
}
