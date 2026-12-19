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
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A schedule for a tag runs every backup with the tag, so several backups can share one schedule.
/// The server could run such a schedule, but nothing could create one.
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task AScheduleForATagCanBeCreatedChangedAndDeleted_Async()
    {
        const string tag = "group-schedule-test";

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<JsonObject> ReadAsync(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
                return JsonNode.Parse(body)!.AsObject();
            }

            async Task<string> CreateBackupAsync(string name, string[] tags, bool ownSchedule = false)
            {
                var body = new JsonObject
                {
                    ["Backup"] = new JsonObject
                    {
                        ["Name"] = $"{name} {Guid.NewGuid():N}",
                        ["TargetURL"] = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "group-schedule", name)),
                        ["Sources"] = new JsonArray(this.DATAFOLDER),
                        ["Tags"] = new JsonArray(tags.Select(x => (JsonNode)x).ToArray()),
                        ["Settings"] = new JsonArray(new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" })
                    },
                    ["Schedule"] = ownSchedule ? new JsonObject { ["Repeat"] = "1D", ["Rule"] = "", ["Time"] = "2031-01-01T00:00:00Z" } : null
                };
                return (await ReadAsync(await httpClient.PostAsync("/api/v1/backups", Json(body)).ConfigureAwait(false)).ConfigureAwait(false))["ID"]!.ToString();
            }

            static string[] Strings(JsonNode? node) => node?.AsArray().Select(x => x!.ToString()).ToArray() ?? [];

            async Task<string[]> ProposedBackupIdsAsync()
                => JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/serverstate").ConfigureAwait(false))!["ProposedSchedule"]!
                    .AsArray().Select(x => x!["Item1"]!.ToString()).ToArray();

            async Task<string[]> WaitForProposedAsync(Func<string[], bool> done)
            {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                var ids = await ProposedBackupIdsAsync().ConfigureAwait(false);
                while (!done(ids) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    ids = await ProposedBackupIdsAsync().ConfigureAwait(false);
                }
                return ids;
            }

            var first = await CreateBackupAsync("first", [tag]).ConfigureAwait(false);
            var other = await CreateBackupAsync("other", ["something-else"], ownSchedule: true).ConfigureAwait(false);
            var second = await CreateBackupAsync("second", ["something-else", tag]).ConfigureAwait(false);

            var created = await ReadAsync(await httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject
            {
                ["Tags"] = new JsonArray(tag),
                ["Time"] = "2030-01-01T00:00:00Z",
                ["Repeat"] = "1D",
                ["AllowedDays"] = new JsonArray("Monday", "Friday")
            })).ConfigureAwait(false)).ConfigureAwait(false);
            var id = created["ID"]!.ToString();
            Assert.That(Strings(created["BackupIDs"]), Is.EqualTo(new[] { first, second }), "The backups with the tag, in the order they were created");

            var listed = JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/schedules").ConfigureAwait(false))!.AsArray();
            Assert.That(listed.Select(x => x!["ID"]!.ToString()), Is.EqualTo(new[] { id }), "Only the schedule for the tag is listed, not the schedule of a backup");

            var proposed = await WaitForProposedAsync(x => x.Contains(first) && x.Contains(second)).ConfigureAwait(false);
            Assert.That(proposed, Is.SupersetOf(new[] { first, second, other }), "The next runs should include the backups of the schedule for the tag");

            var changed = await ReadAsync(await httpClient.PutAsync($"/api/v1/schedule/{id}", Json(new JsonObject { ["Repeat"] = "2D" })).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(changed["Repeat"]!.ToString(), Is.EqualTo("2D"), "Repeat");
                Assert.That(Strings(changed["Tags"]), Is.EqualTo(new[] { tag }), "Tags are kept");
                Assert.That(changed["Time"]!.GetValue<DateTime>().ToUniversalTime(), Is.EqualTo(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)), "Time is kept");
                Assert.That(Strings(changed["AllowedDays"]), Has.Length.EqualTo(2), "AllowedDays are kept");
            });

            var backupScheduleId = JsonNode.Parse(await httpClient.GetStringAsync($"/api/v1/backup/{other}").ConfigureAwait(false))!["Schedule"]!["ID"]!.ToString();
            var refused = new (string What, Task<HttpResponseMessage> Request)[]
            {
                ("a tag of one backup", httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject { ["Tags"] = new JsonArray("ID=" + first), ["Time"] = "2030-01-01T00:00:00Z", ["Repeat"] = "1D" }))),
                ("no tags", httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject { ["Tags"] = new JsonArray(), ["Time"] = "2030-01-01T00:00:00Z", ["Repeat"] = "1D" }))),
                ("a tag with a comma", httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject { ["Tags"] = new JsonArray("a,b"), ["Time"] = "2030-01-01T00:00:00Z", ["Repeat"] = "1D" }))),
                ("a repetition that is not a time", httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject { ["Tags"] = new JsonArray(tag), ["Time"] = "2030-01-01T00:00:00Z", ["Repeat"] = "often" }))),
                ("no time", httpClient.PostAsync("/api/v1/schedules", Json(new JsonObject { ["Tags"] = new JsonArray(tag), ["Repeat"] = "1D" }))),
                ("changing the schedule of a backup", httpClient.PutAsync($"/api/v1/schedule/{backupScheduleId}", Json(new JsonObject { ["Repeat"] = "2D" }))),
                ("deleting the schedule of a backup", httpClient.DeleteAsync($"/api/v1/schedule/{backupScheduleId}")),
            };
            foreach (var (what, request) in refused)
                Assert.That((await request.ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), what);

            Assert.That((await httpClient.GetAsync("/api/v1/schedule/999999").ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/schedules").ConfigureAwait(false))!.AsArray(), Has.Count.EqualTo(1), "Refused requests store nothing");

            (await httpClient.DeleteAsync($"/api/v1/schedule/{id}").ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/schedules").ConfigureAwait(false))!.AsArray(), Is.Empty, "Deleted");
            proposed = await WaitForProposedAsync(x => !x.Contains(first)).ConfigureAwait(false);
            Assert.That(proposed, Does.Not.Contain(first).And.Contain(other), "The backup schedule stays and the schedule for the tag is gone");
        }).ConfigureAwait(false);
    }
}
