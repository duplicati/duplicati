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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Dto.V2;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for persisting <c>Backup.ConnectionStringID</c> and bulk-updating backups
/// from a connection string via <c>POST /api/v2/connection-string/{id}/update-backups</c>.
/// </summary>
public partial class ServerApiIntegrationTests
{
    private async Task<long> CreateConnectionStringAsync(HttpClient httpClient, string name, string baseUrl)
    {
        var response = await httpClient.PostAsync("/api/v2/connection-strings", Json(new JsonObject
        {
            ["Name"] = name,
            ["Description"] = "Connection string test",
            ["BaseUrl"] = baseUrl
        })).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.IsSuccessStatusCode, Is.True, $"Creating connection string failed with {(int)response.StatusCode}: {body}");

        var root = (JsonNode.Parse(body) as JsonObject)!;
        var data = GetIgnoreCase(root, "Data") as JsonObject ?? root;
        return GetIgnoreCase(data, "ID")!.GetValue<long>();
    }

    private async Task<string> CreateBackupWithConnectionStringAsync(
        HttpClient httpClient,
        string name,
        string targetUrl,
        long connectionStringId,
        bool withSchedule,
        bool temporary = false)
    {
        var body = new JsonObject
        {
            ["Backup"] = new JsonObject
            {
                ["Name"] = name,
                ["Description"] = "Connection string backup test",
                ["TargetURL"] = targetUrl,
                ["ConnectionStringID"] = connectionStringId,
                ["Sources"] = new JsonArray(this.DATAFOLDER),
                ["Settings"] = new JsonArray(
                    new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" })
            }
        };

        if (withSchedule)
        {
            body["Schedule"] = new JsonObject
            {
                ["Time"] = "2030-01-02T03:04:05Z",
                ["Repeat"] = "2D",
                ["AllowedDays"] = new JsonArray("Monday", "Friday")
            };
        }

        var url = temporary ? "/api/v1/backups?temporary=true" : "/api/v1/backups";
        var response = await httpClient.PostAsync(url, Json(body)).ConfigureAwait(false);
        var responseText = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.IsSuccessStatusCode, Is.True, $"Creating backup failed with {(int)response.StatusCode}: {responseText}");

        var created = await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false);
        return created?.ID ?? throw new InvalidOperationException("No backup ID returned");
    }

    [Test]
    [Category("Integration")]
    public async Task AConnectionStringOfAnAdditionalDestinationIsNotDeleted_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetUrl = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "cs-additional-target"));
            var csId = await CreateConnectionStringAsync(httpClient, "Additional CS", targetUrl).ConfigureAwait(false);

            var response = await httpClient.PostAsync("/api/v1/backups", Json(new JsonObject
            {
                ["Backup"] = new JsonObject
                {
                    ["Name"] = "Backup with two destinations",
                    ["TargetURL"] = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "cs-first-target")),
                    ["AdditionalTargetURLs"] = new JsonArray(new JsonObject { ["TargetUrl"] = targetUrl, ["ConnectionStringID"] = csId }),
                    ["Sources"] = new JsonArray(this.DATAFOLDER),
                    ["Settings"] = new JsonArray(new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" })
                }
            })).ConfigureAwait(false);
            Assert.That(response.IsSuccessStatusCode, Is.True, await response.Content.ReadAsStringAsync().ConfigureAwait(false));

            var delete = await httpClient.DeleteAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false);
            var refused = await delete.Content.ReadFromJsonAsync<ResponseEnvelope>(JsonOptions).ConfigureAwait(false);
            Assert.That(refused?.StatusCode, Is.EqualTo("HTTP-409"));
            // The message is all the user has to find the backup with
            Assert.That(refused?.Error, Does.Contain("Backup with two destinations"));

            // The destinations of a deleted backup do not count
            var created = await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false);
            var deleteBackup = await httpClient.DeleteAsync($"/api/v1/backup/{created!.ID}").ConfigureAwait(false);
            Assert.That(deleteBackup.IsSuccessStatusCode, Is.True, await deleteBackup.Content.ReadAsStringAsync().ConfigureAwait(false));
            var backupIsGone = false;
            for (var i = 0; i < 50 && !backupIsGone; i++)
            {
                backupIsGone = !(await httpClient.GetAsync($"/api/v1/backup/{created.ID}").ConfigureAwait(false)).IsSuccessStatusCode;
                if (!backupIsGone)
                    await Task.Delay(200).ConfigureAwait(false);
            }
            Assert.That(backupIsGone, Is.True, "The backup was not deleted in time");

            delete = await httpClient.DeleteAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(delete).ConfigureAwait(false), Is.EqualTo("OK"));
            var get = await httpClient.GetAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(get).ConfigureAwait(false), Is.EqualTo("HTTP-404"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task BackupConnectionStringIDIsPersistedAndTracked_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetDir = Path.Combine(BASEFOLDER, "cs-persist-target");
            Directory.CreateDirectory(targetDir);
            var baseUrl = BuildFileBackendUrl(targetDir);
            var csId = await CreateConnectionStringAsync(httpClient, "Persist CS", baseUrl).ConfigureAwait(false);

            var backupId = await CreateBackupWithConnectionStringAsync(
                httpClient, "Linked backup", baseUrl, csId, withSchedule: false).ConfigureAwait(false);

            // Single GET returns persisted ConnectionStringID
            var job = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(GetField(job, "Backup.ConnectionStringID")?.GetValue<long>(), Is.EqualTo(csId));

            // List GET returns persisted ConnectionStringID
            var listNode = JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/backups").ConfigureAwait(false)) as JsonArray;
            Assert.That(listNode, Is.Not.Null);
            var listEntry = listNode!
                .OfType<JsonObject>()
                .FirstOrDefault(x => GetField(x, "Backup.ID")?.GetValue<string>() == backupId);
            Assert.That(listEntry, Is.Not.Null);
            Assert.That(GetField(listEntry!, "Backup.ConnectionStringID")?.GetValue<long>(), Is.EqualTo(csId));

            // Connection string reports the linked backup and blocks deletion
            var csGet = JsonNode.Parse(await httpClient.GetStringAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false)) as JsonObject;
            var csData = GetIgnoreCase(csGet, "Data") as JsonObject ?? csGet;
            var linkedBackups = GetIgnoreCase(csData, "Backups") as JsonArray;
            Assert.That(linkedBackups, Is.Not.Null);
            Assert.That(linkedBackups!.OfType<JsonObject>().Any(x => GetIgnoreCase(x, "ID")?.GetValue<string>() == backupId), Is.True);

            var deleteInUse = await httpClient.DeleteAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(deleteInUse).ConfigureAwait(false), Is.EqualTo("HTTP-409"));

            // PUT omitting ConnectionStringID keeps it
            var keepPut = await PutJobAsync(httpClient, backupId, ToInputBody(job, omit: "Backup.ConnectionStringID")).ConfigureAwait(false);
            Assert.That(keepPut.IsSuccessStatusCode, Is.True, await keepPut.Content.ReadAsStringAsync().ConfigureAwait(false));
            var afterKeep = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(GetField(afterKeep, "Backup.ConnectionStringID")?.GetValue<long>(), Is.EqualTo(csId));

            // PUT explicitly setting ConnectionStringID to null clears it to -1 and unblocks deletion
            var clearBody = ToInputBody(afterKeep);
            (clearBody["Backup"] as JsonObject)!["ConnectionStringID"] = null;
            var clearPut = await PutJobAsync(httpClient, backupId, clearBody).ConfigureAwait(false);
            Assert.That(clearPut.IsSuccessStatusCode, Is.True, await clearPut.Content.ReadAsStringAsync().ConfigureAwait(false));
            var afterClear = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(GetField(afterClear, "Backup.ConnectionStringID")?.GetValue<long>(), Is.EqualTo(-1));

            var deleteAfterClear = await httpClient.DeleteAsync($"/api/v2/connection-string/{csId}").ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(deleteAfterClear).ConfigureAwait(false), Is.EqualTo("OK"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task UpdatingBackupsFromConnectionStringPreservesSchedules_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetDir = Path.Combine(BASEFOLDER, "cs-update-schedule-target");
            Directory.CreateDirectory(targetDir);
            var initialUrl = BuildFileBackendUrl(targetDir) + "?auth-username=initial&auth-password=secret1";
            var updatedUrl = BuildFileBackendUrl(targetDir) + "?auth-username=rotated&auth-password=secret2";

            var csId = await CreateConnectionStringAsync(httpClient, "Scheduled CS", initialUrl).ConfigureAwait(false);
            var backupId = await CreateBackupWithConnectionStringAsync(
                httpClient, "Scheduled linked backup", initialUrl, csId, withSchedule: true).ConfigureAwait(false);

            var before = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(GetField(before, "Schedule"), Is.Not.Null);
            Assert.That(GetField(before, "Schedule.Repeat")?.GetValue<string>(), Is.EqualTo("2D"));

            var putCs = await httpClient.PutAsync($"/api/v2/connection-string/{csId}", Json(new JsonObject
            {
                ["Name"] = "Scheduled CS",
                ["Description"] = "Updated credentials",
                ["BaseUrl"] = updatedUrl
            })).ConfigureAwait(false);
            Assert.That(putCs.IsSuccessStatusCode, Is.True, await putCs.Content.ReadAsStringAsync().ConfigureAwait(false));

            var updateBackups = await httpClient.PostAsync(
                $"/api/v2/connection-string/{csId}/update-backups",
                Json(new JsonObject { ["BackupIDs"] = new JsonArray(backupId) })).ConfigureAwait(false);
            var updateBody = await updateBackups.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(updateBackups.StatusCode, Is.EqualTo(HttpStatusCode.OK), updateBody);

            var envelope = System.Text.Json.JsonSerializer.Deserialize<ResponseEnvelope<BulkUpdateBackupsResponseDto>>(updateBody, JsonOptions);
            Assert.That(envelope?.Success, Is.True, $"update-backups failed: {updateBody}");
            Assert.That(envelope?.Data?.UpdatedBackupIDs, Is.EquivalentTo(new[] { backupId }));

            var after = await GetJobAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(GetField(after, "Backup.ConnectionStringID")?.GetValue<long>(), Is.EqualTo(csId));
            Assert.That(GetField(after, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=rotated"));

            // Schedule must still exist with all fields intact
            Assert.That(GetField(after, "Schedule"), Is.Not.Null, "Schedule was deleted by update-backups");
            Assert.That(GetField(after, "Schedule.Repeat")?.GetValue<string>(), Is.EqualTo("2D"));
            Assert.That(JsonNode.DeepEquals(GetField(before, "Schedule.AllowedDays"), GetField(after, "Schedule.AllowedDays")), Is.True);
            Assert.That(JsonNode.DeepEquals(GetField(before, "Schedule.Time"), GetField(after, "Schedule.Time")), Is.True);
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task UpdatingBackupsFromConnectionStringValidatesInputsAtomically_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetDir = Path.Combine(BASEFOLDER, "cs-atomic-target");
            Directory.CreateDirectory(targetDir);
            var initialUrl = BuildFileBackendUrl(targetDir) + "?auth-username=before&auth-password=secret1";
            var updatedUrl = BuildFileBackendUrl(targetDir) + "?auth-username=after&auth-password=secret2";

            var csId = await CreateConnectionStringAsync(httpClient, "Atomic CS", initialUrl).ConfigureAwait(false);
            var linkedId = await CreateBackupWithConnectionStringAsync(
                httpClient, "Valid linked backup", initialUrl, csId, withSchedule: true).ConfigureAwait(false);
            var unlinkedId = await CreateBackupWithConnectionStringAsync(
                httpClient, "Unlinked backup", initialUrl, -1, withSchedule: false).ConfigureAwait(false);
            var tempId = await CreateBackupWithConnectionStringAsync(
                httpClient, "Temp backup", initialUrl, csId, withSchedule: false, temporary: true).ConfigureAwait(false);

            var putCs = await httpClient.PutAsync($"/api/v2/connection-string/{csId}", Json(new JsonObject
            {
                ["Name"] = "Atomic CS",
                ["Description"] = "Updated",
                ["BaseUrl"] = updatedUrl
            })).ConfigureAwait(false);
            Assert.That(putCs.IsSuccessStatusCode, Is.True, await putCs.Content.ReadAsStringAsync().ConfigureAwait(false));

            // Mixed batch: valid backup followed by unlinked backup must fail with HTTP-400 and leave valid backup untouched
            var mixedResponse = await httpClient.PostAsync(
                $"/api/v2/connection-string/{csId}/update-backups",
                Json(new JsonObject { ["BackupIDs"] = new JsonArray(linkedId, unlinkedId) })).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(mixedResponse).ConfigureAwait(false), Is.EqualTo("HTTP-400"));

            var linkedAfterMixed = await GetJobAsync(httpClient, linkedId).ConfigureAwait(false);
            Assert.That(GetField(linkedAfterMixed, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=before"));
            Assert.That(GetField(linkedAfterMixed, "Schedule"), Is.Not.Null);

            // Blank backup ID returns HTTP-400 rather than 500
            var blankResponse = await httpClient.PostAsync(
                $"/api/v2/connection-string/{csId}/update-backups",
                Json(new JsonObject { ["BackupIDs"] = new JsonArray(" ") })).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(blankResponse).ConfigureAwait(false), Is.EqualTo("HTTP-400"));

            // Temporary backup ID returns HTTP-400 rather than 500
            var tempResponse = await httpClient.PostAsync(
                $"/api/v2/connection-string/{csId}/update-backups",
                Json(new JsonObject { ["BackupIDs"] = new JsonArray(tempId) })).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(tempResponse).ConfigureAwait(false), Is.EqualTo("HTTP-400"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task UpdatingBackupsFromConnectionStringRollsBackAllBackupsOnWriteFailure_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var targetDir1 = Path.Combine(BASEFOLDER, "cs-tx-target-1");
            var targetDir2 = Path.Combine(BASEFOLDER, "cs-tx-target-2");
            Directory.CreateDirectory(targetDir1);
            Directory.CreateDirectory(targetDir2);

            var initialUrl1 = BuildFileBackendUrl(targetDir1) + "?auth-username=before&auth-password=secret1";
            var initialUrl2 = BuildFileBackendUrl(targetDir2) + "?auth-username=before&auth-password=secret1";
            var updatedBaseUrl = BuildFileBackendUrl(targetDir1) + "?auth-username=after&auth-password=secret2";

            var csId = await CreateConnectionStringAsync(httpClient, "Transactional CS", initialUrl1).ConfigureAwait(false);
            var backup1Id = await CreateBackupWithConnectionStringAsync(
                httpClient, "Transactional backup 1", initialUrl1, csId, withSchedule: true).ConfigureAwait(false);
            var backup2Id = await CreateBackupWithConnectionStringAsync(
                httpClient, "Transactional backup 2", initialUrl2, csId, withSchedule: true).ConfigureAwait(false);

            var putCs = await httpClient.PutAsync($"/api/v2/connection-string/{csId}", Json(new JsonObject
            {
                ["Name"] = "Transactional CS",
                ["Description"] = "Rotated credentials",
                ["BaseUrl"] = updatedBaseUrl
            })).ConfigureAwait(false);
            Assert.That(putCs.IsSuccessStatusCode, Is.True, await putCs.Content.ReadAsStringAsync().ConfigureAwait(false));

            var serverConnection = (Duplicati.Server.Database.Connection?)Duplicati.Server.Program.DuplicatiWebserver.Provider
                .GetService(typeof(Duplicati.Server.Database.Connection));
            Assert.That(serverConnection, Is.Not.Null);

            var backup2NumericId = long.Parse(backup2Id, CultureInfo.InvariantCulture);
            serverConnection!.ExecuteWithCommand(cmd =>
            {
                cmd.CommandText = $"""
                    CREATE TEMP TRIGGER fail_second_backup_update
                    BEFORE UPDATE ON "Backup"
                    WHEN NEW."ID" = {backup2NumericId}
                    BEGIN
                        SELECT RAISE(ABORT, 'Simulated write failure on second backup');
                    END;
                    """;
                cmd.ExecuteNonQuery();
            });

            try
            {
                var failedResponse = await httpClient.PostAsync(
                    $"/api/v2/connection-string/{csId}/update-backups",
                    Json(new JsonObject { ["BackupIDs"] = new JsonArray(backup1Id, backup2Id) })).ConfigureAwait(false);
                var failedBody = await failedResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (failedResponse.IsSuccessStatusCode)
                {
                    var failedEnvelope = JsonNode.Parse(failedBody) as JsonObject;
                    Assert.That(GetIgnoreCase(failedEnvelope, "Success")?.GetValue<bool>(), Is.False,
                        $"Expected update-backups to fail when second backup write aborts, got: {failedBody}");
                }

                // Both backups must remain at their pre-update URLs because the single transaction rolled back
                var backup1AfterFail = await GetJobAsync(httpClient, backup1Id).ConfigureAwait(false);
                var backup2AfterFail = await GetJobAsync(httpClient, backup2Id).ConfigureAwait(false);
                Assert.That(GetField(backup1AfterFail, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=before"),
                    "First backup was committed even though the second backup update failed");
                Assert.That(GetField(backup2AfterFail, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=before"));
                Assert.That(GetField(backup1AfterFail, "Schedule"), Is.Not.Null);
                Assert.That(GetField(backup2AfterFail, "Schedule"), Is.Not.Null);
            }
            finally
            {
                serverConnection.ExecuteWithCommand(cmd =>
                {
                    cmd.CommandText = "DROP TRIGGER IF EXISTS temp.fail_second_backup_update;";
                    cmd.ExecuteNonQuery();
                });
            }

            // Once the failure condition is gone, both backups update together and keep their schedules
            var okResponse = await httpClient.PostAsync(
                $"/api/v2/connection-string/{csId}/update-backups",
                Json(new JsonObject { ["BackupIDs"] = new JsonArray(backup1Id, backup2Id) })).ConfigureAwait(false);
            var okBody = await okResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(okResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), okBody);

            var envelope = System.Text.Json.JsonSerializer.Deserialize<ResponseEnvelope<BulkUpdateBackupsResponseDto>>(okBody, JsonOptions);
            Assert.That(envelope?.Success, Is.True, okBody);
            Assert.That(envelope?.Data?.UpdatedBackupIDs, Is.EquivalentTo(new[] { backup1Id, backup2Id }));

            var backup1AfterOk = await GetJobAsync(httpClient, backup1Id).ConfigureAwait(false);
            var backup2AfterOk = await GetJobAsync(httpClient, backup2Id).ConfigureAwait(false);
            Assert.That(GetField(backup1AfterOk, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=after"));
            Assert.That(GetField(backup2AfterOk, "Backup.TargetURL")?.GetValue<string>(), Does.Contain("auth-username=after"));
            Assert.That(GetField(backup1AfterOk, "Schedule.Repeat")?.GetValue<string>(), Is.EqualTo("2D"));
            Assert.That(GetField(backup2AfterOk, "Schedule.Repeat")?.GetValue<string>(), Is.EqualTo("2D"));

            // Password placeholder on a later item rejects the whole batch without touching earlier backups
            var loaded1 = serverConnection.GetBackup(backup1Id)!;
            var loaded2 = serverConnection.GetBackup(backup2Id)!;
            Assert.Throws<Exception>(() => serverConnection.UpdateBackupTargetUrls([
                (loaded1, initialUrl1),
                (loaded2, BuildFileBackendUrl(targetDir2) + $"?auth-password={Duplicati.Server.Database.Connection.PASSWORD_PLACEHOLDER}")
            ]));
            Assert.That(serverConnection.GetBackup(backup1Id)!.TargetURL, Does.Contain("auth-username=after"));
        }).ConfigureAwait(false);
    }
}
