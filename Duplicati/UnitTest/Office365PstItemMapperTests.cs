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
using System.Linq;
using System.Text.Json;
using Duplicati.Proprietary.Office365;
using NUnit.Framework;
using PstBuilder.Messaging;

namespace Duplicati.UnitTest;

/// <summary>
/// Maps the Graph JSON of a backup to the items of an Outlook data file
/// </summary>
[Category("Office365")]
public class Office365PstItemMapperTests
{
    private static JsonElement Json(string json)
        => JsonDocument.Parse(json).RootElement.Clone();

    private static DateTime Utc(int year, int month, int day, int hour, int minute)
        => new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static string Time(string dateTime, string zone)
        => $"{{\"dateTime\":\"{dateTime}.0000000\",\"timeZone\":\"{zone}\"}}";

    [Test]
    public void MessageStateReadsMailboxProperties()
    {
        var index = Conversation.CreateIndex(Utc(2024, 1, 2, 3, 0), Guid.NewGuid());
        var state = PstItemMapper.ToMessageState(Json(
            "{\"isRead\":false,\"importance\":\"high\",\"categories\":[\"Red\",\"\",\"Blue team\"]," +
            "\"flag\":{\"flagStatus\":\"complete\",\"completedDateTime\":" + Time("2024-01-05T10:00:00", "UTC") + "}," +
            "\"conversationIndex\":\"" + Convert.ToBase64String(index) + "\",\"internetMessageId\":\"<a@example.com>\"," +
            "\"receivedDateTime\":\"2024-01-02T03:04:06Z\",\"sentDateTime\":\"2024-01-02T03:04:05Z\"}"));

        Assert.That(state.IsRead, Is.False);
        Assert.That(state.Importance, Is.EqualTo(2));
        Assert.That(state.Categories, Is.EqualTo(new[] { "Red", "Blue team" }));
        Assert.That(state.Flag, Is.EqualTo(FollowUpFlag.Complete));
        Assert.That(state.FlagCompletedUtc, Is.EqualTo(Utc(2024, 1, 5, 10, 0)));
        Assert.That(state.ConversationIndex, Is.EqualTo(index));
        Assert.That(state.InternetMessageId, Is.EqualTo("<a@example.com>"));
        Assert.That(state.ReceivedUtc, Is.EqualTo(new DateTime(2024, 1, 2, 3, 4, 6, DateTimeKind.Utc)));
    }

    [Test]
    public void MessageStateLeavesOutWhatIsMissingOrInvalid()
    {
        var state = PstItemMapper.ToMessageState(Json("{\"flag\":{\"flagStatus\":\"notFlagged\"},\"conversationIndex\":\"not base64!\",\"importance\":\"odd\"}"));

        Assert.That(state.IsRead, Is.Null);
        Assert.That(state.IsDraft, Is.Null);
        Assert.That(state.Importance, Is.Null);
        Assert.That(state.Categories, Is.Empty);
        Assert.That(state.Flag, Is.EqualTo(FollowUpFlag.None));
        Assert.That(state.ConversationIndex, Is.Null);
        Assert.That(state.ReceivedUtc, Is.Null);
    }

    [Test]
    public void MeetingKeepsItsPeopleZoneAndReminder()
    {
        var item = PstItemMapper.ToAppointment(Json(
            "{\"id\":\"e1\",\"type\":\"singleInstance\",\"subject\":\"Møde\"," +
            "\"start\":" + Time("2026-05-04T08:00:00", "UTC") + ",\"end\":" + Time("2026-05-04T09:00:00", "UTC") + ",\"isAllDay\":false," +
            "\"location\":{\"displayName\":\"HQ\"},\"showAs\":\"tentative\",\"importance\":\"high\",\"sensitivity\":\"private\",\"categories\":[\"Red\"]," +
            "\"organizer\":{\"emailAddress\":{\"name\":\"Olga\",\"address\":\"olga@example.com\"}}," +
            "\"attendees\":[{\"type\":\"required\",\"emailAddress\":{\"name\":\"Olga\",\"address\":\"OLGA@example.com\"}}," +
            "{\"type\":\"required\",\"emailAddress\":{\"name\":\"Rita\",\"address\":\"rita@example.com\"}}," +
            "{\"type\":\"optional\",\"emailAddress\":{\"name\":\"Otto\",\"address\":\"otto@example.com\"}}," +
            "{\"type\":\"resource\",\"emailAddress\":{\"address\":\"room@example.com\"}}]," +
            "\"responseStatus\":{\"response\":\"tentativelyAccepted\"}," +
            "\"body\":{\"contentType\":\"html\",\"content\":\"<p>Agenda</p>\"},\"bodyPreview\":\"Agenda\"," +
            "\"originalStartTimeZone\":\"Romance Standard Time\",\"isReminderOn\":true,\"reminderMinutesBeforeStart\":30,\"isCancelled\":true}"));

        Assert.That(item.Subject, Is.EqualTo("Møde"));
        Assert.That(item.StartUtc, Is.EqualTo(Utc(2026, 5, 4, 8, 0)));
        Assert.That(item.EndUtc, Is.EqualTo(Utc(2026, 5, 4, 9, 0)));
        Assert.That(item.Location, Is.EqualTo("HQ"));
        Assert.That(item.BusyStatus, Is.EqualTo(1));
        Assert.That(item.Importance, Is.EqualTo(2));
        Assert.That(item.Sensitivity, Is.EqualTo(2));
        Assert.That(item.Categories, Is.EqualTo(new[] { "Red" }));
        Assert.That(item.BodyHtml, Is.EqualTo("<p>Agenda</p>"));
        Assert.That(item.Body, Is.EqualTo("Agenda"));
        Assert.That(item.ReminderMinutesBeforeStart, Is.EqualTo(30));
        Assert.That(item.IsCancelled, Is.True);
        Assert.That(item.Recurrence, Is.Null);

        // The organizer is listed among the attendees by Graph, but is not an attendee of the appointment
        Assert.That(item.OrganizerEmail, Is.EqualTo("olga@example.com"));
        Assert.That(item.Response, Is.EqualTo(MeetingResponse.Tentative));
        Assert.That(item.Attendees.Select(x => x.EmailAddress), Is.EqualTo(new[] { "rita@example.com", "otto@example.com", "room@example.com" }));
        Assert.That(item.Attendees.Select(x => x.Type), Is.EqualTo(new[] { AttendeeType.Required, AttendeeType.Optional, AttendeeType.Resource }));
        Assert.That(item.Attendees[2].DisplayName, Is.EqualTo("room@example.com"));

        Assert.That(item.TimeZone, Is.Not.Null);
        Assert.That(item.TimeZone!.Name, Is.EqualTo("Romance Standard Time"));
        Assert.That(item.TimeZone.BiasMinutes, Is.EqualTo(-60));
        Assert.That(item.TimeZone.HasDaylightTime, Is.True);
    }

    [Test]
    public void EventWithoutAttendeesIsAPlainAppointment()
    {
        var item = PstItemMapper.ToAppointment(Json(
            "{\"subject\":\"Alone\",\"start\":" + Time("2026-05-04T08:00:00", "UTC") + ",\"end\":" + Time("2026-05-04T09:00:00", "UTC") + "," +
            "\"organizer\":{\"emailAddress\":{\"name\":\"Me\",\"address\":\"me@example.com\"}},\"attendees\":[],\"responseStatus\":{\"response\":\"organizer\"}," +
            "\"body\":{\"contentType\":\"text\",\"content\":\"Plain\"}}"));

        Assert.That(item.OrganizerEmail, Is.Null);
        Assert.That(item.Attendees, Is.Empty);
        Assert.That(item.Response, Is.EqualTo(MeetingResponse.None));
        Assert.That(item.Body, Is.EqualTo("Plain"));
        Assert.That(item.BodyHtml, Is.Null);
        Assert.That(item.BusyStatus, Is.EqualTo(2));
        Assert.That(item.ReminderMinutesBeforeStart, Is.Null);
        Assert.That(item.TimeZone, Is.Null);
    }

    [Test]
    public void EventTimesAreConvertedFromTheirZone()
    {
        // 09:00 in Copenhagen in winter is 08:00 UTC, under the Windows and the IANA name
        foreach (var zone in new[] { "Romance Standard Time", "Europe/Copenhagen" })
        {
            var item = PstItemMapper.ToAppointment(Json("{\"subject\":\"s\",\"start\":" + Time("2026-03-02T09:00:00", zone) + ",\"end\":" + Time("2026-03-02T10:00:00", zone) + "}"));
            Assert.That(item.StartUtc, Is.EqualTo(Utc(2026, 3, 2, 8, 0)), zone);
            Assert.That(item.EndUtc, Is.EqualTo(Utc(2026, 3, 2, 9, 0)), zone);
        }

        // A zone that is not known is read as UTC, and an end before the start is not kept
        var odd = PstItemMapper.ToAppointment(Json("{\"subject\":\"s\",\"start\":" + Time("2026-03-02T09:00:00", "Customized Time Zone") + ",\"end\":" + Time("2026-03-02T08:00:00", "UTC") + "}"));
        Assert.That(odd.StartUtc, Is.EqualTo(Utc(2026, 3, 2, 9, 0)));
        Assert.That(odd.EndUtc, Is.EqualTo(odd.StartUtc));
    }

    [Test]
    public void AllDayEventStartsAtMidnightInItsZone()
    {
        // Graph stores an all-day event as dates; in Copenhagen in summer the day starts at 22:00 UTC
        var item = PstItemMapper.ToAppointment(Json(
            "{\"subject\":\"Fridag\",\"isAllDay\":true,\"start\":" + Time("2026-05-06T00:00:00", "UTC") + ",\"end\":" + Time("2026-05-07T00:00:00", "UTC") + ",\"originalStartTimeZone\":\"Romance Standard Time\"}"));
        Assert.That(item.AllDay, Is.True);
        Assert.That(item.StartUtc, Is.EqualTo(Utc(2026, 5, 5, 22, 0)));
        Assert.That(item.EndUtc, Is.EqualTo(Utc(2026, 5, 6, 22, 0)));

        // Without a zone the dates are kept as they are
        var floating = PstItemMapper.ToAppointment(Json("{\"subject\":\"Fridag\",\"isAllDay\":true,\"start\":" + Time("2026-05-06T00:00:00", "UTC") + ",\"end\":" + Time("2026-05-07T00:00:00", "UTC") + "}"));
        Assert.That(floating.StartUtc, Is.EqualTo(Utc(2026, 5, 6, 0, 0)));
        Assert.That(floating.TimeZone, Is.Null);
    }

    private static AppointmentItem Series(string pattern, string range)
        => PstItemMapper.ToAppointment(Json(
            "{\"id\":\"series\",\"type\":\"seriesMaster\",\"subject\":\"Series\",\"location\":{\"displayName\":\"Room A\"}," +
            "\"start\":" + Time("2026-03-02T08:00:00", "UTC") + ",\"end\":" + Time("2026-03-02T08:30:00", "UTC") + "," +
            "\"recurrence\":{\"pattern\":" + pattern + ",\"range\":" + range + "}}"));

    [Test]
    public void RecurrencePatternsAreMapped()
    {
        var weekly = Series("{\"type\":\"weekly\",\"interval\":2,\"daysOfWeek\":[\"monday\",\"wednesday\"],\"firstDayOfWeek\":\"monday\"}",
            "{\"type\":\"numbered\",\"numberOfOccurrences\":10,\"recurrenceTimeZone\":\"Romance Standard Time\"}");
        Assert.That(weekly.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Weekly));
        Assert.That(weekly.Recurrence.Interval, Is.EqualTo(2));
        Assert.That(weekly.Recurrence.Days, Is.EqualTo(RecurrenceDays.Monday | RecurrenceDays.Wednesday));
        Assert.That(weekly.Recurrence.FirstDayOfWeek, Is.EqualTo(DayOfWeek.Monday));
        Assert.That(weekly.Recurrence.End, Is.EqualTo(RecurrenceEnd.AfterCount));
        Assert.That(weekly.Recurrence.Count, Is.EqualTo(10));
        Assert.That(weekly.TimeZone!.Name, Is.EqualTo("Romance Standard Time"));

        var daily = Series("{\"type\":\"daily\",\"interval\":1}", "{\"type\":\"noEnd\"}");
        Assert.That(daily.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Daily));
        Assert.That(daily.Recurrence.End, Is.EqualTo(RecurrenceEnd.Never));
        Assert.That(daily.TimeZone, Is.Null);

        var absoluteMonthly = Series("{\"type\":\"absoluteMonthly\",\"interval\":3,\"dayOfMonth\":2}", "{\"type\":\"noEnd\"}");
        Assert.That(absoluteMonthly.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Monthly));
        Assert.That(absoluteMonthly.Recurrence.WeekOfMonth, Is.EqualTo(0));
        Assert.That(absoluteMonthly.Recurrence.Interval, Is.EqualTo(3));

        var relativeMonthly = Series("{\"type\":\"relativeMonthly\",\"interval\":1,\"daysOfWeek\":[\"tuesday\"],\"index\":\"last\"}",
            "{\"type\":\"endDate\",\"endDate\":\"2026-06-30\",\"recurrenceTimeZone\":\"Europe/Copenhagen\"}");
        Assert.That(relativeMonthly.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Monthly));
        Assert.That(relativeMonthly.Recurrence.WeekOfMonth, Is.EqualTo(5));
        Assert.That(relativeMonthly.Recurrence.Days, Is.EqualTo(RecurrenceDays.Tuesday));
        Assert.That(relativeMonthly.Recurrence.End, Is.EqualTo(RecurrenceEnd.ByDate));
        // The end date is a date in the zone of the series
        Assert.That(relativeMonthly.TimeZone!.ToLocal(relativeMonthly.Recurrence.UntilUtc).Date, Is.EqualTo(new DateTime(2026, 6, 30)));
        // An IANA zone name is stored under the Windows name, which is the one Outlook knows
        Assert.That(relativeMonthly.TimeZone.Name, Is.EqualTo("Romance Standard Time"));

        var relativeYearly = Series("{\"type\":\"relativeYearly\",\"interval\":1,\"month\":3,\"daysOfWeek\":[\"monday\"],\"index\":\"first\"}", "{\"type\":\"noEnd\"}");
        Assert.That(relativeYearly.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Yearly));
        Assert.That(relativeYearly.Recurrence.WeekOfMonth, Is.EqualTo(1));

        var absoluteYearly = Series("{\"type\":\"absoluteYearly\",\"interval\":1,\"month\":3,\"dayOfMonth\":2}", "{\"type\":\"noEnd\"}");
        Assert.That(absoluteYearly.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Yearly));
        Assert.That(absoluteYearly.Recurrence.WeekOfMonth, Is.EqualTo(0));
    }

    [Test]
    public void ChangedOccurrenceIsRecordedOnItsSeries()
    {
        // 09:00 Copenhagen on Mondays and Wednesdays from 2 March
        var series = Series("{\"type\":\"weekly\",\"interval\":1,\"daysOfWeek\":[\"monday\",\"wednesday\"],\"firstDayOfWeek\":\"monday\"}",
            "{\"type\":\"numbered\",\"numberOfOccurrences\":10,\"recurrenceTimeZone\":\"Romance Standard Time\"}");

        // The backup names the occurrence that was changed
        var named = Json("{\"type\":\"exception\",\"seriesMasterId\":\"series\",\"subject\":\"Series\",\"location\":{\"displayName\":\"Room A\"}," +
            "\"originalStart\":\"2026-03-04T08:00:00Z\",\"start\":" + Time("2026-03-06T13:00:00", "UTC") + ",\"end\":" + Time("2026-03-06T13:30:00", "UTC") + "}");
        Assert.That(PstItemMapper.AddException(series, named, PstItemMapper.ToAppointment(named)), Is.True);

        // The backup does not name it, so it is the nearest occurrence that is not taken: Wednesday 11 March
        var unnamed = Json("{\"type\":\"exception\",\"seriesMasterId\":\"series\",\"subject\":\"Moved\"," +
            "\"start\":" + Time("2026-03-12T13:00:00", "UTC") + ",\"end\":" + Time("2026-03-12T13:30:00", "UTC") + "}");
        Assert.That(PstItemMapper.AddException(series, unnamed, PstItemMapper.ToAppointment(unnamed)), Is.True);

        var exceptions = series.Recurrence!.Exceptions;
        Assert.That(exceptions.Select(x => x.OriginalStartUtc), Is.EqualTo(new[] { Utc(2026, 3, 4, 8, 0), Utc(2026, 3, 11, 8, 0) }));
        Assert.That(exceptions[0].StartUtc, Is.EqualTo(Utc(2026, 3, 6, 13, 0)));
        // Only what differs from the series is recorded
        Assert.That(exceptions[0].Subject, Is.Null);
        Assert.That(exceptions[0].Location, Is.Null);
        Assert.That(exceptions[1].Subject, Is.EqualTo("Moved"));
        Assert.That(exceptions[1].Location, Is.EqualTo(""));

        // An event that does not repeat cannot take an exception
        var single = PstItemMapper.ToAppointment(Json("{\"subject\":\"s\",\"start\":" + Time("2026-03-02T09:00:00", "UTC") + ",\"end\":" + Time("2026-03-02T10:00:00", "UTC") + "}"));
        Assert.That(PstItemMapper.AddException(single, unnamed, PstItemMapper.ToAppointment(unnamed)), Is.False);
    }

    [Test]
    public void DraftStateIsRead()
    {
        Assert.That(PstItemMapper.ToMessageState(Json("{\"isDraft\":true}")).IsDraft, Is.True);
        Assert.That(PstItemMapper.ToMessageState(Json("{\"isDraft\":false}")).IsDraft, Is.False);
    }

    [Test]
    public void OccurrencesStoredWithTheSeriesAreRecordedOnIt()
    {
        // A daily 09:00 Copenhagen series; the 4th is moved and the 6th and 9th are deleted
        var series = PstItemMapper.ToAppointment(Json(
            "{\"id\":\"AAA=\",\"type\":\"seriesMaster\",\"subject\":\"Standup\",\"originalStartTimeZone\":\"Romance Standard Time\"," +
            "\"start\":" + Time("2026-03-02T08:00:00", "UTC") + ",\"end\":" + Time("2026-03-02T08:30:00", "UTC") + "," +
            "\"recurrence\":{\"pattern\":{\"type\":\"daily\",\"interval\":1},\"range\":{\"type\":\"numbered\",\"numberOfOccurrences\":10,\"startDate\":\"2026-03-02\",\"recurrenceTimeZone\":\"Romance Standard Time\"}}," +
            "\"cancelledOccurrences\":[\"OID.AAA=.2026-03-06\",\"OID.AAA=.2026-03-09\",\"OID.AAA=.2027-01-01\",\"odd\"]," +
            "\"exceptionOccurrences\":[{\"id\":\"BBB=\",\"type\":\"exception\",\"subject\":\"Standup (moved)\",\"seriesMasterId\":\"AAA=\"," +
            "\"originalStart\":\"2026-03-04T08:00:00Z\",\"start\":" + Time("2026-03-04T13:00:00", "UTC") + ",\"end\":" + Time("2026-03-04T13:30:00", "UTC") + "}]}"));

        var recurrence = series.Recurrence!;
        Assert.That(recurrence.Exceptions, Has.Count.EqualTo(1));
        Assert.That(recurrence.Exceptions[0].OriginalStartUtc, Is.EqualTo(Utc(2026, 3, 4, 8, 0)));
        Assert.That(recurrence.Exceptions[0].StartUtc, Is.EqualTo(Utc(2026, 3, 4, 13, 0)));
        Assert.That(recurrence.Exceptions[0].Subject, Is.EqualTo("Standup (moved)"));
        Assert.That(recurrence.DeletedOccurrencesUtc, Is.EqualTo(new[] { Utc(2026, 3, 6, 8, 0), Utc(2026, 3, 9, 8, 0) }));
    }

    [Test]
    public void ContactIsMappedFromWhatTheBackupStores()
    {
        var item = PstItemMapper.ToContact(Json(
            "{\"id\":\"c1\",\"displayName\":\"Jane Doe\",\"givenName\":\"Jane\",\"surname\":\"Doe\"," +
            "\"emailAddresses\":[{\"name\":\"Jane\",\"address\":\"jane@example.com\"},{\"address\":\"\"},{\"address\":\"jane@example.org\"}]," +
            "\"mobilePhone\":\"+1 555 0200\",\"businessPhones\":[\"+1 555 0100\",\"+1 555 0101\"],\"companyName\":\"Acme\",\"jobTitle\":\"Engineer\"}"));

        Assert.That(item.DisplayName, Is.EqualTo("Jane Doe"));
        Assert.That(item.GivenName, Is.EqualTo("Jane"));
        Assert.That(item.Surname, Is.EqualTo("Doe"));
        Assert.That(item.Email, Is.EqualTo("jane@example.com"));
        Assert.That(item.Email2, Is.EqualTo("jane@example.org"));
        Assert.That(item.Email3, Is.Null);
        Assert.That(item.MobilePhone, Is.EqualTo("+1 555 0200"));
        Assert.That(item.BusinessPhone, Is.EqualTo("+1 555 0100"));
        Assert.That(item.BusinessPhone2, Is.EqualTo("+1 555 0101"));
        Assert.That(item.Company, Is.EqualTo("Acme"));
        Assert.That(item.JobTitle, Is.EqualTo("Engineer"));
        Assert.That(item.BusinessAddress, Is.Null);
        Assert.That(item.Birthday, Is.Null);
    }

    [Test]
    public void ContactPicksUpTheFieldsABackupMayStoreLater()
    {
        var item = PstItemMapper.ToContact(Json(
            "{\"displayName\":\"Søren\",\"middleName\":\"S.\",\"nickName\":\"Sø\",\"title\":\"Dr.\",\"generation\":\"Jr.\",\"department\":\"Salg\",\"officeLocation\":\"B2\"," +
            "\"manager\":\"Max\",\"assistantName\":\"Ann\",\"spouseName\":\"Sam\",\"imAddresses\":[\"im@example.com\"],\"businessHomePage\":\"https://example.com\"," +
            "\"homePhones\":[\"+45 11 22 33 44\"],\"businessAddress\":{\"street\":\"Hovedgaden 1\",\"city\":\"København\",\"state\":\"\",\"postalCode\":\"2100\",\"countryOrRegion\":\"Danmark\"}," +
            "\"birthday\":\"1980-05-17T11:59:00Z\",\"personalNotes\":\"Leverandør\",\"categories\":[\"Blue\"]}"));

        Assert.That(item.MiddleName, Is.EqualTo("S."));
        Assert.That(item.Nickname, Is.EqualTo("Sø"));
        Assert.That(item.NamePrefix, Is.EqualTo("Dr."));
        Assert.That(item.NameSuffix, Is.EqualTo("Jr."));
        Assert.That(item.Department, Is.EqualTo("Salg"));
        Assert.That(item.OfficeLocation, Is.EqualTo("B2"));
        Assert.That(item.Manager, Is.EqualTo("Max"));
        Assert.That(item.Assistant, Is.EqualTo("Ann"));
        Assert.That(item.Spouse, Is.EqualTo("Sam"));
        Assert.That(item.ImAddress, Is.EqualTo("im@example.com"));
        Assert.That(item.WebPage, Is.EqualTo("https://example.com"));
        Assert.That(item.HomePhone, Is.EqualTo("+45 11 22 33 44"));
        Assert.That(item.BusinessAddress!.Street, Is.EqualTo("Hovedgaden 1"));
        Assert.That(item.BusinessAddress.City, Is.EqualTo("København"));
        Assert.That(item.BusinessAddress.State, Is.Null);
        Assert.That(item.BusinessAddress.Country, Is.EqualTo("Danmark"));
        Assert.That(item.Birthday!.Value.Date, Is.EqualTo(new DateTime(1980, 5, 17)));
        Assert.That(item.Notes, Is.EqualTo("Leverandør"));
        Assert.That(item.Categories, Is.EqualTo(new[] { "Blue" }));
    }

    [Test]
    public void AttendeeAnswersAreKept()
    {
        var item = PstItemMapper.ToAppointment(Json(
            "{\"subject\":\"s\",\"start\":" + Time("2026-05-04T08:00:00", "UTC") + ",\"end\":" + Time("2026-05-04T09:00:00", "UTC") + "," +
            "\"organizer\":{\"emailAddress\":{\"name\":\"Me\",\"address\":\"me@example.com\"}},\"responseStatus\":{\"response\":\"organizer\"}," +
            "\"attendees\":[{\"type\":\"required\",\"status\":{\"response\":\"accepted\"},\"emailAddress\":{\"name\":\"Rita\",\"address\":\"rita@example.com\"}}," +
            "{\"type\":\"optional\",\"status\":{\"response\":\"declined\"},\"emailAddress\":{\"address\":\"otto@example.com\"}}," +
            "{\"type\":\"required\",\"status\":{\"response\":\"none\"},\"emailAddress\":{\"address\":\"tina@example.com\"}}]}"));

        Assert.That(item.Response, Is.EqualTo(MeetingResponse.Organizer));
        Assert.That(item.Attendees.Select(x => x.Response), Is.EqualTo(new[] { MeetingResponse.Accepted, MeetingResponse.Declined, MeetingResponse.None }));
    }

    [Test]
    public void ContactGroupBecomesADistributionList()
    {
        var list = PstItemMapper.ToDistributionList(Json("{\"id\":\"g1\",\"displayName\":\"Team\"}"),
            Json("[{\"emailAddress\":{\"name\":\"Rita\",\"address\":\"rita@example.com\"}},{\"emailAddress\":{\"address\":\"otto@example.com\"}},{\"emailAddress\":{\"name\":\"No address\"}}]"));

        Assert.That(list.Name, Is.EqualTo("Team"));
        Assert.That(list.Members.Select(x => x.EmailAddress), Is.EqualTo(new[] { "rita@example.com", "otto@example.com" }));
        Assert.That(list.Members.Select(x => x.DisplayName), Is.EqualTo(new[] { "Rita", "otto@example.com" }));

        // A group whose members are not part of the restore is written without them
        Assert.That(PstItemMapper.ToDistributionList(Json("{\"displayName\":\"Empty\"}"), null).Members, Is.Empty);
    }

    [Test]
    public void RepeatingTaskKeepsItsRecurrenceWhenTheBackupStoresIt()
    {
        var task = PstItemMapper.ToTask(Json(
            "{\"title\":\"Report\",\"status\":\"notStarted\",\"dueDateTime\":" + Time("2026-07-06T00:00:00", "UTC") + "," +
            "\"recurrence\":{\"pattern\":{\"type\":\"weekly\",\"interval\":2,\"daysOfWeek\":[\"monday\"],\"firstDayOfWeek\":\"monday\"},\"range\":{\"type\":\"noEnd\",\"startDate\":\"2026-07-06\"}}}"));

        Assert.That(task.Recurrence, Is.Not.Null);
        Assert.That(task.Recurrence!.Frequency, Is.EqualTo(RecurrenceFrequency.Weekly));
        Assert.That(task.Recurrence.Interval, Is.EqualTo(2));
        Assert.That(task.Recurrence.Days, Is.EqualTo(RecurrenceDays.Monday));
    }

    [Test]
    public void TaskIsMapped()
    {
        var done = PstItemMapper.ToTask(Json(
            "{\"title\":\"Done\",\"status\":\"completed\",\"importance\":\"high\",\"body\":{\"content\":\"Did it\",\"contentType\":\"text\"}," +
            "\"dueDateTime\":" + Time("2026-03-05T00:00:00", "UTC") + ",\"completedDateTime\":" + Time("2026-03-04T00:00:00", "UTC") + "," +
            "\"isReminderOn\":true,\"reminderDateTime\":" + Time("2026-03-04T09:00:00", "Romance Standard Time") + ",\"categories\":[\"Red\"]}"));

        Assert.That(done.Subject, Is.EqualTo("Done"));
        Assert.That(done.Body, Is.EqualTo("Did it"));
        Assert.That(done.Status, Is.EqualTo(2));
        Assert.That(done.Complete, Is.True);
        Assert.That(done.PercentComplete, Is.EqualTo(1.0));
        Assert.That(done.Importance, Is.EqualTo(2));
        Assert.That(done.DueUtc, Is.EqualTo(Utc(2026, 3, 5, 0, 0)));
        Assert.That(done.CompletedUtc, Is.EqualTo(Utc(2026, 3, 4, 0, 0)));
        Assert.That(done.ReminderUtc, Is.EqualTo(Utc(2026, 3, 4, 8, 0)));
        Assert.That(done.Categories, Is.EqualTo(new[] { "Red" }));

        var open = PstItemMapper.ToTask(Json("{\"title\":\"Open\",\"status\":\"waitingOnOthers\",\"reminderDateTime\":" + Time("2026-03-04T09:00:00", "UTC") + "}"));
        Assert.That(open.Status, Is.EqualTo(3));
        Assert.That(open.Complete, Is.False);
        Assert.That(open.DueUtc, Is.Null);
        Assert.That(open.CompletedUtc, Is.Null);
        // A reminder time without the reminder being on is not a reminder
        Assert.That(open.ReminderUtc, Is.Null);
        Assert.That(open.Importance, Is.EqualTo(1));
    }
}
