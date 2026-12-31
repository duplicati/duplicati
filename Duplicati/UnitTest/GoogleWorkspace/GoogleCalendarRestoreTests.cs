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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Google.Apis.Calendar.v3.Data;
using NUnit.Framework;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores calendar events to a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleCalendarRestoreTests
{
    /// <summary>
    /// The calendar events are restored to when the target is the user
    /// </summary>
    private const string CALENDAR = "restored-calendar";

    /// <summary>
    /// A calendar that lists its events in small pages
    /// </summary>
    private sealed class FakeCalendar : GoogleRestoreFake
    {
        private const int PAGE_SIZE = 2;
        private const string EVENTS = $"/calendar/v3/calendars/{CALENDAR}/events";

        /// <summary>
        /// The events in the calendar
        /// </summary>
        public readonly List<JsonObject> Events = [];

        /// <summary>
        /// Whether a new event is refused when the calendar has an event with its iCalUID
        /// </summary>
        public bool RejectUsedICalUID;

        private int _nextId;

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/calendar/v3/users/me/calendarList"):
                    return Json(new { items = new[] { new { id = CALENDAR, summary = "Restored" } } });

                case ("GET", EVENTS):
                    var uid = request.Query.GetValueOrDefault("iCalUID");
                    var offset = int.Parse(request.Query.GetValueOrDefault("pageToken") ?? "0");
                    var matches = Events.Where(x => uid == null || Text(x, "iCalUID") == uid).ToList();
                    return Json(new
                    {
                        items = matches.Skip(offset).Take(PAGE_SIZE),
                        nextPageToken = offset + PAGE_SIZE < matches.Count ? (offset + PAGE_SIZE).ToString() : null
                    });

                case ("POST", EVENTS):
                    var created = JsonNode.Parse(request.Body)!.AsObject();
                    if (RejectUsedICalUID && Events.Any(x => Text(x, "iCalUID") == Text(created, "iCalUID")))
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.Conflict, "duplicate", "The requested identifier already exists.");
                    created["id"] = $"new{++_nextId}";
                    Events.Add(created);
                    return Json(created);

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Reads a text property of an event
    /// </summary>
    private static string? Text(JsonObject evt, string name) => evt[name]?.GetValue<string>();

    /// <summary>
    /// Creates a weekly series that starts on Monday 2026-03-02 at 09:00
    /// </summary>
    private static Event Series(string id)
        => new()
        {
            Id = id,
            ICalUID = $"{id}@google.com",
            Status = "confirmed",
            Summary = id,
            Recurrence = ["RRULE:FREQ=WEEKLY"],
            Start = new EventDateTime { DateTimeRaw = "2026-03-02T09:00:00+01:00", TimeZone = "Europe/Copenhagen" },
            End = new EventDateTime { DateTimeRaw = "2026-03-02T10:00:00+01:00", TimeZone = "Europe/Copenhagen" }
        };

    /// <summary>
    /// Creates the occurrence of a series on 2026-03-09, moved to the next day
    /// </summary>
    private static Event MovedOccurrence(string seriesId)
        => new()
        {
            Id = $"{seriesId}_20260309T080000Z",
            ICalUID = $"{seriesId}@google.com",
            RecurringEventId = seriesId,
            OriginalStartTime = new EventDateTime { DateTimeRaw = "2026-03-09T09:00:00+01:00", TimeZone = "Europe/Copenhagen" },
            Status = "confirmed",
            Summary = $"{seriesId} (moved)",
            Start = new EventDateTime { DateTimeRaw = "2026-03-10T14:00:00+01:00", TimeZone = "Europe/Copenhagen" },
            End = new EventDateTime { DateTimeRaw = "2026-03-10T15:00:00+01:00", TimeZone = "Europe/Copenhagen" }
        };

    /// <summary>
    /// Builds the restored items of an event, as the backup stores them
    /// </summary>
    private static IEnumerable<GoogleRestoreTestSupport.Item> Items(Event evt)
    {
        yield return new($"Calendar/source/{evt.Id}/", "CalendarEvent", null, new Dictionary<string, string?>());
        yield return new($"Calendar/source/{evt.Id}/content.json", "CalendarEventContent", JsonSerializer.SerializeToUtf8Bytes(evt), new Dictionary<string, string?>());
    }

    /// <summary>
    /// Restores events and checks that the restore has no problems
    /// </summary>
    private static async Task RestoreAsync(FakeCalendar calendar, bool ignoreExisting, params Event[] events)
    {
        var messages = await GoogleRestoreTestSupport.RestoreAsync(calendar, ignoreExisting, events.SelectMany(Items));
        Assert.That(calendar.UnexpectedRequests, Is.Empty);
        Assert.That(messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage), Is.Empty);
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task SeriesIsRestoredWhenOneOfItsOccurrencesWasChanged()
    {
        // The items have no fixed order, so use enough series to have occurrences ahead of their series
        var ids = Enumerable.Range(0, 20).Select(x => $"series{x}").ToArray();
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, ids.SelectMany(x => new[] { MovedOccurrence(x), Series(x) }).ToArray());

        Assert.That(calendar.Events.Where(x => x["recurrence"] != null).Select(x => Text(x, "summary")), Is.EquivalentTo(ids));
        Assert.That(calendar.Events, Has.Count.EqualTo(ids.Length), "The occurrences are not added as events of their own");
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task SeriesIsRestoredWhenOnlyAnOccurrenceExists()
    {
        var calendar = new FakeCalendar();
        calendar.Events.Add(new JsonObject { ["id"] = "x", ["iCalUID"] = "weekly@google.com", ["recurringEventId"] = "gone" });
        await RestoreAsync(calendar, false, Series("weekly"));

        Assert.That(calendar.Events.Count(x => x["recurrence"] != null), Is.EqualTo(1));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task SeriesIsSkippedWithWarningWhenTheCalendarRefusesItsICalUID()
    {
        var calendar = new FakeCalendar { RejectUsedICalUID = true };
        calendar.Events.Add(new JsonObject { ["id"] = "x", ["iCalUID"] = "weekly@google.com", ["recurringEventId"] = "gone" });
        var messages = await GoogleRestoreTestSupport.RestoreAsync(calendar, false, Items(Series("weekly")));

        Assert.That(calendar.UnexpectedRequests, Is.Empty);
        Assert.That(calendar.Events, Has.Count.EqualTo(1));
        var problems = messages.Where(x => x.Level >= LogMessageType.Warning).ToList();
        Assert.That(problems.Select(x => (x.Level, x.Id)), Is.EqualTo(new[] { (LogMessageType.Warning, "CreateEventConflict") }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ExistingEventsAreNotRestoredAgain()
    {
        // More events than fit on the first page of the listing
        var events = Enumerable.Range(0, 7).Select(x => Series($"series{x}")).ToArray();
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, events);
        Assert.That(calendar.Events, Has.Count.EqualTo(events.Length));

        await RestoreAsync(calendar, false, events);
        Assert.That(calendar.Events, Has.Count.EqualTo(events.Length), "The second restore finds all events");

        await RestoreAsync(calendar, true, events);
        Assert.That(calendar.Events, Has.Count.EqualTo(events.Length * 2), "Existing events are not looked for when they are ignored");
    }
}
