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
    /// A calendar that lists its events in small pages, with weekly series only. As Google
    /// does, it makes the id of a new event from its iCalUID, refuses an id that is in use,
    /// and keeps a deleted event as cancelled without listing it.
    /// </summary>
    private sealed class FakeCalendar : GoogleRestoreFake
    {
        private const int PAGE_SIZE = 2;
        private const int INSTANCE_SEQUENCE = 3;
        private const string EVENTS = $"/calendar/v3/calendars/{CALENDAR}/events";

        /// <summary>
        /// The events in the calendar
        /// </summary>
        public readonly List<JsonObject> Events = [];

        private const string ICALUID_SUFFIX = "@google.com";

        /// <summary>
        /// Whether new series are refused
        /// </summary>
        public bool RejectSeries;

        /// <summary>
        /// The number of times the events were listed
        /// </summary>
        public int ListRequests;

        private int _nextId;

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            var eventPath = request.Path.StartsWith(EVENTS + "/", StringComparison.Ordinal) ? request.Path[(EVENTS.Length + 1)..] : null;
            switch (request.Method, request.Path)
            {
                case ("GET", _) when eventPath?.EndsWith("/instances", StringComparison.Ordinal) == true:
                    var series = Events.Single(x => Text(x, "id") == eventPath[..^"/instances".Length] && x["recurrence"] != null);
                    return Json(new { items = Instances(series, request.Query["originalStart"]!) });

                case ("GET", _) when eventPath != null:
                    return Events.FirstOrDefault(x => Text(x, "id") == eventPath) is { } found
                        ? Json(found)
                        : GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.NotFound, "notFound", "Not Found");

                case ("PUT", _) when eventPath != null:
                    var changed = JsonNode.Parse(request.Body)!.AsObject();
                    var current = Events.FirstOrDefault(x => Text(x, "id") == eventPath);

                    // An occurrence that was never changed is not stored, but can be updated
                    var currentSequence = current == null ? INSTANCE_SEQUENCE : current["sequence"]?.GetValue<int>() ?? 0;
                    if (current == null && !Events.Any(x => x["recurrence"] != null && eventPath.StartsWith(Text(x, "id") + "_", StringComparison.Ordinal)))
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.NotFound, "notFound", "Not Found");
                    if (Text(changed, "id") != eventPath || (changed["sequence"]?.GetValue<int>() ?? 0) < currentSequence)
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "invalid", "Invalid sequence value.");
                    if (current != null)
                        Events.Remove(current);
                    Events.Add(changed);
                    return Json(changed);

                case ("GET", "/calendar/v3/users/me/calendarList"):
                    return Json(new { items = new[] { new { id = CALENDAR, summary = "Restored" } } });

                case ("GET", EVENTS):
                    ListRequests++;
                    var uid = request.Query.GetValueOrDefault("iCalUID");
                    var offset = int.Parse(request.Query.GetValueOrDefault("pageToken") ?? "0");
                    var showDeleted = request.Query.GetValueOrDefault("showDeleted") == "true";
                    var matches = Events
                        .Where(x => uid == null || Text(x, "iCalUID") == uid)
                        .Where(x => showDeleted || x["recurringEventId"] != null || Text(x, "status") != "cancelled")
                        .ToList();
                    return Json(new
                    {
                        items = matches.Skip(offset).Take(PAGE_SIZE),
                        nextPageToken = offset + PAGE_SIZE < matches.Count ? (offset + PAGE_SIZE).ToString() : null
                    });

                case ("POST", EVENTS):
                    var created = JsonNode.Parse(request.Body)!.AsObject();
                    if (created["recurringEventId"] != null)
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.NotFound, "notFound", "Not Found");
                    if (RejectSeries && created["recurrence"] != null)
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "invalid", "The series is refused");

                    var newId = Text(created, "iCalUID") is { } newUid && newUid.EndsWith(ICALUID_SUFFIX, StringComparison.Ordinal)
                        ? newUid[..^ICALUID_SUFFIX.Length]
                        : $"new{++_nextId}";
                    if (Events.Any(x => Text(x, "id") == newId))
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.Conflict, "duplicate", "The requested identifier already exists.");

                    created["id"] = newId;
                    created["iCalUID"] ??= newId + ICALUID_SUFFIX;

                    // An id of the form of an occurrence makes the event an occurrence of the
                    // series it names, also when the calendar does not have the series
                    var separator = newId.LastIndexOf('_');
                    if (separator > 0 && created["recurrence"] == null && newId.Length > separator + 8 && newId[(separator + 1)..].Take(8).All(char.IsDigit))
                    {
                        var seriesId = newId[..separator];
                        if (Events.Any(x => Text(x, "id") == seriesId && x["recurrence"] != null))
                            return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.Conflict, "duplicate", "The requested identifier already exists.");
                        created["iCalUID"] = seriesId + ICALUID_SUFFIX;
                        created["recurringEventId"] = seriesId;
                        created["originalStartTime"] = OriginalStart(newId[(separator + 1)..]);
                    }

                    // A new series takes over the occurrences that were there without it, and
                    // puts them back at their original start
                    if (created["recurrence"] != null)
                        foreach (var orphan in Events.Where(x => Text(x, "recurringEventId") == newId && x["originalStartTime"] != null))
                        {
                            orphan["start"] = orphan["originalStartTime"]!.DeepClone();
                            orphan["end"] = orphan["originalStartTime"]!.DeepClone();
                        }
                    Events.Add(created);
                    return Json(created);

                default:
                    return null;
            }
        }

        /// <summary>
        /// Gets the occurrence of a weekly series with an original start, if the series has one
        /// </summary>
        private IEnumerable<JsonObject> Instances(JsonObject series, string originalStart)
        {
            var seriesStart = series["start"]!.AsObject();
            var isAllDay = seriesStart["date"] != null;
            var first = ParseTime(Text(seriesStart, isAllDay ? "date" : "dateTime")!);
            var start = ParseTime(originalStart);
            if (start < first || (start - first).Ticks % TimeSpan.FromDays(7).Ticks != 0)
                return [];

            var id = $"{Text(series, "id")}_{start.UtcDateTime.ToString(isAllDay ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}";
            if (Events.FirstOrDefault(x => Text(x, "id") == id) is { } changed)
                return Text(changed, "status") == "cancelled" ? [] : [changed];

            var time = isAllDay
                ? new JsonObject { ["date"] = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new JsonObject { ["dateTime"] = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) };

            return [new JsonObject
            {
                ["id"] = id,
                ["etag"] = "\"instance\"",
                ["status"] = "confirmed",
                ["summary"] = Text(series, "summary"),
                ["iCalUID"] = Text(series, "iCalUID"),
                ["recurringEventId"] = Text(series, "id"),
                ["sequence"] = INSTANCE_SEQUENCE,
                ["originalStartTime"] = time,
                ["start"] = time.DeepClone(),
                ["end"] = time.DeepClone()
            }];
        }

        /// <summary>
        /// Gets the original start that the time part of an occurrence id stands for
        /// </summary>
        private static JsonObject OriginalStart(string time)
            => time.Length == 8
                ? new JsonObject { ["date"] = $"{time[..4]}-{time[4..6]}-{time[6..8]}" }
                : new JsonObject { ["dateTime"] = DateTimeOffset.ParseExact(time, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) };

        private static DateTimeOffset ParseTime(string value)
            => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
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
            Sequence = 1,
            ETag = "\"source\"",
            Start = new EventDateTime { DateTimeRaw = "2026-03-10T14:00:00+01:00", TimeZone = "Europe/Copenhagen" },
            End = new EventDateTime { DateTimeRaw = "2026-03-10T15:00:00+01:00", TimeZone = "Europe/Copenhagen" }
        };

    /// <summary>
    /// Creates the cancelled occurrence of a series on 2026-03-16, with only the fields Google promises
    /// </summary>
    private static Event CancelledOccurrence(string seriesId)
        => new()
        {
            Id = $"{seriesId}_20260316T080000Z",
            RecurringEventId = seriesId,
            OriginalStartTime = new EventDateTime { DateTimeRaw = "2026-03-16T09:00:00+01:00", TimeZone = "Europe/Copenhagen" },
            Status = "cancelled"
        };

    /// <summary>
    /// Builds the restored items of an event, as the backup stores them
    /// </summary>
    private static IEnumerable<GoogleRestoreTestSupport.Item> Items(Event evt)
    {
        yield return new($"Calendar/source/{evt.Id}/", "CalendarEvent", null, new Dictionary<string, string?> { ["gsuite:Id"] = evt.Id });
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
        Assert.That(calendar.Events, Has.Count.EqualTo(ids.Length * 2));
        Assert.That(calendar.Events.Count(x => x["recurrence"] == null && x["recurringEventId"] == null), Is.Zero, "The occurrences are not added as events of their own");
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
    public async Task SeriesIsSkippedWithWarningWhenTheCalendarRefusesItsId()
    {
        // Another event has the id that Google makes from the iCalUID of the series
        var calendar = new FakeCalendar();
        calendar.Events.Add(new JsonObject { ["id"] = "weekly", ["iCalUID"] = "imported@example.com", ["status"] = "confirmed" });
        var messages = await GoogleRestoreTestSupport.RestoreAsync(calendar, false, Items(Series("weekly")));

        Assert.That(calendar.UnexpectedRequests, Is.Empty);
        Assert.That(calendar.Events, Has.Count.EqualTo(1));
        var problems = messages.Where(x => x.Level >= LogMessageType.Warning).ToList();
        Assert.That(problems.Select(x => (x.Level, x.Id)), Is.EqualTo(new[] { (LogMessageType.Warning, "CreateEventConflict") }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangedAndCancelledOccurrencesAreAppliedToTheRestoredSeries(bool ignoreExisting)
    {
        var calendar = new FakeCalendar();
        Event[] events = [CancelledOccurrence("weekly"), MovedOccurrence("weekly"), Series("weekly"), Series("unchanged")];
        await RestoreAsync(calendar, ignoreExisting, events);

        var series = calendar.Events.Single(x => x["recurrence"] != null && Text(x, "summary") == "weekly");
        var occurrences = calendar.Events.Where(x => x["recurringEventId"] != null).ToDictionary(x => Text(x, "id")!);
        Assert.That(calendar.Events, Has.Count.EqualTo(4));
        Assert.That(occurrences.Keys, Is.EquivalentTo(new[] { $"{series["id"]}_20260309T080000Z", $"{series["id"]}_20260316T080000Z" }));

        var moved = occurrences[$"{series["id"]}_20260309T080000Z"];
        Assert.That(Text(moved, "summary"), Is.EqualTo("weekly (moved)"));
        Assert.That(DateTimeOffset.Parse(Text(moved["start"]!.AsObject(), "dateTime")!, CultureInfo.InvariantCulture), Is.EqualTo(new DateTimeOffset(2026, 3, 10, 13, 0, 0, TimeSpan.Zero)));
        Assert.That(moved["etag"], Is.Null, "The etag of the source would make the update fail");
        Assert.That(Text(occurrences[$"{series["id"]}_20260316T080000Z"], "status"), Is.EqualTo("cancelled"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task EventThatWasDeletedInTheCalendarIsRestored()
    {
        Event Single() => new()
        {
            Id = "single",
            ICalUID = "single@google.com",
            Status = "confirmed",
            Summary = "single",
            Start = new EventDateTime { DateTimeRaw = "2026-03-05T12:00:00+01:00" },
            End = new EventDateTime { DateTimeRaw = "2026-03-05T13:00:00+01:00" }
        };

        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Single(), Series("weekly"));

        // Google keeps a deleted event as cancelled, with a higher sequence
        foreach (var evt in calendar.Events)
        {
            evt["status"] = "cancelled";
            evt["sequence"] = 3;
            evt["summary"] = "deleted";
        }

        await RestoreAsync(calendar, false, Single(), Series("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        Assert.That(calendar.Events.Select(x => Text(x, "status")), Is.All.EqualTo("confirmed"));
        Assert.That(calendar.Events.Select(x => Text(x, "summary")), Is.EquivalentTo(new[] { "single", "weekly" }));
        Assert.That(calendar.Events.Count(x => x["recurrence"] != null), Is.EqualTo(1));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceChangedInTheCalendarIsKept()
    {
        var calendar = new FakeCalendar();
        Event[] events = [Series("weekly"), MovedOccurrence("weekly"), CancelledOccurrence("weekly")];
        await RestoreAsync(calendar, false, events);
        calendar.Events.Single(x => Text(x, "summary") == "weekly (moved)")["summary"] = "changed after the restore";

        await RestoreAsync(calendar, false, events);
        Assert.That(calendar.Events, Has.Count.EqualTo(3), "Nothing is restored twice");
        Assert.That(calendar.Events.Select(x => Text(x, "summary")), Has.One.EqualTo("changed after the restore"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceChangedInTheCalendarIsNotCancelled()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"));
        calendar.Events.Add(new JsonObject
        {
            ["id"] = "changed",
            ["iCalUID"] = "weekly@google.com",
            ["recurringEventId"] = calendar.Events[0]["id"]!.GetValue<string>(),
            ["originalStartTime"] = new JsonObject { ["dateTime"] = "2026-03-16T08:00:00Z" },
            ["status"] = "confirmed"
        });

        // The cancelled occurrence has no iCalUID, so the one of its series has to be used
        await RestoreAsync(calendar, false, CancelledOccurrence("weekly"), Series("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        Assert.That(calendar.Events.Select(x => Text(x, "status")), Has.None.EqualTo("cancelled"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrencesOfASeriesThatIsNotRestoredAreSkipped()
    {
        var calendar = new FakeCalendar { RejectSeries = true };
        var messages = await GoogleRestoreTestSupport.RestoreAsync(calendar, false, new[] { MovedOccurrence("weekly"), Series("weekly") }.SelectMany(Items));

        Assert.That(calendar.Events, Is.Empty, "The occurrence does not become a single event");
        Assert.That(messages.Select(x => x.Id), Has.One.EqualTo("RestoreCalendarEventsFailed").And.One.EqualTo("RestoreOccurrenceSeriesNotRestored"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceIsAppliedToASeriesThatIsAlreadyThere()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"));
        await RestoreAsync(calendar, false, MovedOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        Assert.That(calendar.Events.Single(x => x["recurrence"] == null)["recurringEventId"]!.GetValue<string>(), Is.EqualTo(Text(calendar.Events.Single(x => x["recurrence"] != null), "id")));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task CancelledOccurrenceIsAppliedToASeriesThatIsAlreadyThere()
    {
        // The calendar the backup was made from, where the series still has its id
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"));
        calendar.Events[0]["id"] = "weekly";

        // The cancelled occurrence has no iCalUID, so the series can only be found by its id
        await RestoreAsync(calendar, false, CancelledOccurrence("weekly"));
        await RestoreAsync(calendar, false, CancelledOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        var cancelled = calendar.Events.Single(x => x["recurrence"] == null);
        Assert.That(Text(cancelled, "id"), Is.EqualTo("weekly_20260316T080000Z"));
        Assert.That(Text(cancelled, "status"), Is.EqualTo("cancelled"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task CancelledOccurrenceIsNotAppliedToAnExistingSeriesWhenExistingItemsAreIgnored()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"));
        calendar.Events[0]["id"] = "weekly";

        await RestoreAsync(calendar, true, CancelledOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(1));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task CalendarIsAskedOnceForASeriesAndItsOccurrences()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"), MovedOccurrence("weekly"), CancelledOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(3));
        Assert.That(calendar.ListRequests, Is.EqualTo(1));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceOfAnAllDaySeriesIsRestored()
    {
        var series = Series("holiday");
        series.Start = new EventDateTime { Date = "2026-03-02" };
        series.End = new EventDateTime { Date = "2026-03-03" };
        var occurrence = MovedOccurrence("holiday");
        occurrence.OriginalStartTime = new EventDateTime { Date = "2026-03-09" };
        occurrence.Start = new EventDateTime { Date = "2026-03-11" };
        occurrence.End = new EventDateTime { Date = "2026-03-12" };

        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, occurrence, series);

        var restored = calendar.Events.Single(x => x["recurringEventId"] != null);
        Assert.That(Text(restored, "id"), Does.EndWith("_20260309"));
        Assert.That(Text(restored["start"]!.AsObject(), "date"), Is.EqualTo("2026-03-11"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrencesWithoutTheirSeriesAreRestoredAsSingleEvents()
    {
        // The user was invited to two occurrences of the series, not to the series
        var second = MovedOccurrence("weekly");
        second.Id = "weekly_20260323T080000Z";
        second.OriginalStartTime = new EventDateTime { DateTimeRaw = "2026-03-23T09:00:00+01:00" };
        Event[] CreateEvents() => [MovedOccurrence("weekly"), second, CancelledOccurrence("weekly")];

        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, CreateEvents());
        await RestoreAsync(calendar, false, CreateEvents());

        // Google stores them as occurrences of the series the calendar does not have
        Assert.That(calendar.Events.Select(x => Text(x, "id")), Is.EquivalentTo(new[] { "weekly_20260309T080000Z", "weekly_20260323T080000Z" }));
        Assert.That(calendar.Events.Select(x => Text(x, "recurringEventId")), Is.All.EqualTo("weekly"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task SeriesRestoredOverAnOccurrenceWithoutItsSeriesKeepsTheChange()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, MovedOccurrence("weekly"));

        // The new series puts the occurrence back at its original start, but it is still listed as changed
        await RestoreAsync(calendar, false, Series("weekly"), MovedOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        var moved = calendar.Events.Single(x => x["recurringEventId"] != null);
        Assert.That(DateTimeOffset.Parse(Text(moved["start"]!.AsObject(), "dateTime")!, CultureInfo.InvariantCulture), Is.EqualTo(new DateTimeOffset(2026, 3, 10, 13, 0, 0, TimeSpan.Zero)));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceIsCopiedWhenItsSeriesIsThereAndExistingItemsAreIgnored()
    {
        var calendar = new FakeCalendar();
        await RestoreAsync(calendar, false, Series("weekly"));
        await RestoreAsync(calendar, true, MovedOccurrence("weekly"));

        Assert.That(calendar.Events, Has.Count.EqualTo(2));
        var copy = calendar.Events.Single(x => x["recurrence"] == null);
        Assert.That(copy["recurringEventId"], Is.Null, "The copy is a single event");
        Assert.That(Text(copy, "summary"), Is.EqualTo("weekly (moved)"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task SecondRestoreMakesCopiesWithTheirOccurrencesWhenExistingItemsAreIgnored()
    {
        var calendar = new FakeCalendar();
        Event[] CreateEvents() => [Series("weekly"), MovedOccurrence("weekly"), CancelledOccurrence("weekly")];
        await RestoreAsync(calendar, true, CreateEvents());
        await RestoreAsync(calendar, true, CreateEvents());

        var series = calendar.Events.Where(x => x["recurrence"] != null).Select(x => Text(x, "id")).ToList();
        Assert.That(series, Has.Count.EqualTo(2));
        Assert.That(calendar.Events, Has.Count.EqualTo(6));
        foreach (var id in series)
            Assert.That(calendar.Events.Where(x => Text(x, "recurringEventId") == id).Select(x => Text(x, "status")), Is.EquivalentTo(new[] { "confirmed", "cancelled" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task OccurrenceTheSeriesDoesNotHaveIsReported()
    {
        var occurrence = MovedOccurrence("weekly");
        occurrence.OriginalStartTime = new EventDateTime { DateTimeRaw = "2026-03-11T09:00:00+01:00" };

        var calendar = new FakeCalendar();
        var messages = await GoogleRestoreTestSupport.RestoreAsync(calendar, false, new[] { Series("weekly"), occurrence }.SelectMany(Items));

        Assert.That(messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.Id), Is.EqualTo(new[] { "RestoreOccurrenceNotFound" }));
        Assert.That(calendar.Events, Has.Count.EqualTo(1));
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
        Assert.That(calendar.Events.Select(x => Text(x, "id")).Distinct().Count(), Is.EqualTo(events.Length * 2), "The copies have ids of their own");
    }
}
