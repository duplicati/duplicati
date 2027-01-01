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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.Office365;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Restores events, contacts and planner tasks that look alike to a simulated tenant
/// </summary>
[NonParallelizable]
public class Office365SimilarItemsRestoreTests
{
    private const string USER = "users/user-1";
    private const string GROUP = "groups/group-1";

    /// <summary>
    /// Answers the Graph requests made when restoring to the user or the group
    /// </summary>
    private sealed class FakeGraph : HttpMessageHandler
    {
        /// <summary>
        /// The events, contacts or tasks that exist, in the order they were created
        /// </summary>
        public readonly List<JsonObject> Items = [];

        /// <summary>
        /// The requests the fake has no answer for
        /// </summary>
        public readonly List<string> UnexpectedRequests = [];

        /// <summary>
        /// The number of contacts in one page of a contact lookup, newest first
        /// </summary>
        public int ContactPageSize = int.MaxValue;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

            lock (Items)
            {
                switch (request.Method.Method, path)
                {
                    case ("GET", "/v1.0/users"):
                        return Values(new { id = "user-1", displayName = "User", userPrincipalName = "user@example.com", assignedLicenses = new[] { new { skuId = Guid.Empty } } });

                    case ("GET", "/v1.0/groups"):
                        return Values(new { id = "group-1", displayName = "Team", groupTypes = new[] { "Unified" }, mailEnabled = true, securityEnabled = false });

                    case ("GET", $"/v1.0/{USER}/calendars"):
                    case ("GET", $"/v1.0/{USER}/contactFolders"):
                    case ("GET", $"/v1.0/{GROUP}/planner/plans"):
                    case ("GET", "/v1.0/planner/plans/target/buckets"):
                        return Values(new { id = "target", name = "Restored", displayName = "Restored", title = "Restored" });

                    case ("GET", $"/v1.0/{USER}/calendars/target/calendarView"):
                        var from = ParseTime(query["startDateTime"]!);
                        var to = ParseTime(query["endDateTime"]!);
                        return Values([.. Items.Where(x => ParseTime(x["start"]!["dateTime"]!.GetValue<string>()) < to && ParseTime(x["end"]!["dateTime"]!.GetValue<string>()) > from)]);

                    case ("GET", $"/v1.0/{USER}/contactFolders/target/contacts"):
                        var filter = query["$filter"]!;
                        var email = Regex.Match(filter, "address eq '([^']*)'").Groups[1].Value;
                        var name = Regex.Match(filter, "displayName eq '([^']*)'").Groups[1].Value;
                        var skip = int.Parse(query["$skip"] ?? "0", CultureInfo.InvariantCulture);
                        var matches = Enumerable.Reverse(Items)
                            .Where(x => x["displayName"]!.GetValue<string>() == name || x["emailAddresses"]![0]!["address"]!.GetValue<string>() == email)
                            .Skip(skip)
                            .ToList();
                        if (matches.Count <= ContactPageSize)
                            return Values([.. matches]);

                        return Json(new Dictionary<string, object>
                        {
                            ["value"] = matches.Take(ContactPageSize),
                            ["@odata.nextLink"] = $"{request.RequestUri.GetLeftPart(UriPartial.Path)}?$filter={Uri.EscapeDataString(filter)}&$skip={skip + ContactPageSize}"
                        });

                    case ("GET", "/v1.0/planner/plans/target/tasks"):
                        return Values([.. Items]);

                    case ("POST", $"/v1.0/{USER}/calendars/target/events"):
                    case ("POST", $"/v1.0/{USER}/contactFolders/target/contacts"):
                    case ("POST", "/v1.0/planner/tasks"):
                        var created = JsonNode.Parse(body!)!.AsObject();
                        created["id"] = $"new{Items.Count}";
                        Items.Add(created);
                        return Json(created);
                }

                UnexpectedRequests.Add($"{request.Method} {path}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static DateTimeOffset ParseTime(string value)
            => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

        private static HttpResponseMessage Values(params object[] values) => Json(new { value = values });

        private static HttpResponseMessage Json(object value)
            => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// Restores items and checks that the restore has no problems
    /// </summary>
    /// <param name="graph">The simulated tenant</param>
    /// <param name="ignoreExisting">Whether the option to ignore existing items is set</param>
    /// <param name="target">The restore target, separated with <c>/</c></param>
    /// <param name="type">The type of the items</param>
    /// <param name="contentName">The name of the content file below the item, or <c>null</c> if the item is a file</param>
    /// <param name="items">The names and contents of the items</param>
    private static async Task RestoreAsync(FakeGraph graph, bool ignoreExisting, string target, string type, string? contentName, params (string Name, object Content)[] items)
    {
        var options = new Dictionary<string, string?>
        {
            ["office365-tenant-id"] = "tenant",
            ["office365-client-id"] = "client",
            ["office365-client-secret"] = "secret",
            ["office365-graph-base-url"] = "https://graph.simulated.test",
            [OptionsHelper.OFFICE_IGNORE_EXISTING_OPTION] = ignoreExisting.ToString(),
            ["overwrite"] = "true",
            ["machine-id"] = "test-machine",
        };

        var root = target.Replace('/', Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var messages = new List<LogEntry>();
        using (Log.StartIsolatingScope(true))
        using (Log.StartScope(messages.Add, x => x.Level >= LogMessageType.Warning))
        using (Office365TestSupport.UseGraphHandler(graph))
        using (var provider = new RestoreProvider($"office365://{Uri.EscapeDataString(root)}", options))
        {
            await provider.Initialize(CancellationToken.None);
            for (var i = 0; i < items.Length; i++)
            {
                var path = root + $"item{i}" + (contentName == null ? ".json" : Path.DirectorySeparatorChar);
                using (var stream = await provider.OpenWrite(path + contentName, CancellationToken.None))
                    await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(items[i].Content));
                await provider.WriteMetadata(path, new Dictionary<string, string?> { ["o365:Type"] = type, ["o365:Id"] = $"item{i}", ["o365:Name"] = items[i].Name }, false, false, false, CancellationToken.None);
            }

            await provider.Finalize(null, true, CancellationToken.None);
        }

        Assert.That(graph.UnexpectedRequests, Is.Empty);
        Assert.That(messages.Select(x => x.FormattedMessage), Is.Empty);
    }

    /// <summary>
    /// Restores items to an empty tenant, then again, then again with the option to ignore existing items
    /// </summary>
    private static async Task CheckAsync(string target, string type, string? contentName, params (string Name, object Content)[] items)
    {
        var graph = new FakeGraph();
        await RestoreAsync(graph, false, target, type, contentName, items);
        Assert.That(graph.Items, Has.Count.EqualTo(items.Length), "Items of the same backup are not duplicates of each other");

        await RestoreAsync(graph, false, target, type, contentName, items);
        Assert.That(graph.Items, Has.Count.EqualTo(items.Length), "Items from an earlier restore are not restored again");

        await RestoreAsync(graph, true, target, type, contentName, items);
        Assert.That(graph.Items, Has.Count.EqualTo(items.Length * 2), "Existing items are not looked for when they are ignored");
    }

    /// <summary>
    /// Creates an event of half an hour
    /// </summary>
    private static (string, object) Event(string subject, int hour) => (subject, new
    {
        id = $"event{hour}",
        iCalUId = $"uid{hour}",
        type = "singleInstance",
        subject,
        isAllDay = false,
        start = new { dateTime = $"2026-03-02T{hour}:00:00", timeZone = "UTC" },
        end = new { dateTime = $"2026-03-02T{hour}:30:00", timeZone = "UTC" }
    });

    /// <summary>
    /// Restores items to a tenant that has an item similar to the first ones, and checks that only the last one is created
    /// </summary>
    private static async Task CheckWithExistingAsync(object existing, string target, string type, string? contentName, params (string Name, object Content)[] items)
    {
        var graph = new FakeGraph();
        var seeded = JsonSerializer.SerializeToNode(existing)!.AsObject();
        seeded["id"] = "existing";
        graph.Items.Add(seeded);

        await RestoreAsync(graph, false, target, type, contentName, items);
        Assert.That(graph.Items, Has.Count.EqualTo(2), "Items similar to one that was there before the restore are skipped");
        Assert.That(graph.Items[0], Is.SameAs(seeded));
    }

    /// <summary>
    /// Creates a contact with one email address
    /// </summary>
    private static (string, object) Contact(string name, string email) => (name, new { id = email + name, displayName = name, emailAddresses = new[] { new { address = email, name } } });

    [Test]
    [Category("Office365")]
    public async Task EventsLikeOneThatWasThereBeforeAreSkipped()
        => await CheckWithExistingAsync(Event("1:1 meeting", 12).Item2, USER, "CalendarEvent", "content.json", Event("1:1 meeting", 10), Event("1:1 meeting", 14), Event("Dentist", 16));

    [Test]
    [Category("Office365")]
    public async Task ContactsLikeOneThatWasThereBeforeAreSkipped()
        => await CheckWithExistingAsync(Contact("John Smith", "old@example.com").Item2, USER, "UserContact", null,
            Contact("John Smith", "john@example.com"), Contact("John Smith", "js@example.org"), Contact("Ann", "ann@example.com"));

    [Test]
    [Category("Office365")]
    public async Task PlannerTasksLikeOneThatWasThereBeforeAreSkipped()
        => await CheckWithExistingAsync(new { title = "Review" }, GROUP, "UserPlannerTasks", "task.json", ("Review", new { title = "Review" }), ("Review", new { title = "Review" }), ("Publish", new { title = "Publish" }));

    [Test]
    [Category("Office365")]
    public async Task ContactsThatWereThereBeforeAreFoundBehindAPageOfRestoredContacts()
    {
        var names = new[] { "Ben", "Eve", "Fay", "Gus" };
        var graph = new FakeGraph { ContactPageSize = 1 };
        foreach (var name in names)
            graph.Items.Add(JsonSerializer.SerializeToNode(Contact(name, $"{name}@example.org").Item2)!.AsObject());

        // The lookup for a contact that was there before also matches the restored contacts by
        // email address, and one of them fills the first page. The order of the restore is not
        // fixed, so there are several of each to make it all but certain that one of the former
        // is restored after one of the latter
        await RestoreAsync(graph, false, USER, "UserContact", null,
            [.. names.Select(x => Contact(x, "info@example.com")), .. new[] { "Ann", "Cat", "Dan", "Hal" }.Select(x => Contact(x, "info@example.com"))]);

        Assert.That(graph.Items.Select(x => x["displayName"]!.GetValue<string>()), Is.EquivalentTo(new[] { "Ben", "Eve", "Fay", "Gus", "Ann", "Cat", "Dan", "Hal" }));
    }

    [Test]
    [Category("Office365")]
    public async Task EventInTwoCalendarsOfTheBackupIsRestoredOnce()
    {
        var graph = new FakeGraph();
        await RestoreAsync(graph, false, USER, "CalendarEvent", "content.json", Event("Planning", 10), Event("Planning", 10), Event("Planning", 14));
        Assert.That(graph.Items.Select(x => x["iCalUId"]!.GetValue<string>()), Is.EquivalentTo(new[] { "uid10", "uid14" }));
    }

    [Test]
    [Category("Office365")]
    public async Task EventsWithTheSameSubjectOnOneDayAreAllRestored()
    {
        await CheckAsync(USER, "CalendarEvent", "content.json", Event("1:1 meeting", 10), Event("1:1 meeting", 14), Event("Dentist", 16));
    }

    [Test]
    [Category("Office365")]
    public async Task ContactsWithTheSameNameOrEmailAreAllRestored()
    {
        await CheckAsync(USER, "UserContact", null,
            Contact("John Smith", "john@example.com"), Contact("John Smith", "js@example.org"),
            Contact("Ann", "info@example.com"), Contact("Ben", "info@example.com"));
    }

    [Test]
    [Category("Office365")]
    public async Task PlannerTasksWithTheSameTitleAreAllRestored()
        => await CheckAsync(GROUP, "UserPlannerTasks", "task.json", ("Review", new { title = "Review" }), ("Review", new { title = "Review" }), ("Publish", new { title = "Publish" }));
}
