// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Globalization;
using System.Text.Json;
using PstBuilder.Messaging;

namespace Duplicati.Proprietary.Office365;

/// <summary>
/// Maps the Microsoft Graph JSON stored in a backup (events, contacts, To Do tasks and the mailbox
/// state of a message) to the items written to an Outlook data file. The mapping reads the fields
/// by name and leaves out what is missing, so it also picks up fields that a later version of the
/// backup stores.
/// </summary>
internal static class PstItemMapper
{
    /// <summary>
    /// The number of occurrences of a series that are examined when looking for the occurrence a
    /// changed occurrence replaces
    /// </summary>
    private const int EXCEPTION_SEARCH_OCCURRENCES = 2000;

    /// <summary>
    /// The time zone names Graph uses for "no particular time zone"
    /// </summary>
    private static readonly HashSet<string> UTC_ZONE_NAMES = new(StringComparer.OrdinalIgnoreCase)
    {
        "UTC", "Etc/UTC", "Etc/GMT", "GMT", "Z", "tzone://Microsoft/Utc", "Coordinated Universal Time"
    };

    /// <summary>
    /// The mailbox state of a message, which is not part of its MIME content
    /// </summary>
    /// <param name="IsRead">Whether the message is read, or <c>null</c> if not recorded</param>
    /// <param name="IsDraft">Whether the message is a draft, or <c>null</c> if not recorded</param>
    /// <param name="ReceivedUtc">When the message was received</param>
    /// <param name="SentUtc">When the message was sent</param>
    /// <param name="InternetMessageId">The internet message id</param>
    /// <param name="Importance">The importance, or <c>null</c> if not recorded</param>
    /// <param name="Categories">The categories</param>
    /// <param name="Flag">The follow-up flag</param>
    /// <param name="FlagCompletedUtc">When the follow-up was completed</param>
    /// <param name="ConversationIndex">The conversation index</param>
    internal sealed record MessageState(
        bool? IsRead,
        bool? IsDraft,
        DateTime? ReceivedUtc,
        DateTime? SentUtc,
        string? InternetMessageId,
        int? Importance,
        IReadOnlyList<string> Categories,
        FollowUpFlag Flag,
        DateTime? FlagCompletedUtc,
        byte[]? ConversationIndex);

    /// <summary>
    /// Reads the mailbox state of a message from its metadata
    /// </summary>
    /// <param name="root">The message metadata</param>
    /// <returns>The mailbox state</returns>
    internal static MessageState ToMessageState(JsonElement root)
    {
        var flag = FollowUpFlag.None;
        DateTime? flagCompleted = null;
        if (root.TryGetProperty("flag", out var flagElement) && flagElement.ValueKind == JsonValueKind.Object)
        {
            flag = GetString(flagElement, "flagStatus")?.ToLowerInvariant() switch
            {
                "flagged" => FollowUpFlag.Flagged,
                "complete" => FollowUpFlag.Complete,
                _ => FollowUpFlag.None
            };
            flagCompleted = ToUtc(flagElement, "completedDateTime");
        }

        byte[]? conversationIndex = null;
        var encodedIndex = GetString(root, "conversationIndex");
        if (!string.IsNullOrWhiteSpace(encodedIndex))
        {
            try
            {
                var decoded = Convert.FromBase64String(encodedIndex);
                if (decoded.Length >= Conversation.IndexHeaderSize)
                    conversationIndex = decoded;
            }
            catch (FormatException)
            {
                // Not a conversation index, so the one derived from the message itself is kept
            }
        }

        return new MessageState(
            GetBoolean(root, "isRead"),
            GetBoolean(root, "isDraft"),
            ParseTimestamp(GetString(root, "receivedDateTime")),
            ParseTimestamp(GetString(root, "sentDateTime")),
            GetString(root, "internetMessageId"),
            ToImportance(GetString(root, "importance")),
            GetStrings(root, "categories"),
            flag,
            flagCompleted,
            conversationIndex);
    }

    /// <summary>
    /// Maps a Graph event to an appointment. The changed and the deleted occurrences stored with
    /// a series are recorded on it. A changed occurrence that is stored as an event of its own is
    /// mapped like any other event; <see cref="AddException"/> attaches it to its series.
    /// </summary>
    /// <param name="root">The event</param>
    /// <returns>The appointment</returns>
    internal static AppointmentItem ToAppointment(JsonElement root)
    {
        var isAllDay = root.TryGetProperty("isAllDay", out var allDay) && allDay.ValueKind == JsonValueKind.True;
        var recurrence = root.TryGetProperty("recurrence", out var recurrenceElement) && recurrenceElement.ValueKind == JsonValueKind.Object ? recurrenceElement : (JsonElement?)null;
        var range = recurrence != null && recurrence.Value.TryGetProperty("range", out var rangeElement) && rangeElement.ValueKind == JsonValueKind.Object ? rangeElement : (JsonElement?)null;

        // The zone the event was made in: recorded on the event, or failing that on its recurrence
        var zoneName = GetString(root, "originalStartTimeZone") ?? (range != null ? GetString(range.Value, "recurrenceTimeZone") : null);
        var systemZone = FindZone(zoneName);

        var start = ToEventTime(root, "start", isAllDay, systemZone) ?? DateTime.UnixEpoch;
        var end = ToEventTime(root, "end", isAllDay, systemZone) ?? start;
        var zone = systemZone == null ? null : PstTimeZone.FromTimeZoneInfo(systemZone, start.Year, ToWindowsZoneName(systemZone, zoneName!));

        var item = new AppointmentItem
        {
            Subject = GetString(root, "subject") ?? "",
            StartUtc = start,
            EndUtc = end < start ? start : end,
            AllDay = isAllDay,
            TimeZone = zone,
            Location = root.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object ? GetString(location, "displayName") : null,
            BusyStatus = GetString(root, "showAs")?.ToLowerInvariant() switch
            {
                "free" => 0,
                "tentative" => 1,
                "oof" => 3,
                "workingelsewhere" => 4,
                _ => 2
            },
            Importance = ToImportance(GetString(root, "importance")) ?? PstBuilder.Messaging.PropertyTags.ImportanceNormal,
            Sensitivity = GetString(root, "sensitivity")?.ToLowerInvariant() switch
            {
                "personal" => PstBuilder.Messaging.PropertyTags.SensitivityPersonal,
                "private" => PstBuilder.Messaging.PropertyTags.SensitivityPrivate,
                "confidential" => PstBuilder.Messaging.PropertyTags.SensitivityConfidential,
                _ => PstBuilder.Messaging.PropertyTags.SensitivityNormal
            },
            IsCancelled = root.TryGetProperty("isCancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True
        };
        item.Categories.AddRange(GetStrings(root, "categories"));

        if (root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            var content = GetString(body, "content") ?? "";
            if (string.Equals(GetString(body, "contentType"), "html", StringComparison.OrdinalIgnoreCase))
            {
                item.BodyHtml = content;
                item.Body = GetString(root, "bodyPreview") ?? "";
            }
            else
            {
                item.Body = content;
            }
        }

        if (root.TryGetProperty("isReminderOn", out var reminderOn) && reminderOn.ValueKind == JsonValueKind.True)
            item.ReminderMinutesBeforeStart = root.TryGetProperty("reminderMinutesBeforeStart", out var minutes) && minutes.TryGetInt32(out var m) ? m : 15;

        AddPeople(root, item);

        if (recurrence != null && range != null && recurrence.Value.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.Object)
            item.Recurrence = ToRecurrence(pattern, range.Value, zone ?? PstTimeZone.Utc);

        if (item.Recurrence != null)
        {
            foreach (var occurrence in GetObjects(root, "exceptionOccurrences"))
                AddException(item, occurrence, ToAppointment(occurrence));

            AddDeletedOccurrences(item, GetStrings(root, "cancelledOccurrences"));
        }

        return item;
    }

    /// <summary>
    /// Records the deleted occurrences of a series. Graph names a deleted occurrence by the id of
    /// the series followed by the date of the occurrence, as in <c>OID.{id}.2026-03-10</c>.
    /// </summary>
    /// <param name="series">The series</param>
    /// <param name="occurrenceIds">The ids of the deleted occurrences</param>
    private static void AddDeletedOccurrences(AppointmentItem series, List<string> occurrenceIds)
    {
        if (series.Recurrence == null || occurrenceIds.Count == 0)
            return;

        var zone = series.TimeZone ?? PstTimeZone.Utc;
        var starts = RecurrenceBuilder.GetOccurrenceStartsUtc(series.Recurrence, series.StartUtc, zone, EXCEPTION_SEARCH_OCCURRENCES);
        foreach (var occurrenceId in occurrenceIds)
        {
            var separator = occurrenceId.LastIndexOf('.');
            if (!DateTime.TryParseExact(occurrenceId[(separator + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;

            // The date is that of the occurrence in the zone of the series
            var match = starts.Where(x => zone.ToLocal(x).Date == date).Cast<DateTime?>().FirstOrDefault();
            if (match != null && !series.Recurrence.DeletedOccurrencesUtc.Contains(match.Value))
                series.Recurrence.DeletedOccurrencesUtc.Add(match.Value);
        }
    }

    /// <summary>
    /// Records a changed occurrence on the series it belongs to. The backup holds the changed
    /// occurrence as an event of its own; the occurrence it replaces is the one the event names, or
    /// when the backup does not record that, the unclaimed occurrence nearest to its new start.
    /// </summary>
    /// <param name="series">The series</param>
    /// <param name="exceptionRoot">The changed occurrence as stored in the backup</param>
    /// <param name="exception">The changed occurrence as mapped</param>
    /// <returns><c>true</c> if the occurrence was recorded on the series</returns>
    internal static bool AddException(AppointmentItem series, JsonElement exceptionRoot, AppointmentItem exception)
    {
        if (series.Recurrence == null)
            return false;

        var original = ParseTimestamp(GetString(exceptionRoot, "originalStart"));
        if (original == null)
        {
            var taken = series.Recurrence.Exceptions.Select(x => x.OriginalStartUtc).ToHashSet();
            var candidates = RecurrenceBuilder.GetOccurrenceStartsUtc(series.Recurrence, series.StartUtc, series.TimeZone ?? PstTimeZone.Utc, EXCEPTION_SEARCH_OCCURRENCES)
                .Where(x => !taken.Contains(x))
                .ToList();
            if (candidates.Count == 0)
                return false;

            original = candidates.MinBy(x => Math.Abs((x - exception.StartUtc).Ticks));
        }

        series.Recurrence.Exceptions.Add(new RecurrenceException
        {
            OriginalStartUtc = original.Value,
            StartUtc = exception.StartUtc,
            EndUtc = exception.EndUtc,
            Subject = exception.Subject == series.Subject ? null : exception.Subject,
            Location = exception.Location == series.Location ? null : exception.Location ?? ""
        });
        return true;
    }

    /// <summary>
    /// Maps a Graph contact to a contact
    /// </summary>
    /// <param name="root">The contact</param>
    /// <returns>The contact</returns>
    internal static ContactItem ToContact(JsonElement root)
    {
        var emails = GetObjects(root, "emailAddresses").Select(x => GetString(x, "address")).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var businessPhones = GetStrings(root, "businessPhones");
        var homePhones = GetStrings(root, "homePhones");
        var imAddresses = GetStrings(root, "imAddresses");

        var item = new ContactItem
        {
            DisplayName = GetString(root, "displayName") ?? "",
            NamePrefix = GetString(root, "title"),
            GivenName = GetString(root, "givenName"),
            MiddleName = GetString(root, "middleName"),
            Surname = GetString(root, "surname"),
            NameSuffix = GetString(root, "generation"),
            Nickname = GetString(root, "nickName"),
            Company = GetString(root, "companyName"),
            Department = GetString(root, "department"),
            OfficeLocation = GetString(root, "officeLocation"),
            JobTitle = GetString(root, "jobTitle"),
            Manager = GetString(root, "manager"),
            Assistant = GetString(root, "assistantName"),
            Spouse = GetString(root, "spouseName"),
            Email = emails.ElementAtOrDefault(0),
            Email2 = emails.ElementAtOrDefault(1),
            Email3 = emails.ElementAtOrDefault(2),
            ImAddress = imAddresses.ElementAtOrDefault(0),
            WebPage = GetString(root, "businessHomePage"),
            BusinessPhone = businessPhones.ElementAtOrDefault(0),
            BusinessPhone2 = businessPhones.ElementAtOrDefault(1),
            HomePhone = homePhones.ElementAtOrDefault(0),
            MobilePhone = GetString(root, "mobilePhone"),
            BusinessAddress = ToAddress(root, "businessAddress"),
            HomeAddress = ToAddress(root, "homeAddress"),
            OtherAddress = ToAddress(root, "otherAddress"),
            Birthday = ParseTimestamp(GetString(root, "birthday")),
            Notes = GetString(root, "personalNotes")
        };
        item.Categories.AddRange(GetStrings(root, "categories"));
        return item;
    }

    /// <summary>
    /// Maps a Graph To Do task to a task
    /// </summary>
    /// <param name="root">The task</param>
    /// <returns>The task</returns>
    internal static TaskItem ToTask(JsonElement root)
    {
        var completed = ToUtc(root, "completedDateTime");
        var status = GetString(root, "status")?.ToLowerInvariant() switch
        {
            "inprogress" => 1,
            "completed" => 2,
            "waitingonothers" => 3,
            "deferred" => 4,
            _ => 0
        };

        var item = new TaskItem
        {
            Subject = GetString(root, "title") ?? "",
            Body = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object ? GetString(body, "content") : null,
            Status = status,
            Complete = status == 2,
            PercentComplete = status == 2 ? 1.0 : 0.0,
            StartUtc = ToUtc(root, "startDateTime"),
            DueUtc = ToUtc(root, "dueDateTime"),
            CompletedUtc = completed,
            ReminderUtc = root.TryGetProperty("isReminderOn", out var reminderOn) && reminderOn.ValueKind == JsonValueKind.True ? ToUtc(root, "reminderDateTime") : null,
            Importance = ToImportance(GetString(root, "importance")) ?? PstBuilder.Messaging.PropertyTags.ImportanceNormal
        };
        item.Categories.AddRange(GetStrings(root, "categories"));

        // A repeating task, for backups that store the recurrence
        if (root.TryGetProperty("recurrence", out var recurrence) && recurrence.ValueKind == JsonValueKind.Object
            && recurrence.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.Object
            && recurrence.TryGetProperty("range", out var range) && range.ValueKind == JsonValueKind.Object)
            item.Recurrence = ToRecurrence(pattern, range, PstTimeZone.Utc);

        return item;
    }

    /// <summary>
    /// Adds the organizer, the attendees and the mailbox owner's answer to an appointment
    /// </summary>
    /// <param name="root">The event</param>
    /// <param name="item">The appointment</param>
    private static void AddPeople(JsonElement root, AppointmentItem item)
    {
        var attendees = GetObjects(root, "attendees").ToList();
        var response = root.TryGetProperty("responseStatus", out var responseStatus) && responseStatus.ValueKind == JsonValueKind.Object
            ? GetString(responseStatus, "response")
            : null;

        // An event without attendees is a plain appointment, even though Graph names the mailbox
        // owner as its organizer
        if (attendees.Count == 0)
            return;

        if (root.TryGetProperty("organizer", out var organizer) && organizer.ValueKind == JsonValueKind.Object
            && organizer.TryGetProperty("emailAddress", out var organizerAddress) && organizerAddress.ValueKind == JsonValueKind.Object)
        {
            item.OrganizerName = GetString(organizerAddress, "name");
            item.OrganizerEmail = GetString(organizerAddress, "address");
        }

        item.Response = ToResponse(response);

        foreach (var attendee in attendees)
        {
            if (!attendee.TryGetProperty("emailAddress", out var address) || address.ValueKind != JsonValueKind.Object)
                continue;

            var email = GetString(address, "address") ?? "";
            // Graph lists the organizer among the attendees; the appointment has the organizer separately
            if (!string.IsNullOrEmpty(email) && string.Equals(email, item.OrganizerEmail, StringComparison.OrdinalIgnoreCase))
                continue;

            item.Attendees.Add(new AttendeeItem
            {
                DisplayName = GetString(address, "name") ?? email,
                EmailAddress = email,
                Type = GetString(attendee, "type")?.ToLowerInvariant() switch
                {
                    "optional" => AttendeeType.Optional,
                    "resource" => AttendeeType.Resource,
                    _ => AttendeeType.Required
                },
                // What the attendee answered, which the organizer's copy of the meeting keeps track of
                Response = attendee.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object
                    ? ToResponse(GetString(status, "response"))
                    : MeetingResponse.None
            });
        }
    }

    /// <summary>
    /// Maps a Graph response to a meeting
    /// </summary>
    /// <param name="response">The response</param>
    /// <returns>The response</returns>
    private static MeetingResponse ToResponse(string? response)
        => response?.ToLowerInvariant() switch
        {
            "organizer" => MeetingResponse.Organizer,
            "tentativelyaccepted" => MeetingResponse.Tentative,
            "accepted" => MeetingResponse.Accepted,
            "declined" => MeetingResponse.Declined,
            "notresponded" => MeetingResponse.NotResponded,
            _ => MeetingResponse.None
        };

    /// <summary>
    /// Maps a Graph contact group and its members to a distribution list
    /// </summary>
    /// <param name="root">The contact group</param>
    /// <param name="members">The members as stored next to the group, or <c>null</c> if they are not part of the restore</param>
    /// <returns>The distribution list</returns>
    internal static DistributionListItem ToDistributionList(JsonElement root, JsonElement? members)
    {
        var item = new DistributionListItem { Name = GetString(root, "displayName") ?? "" };
        if (members != null && members.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in members.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
            {
                if (!member.TryGetProperty("emailAddress", out var address) || address.ValueKind != JsonValueKind.Object)
                    continue;

                var email = GetString(address, "address");
                if (!string.IsNullOrWhiteSpace(email))
                    item.Members.Add(new DistributionListMember { DisplayName = GetString(address, "name") ?? email, EmailAddress = email });
            }
        }

        return item;
    }

    /// <summary>
    /// Maps a Graph recurrence to a recurrence rule
    /// </summary>
    /// <param name="pattern">The recurrence pattern</param>
    /// <param name="range">The recurrence range</param>
    /// <param name="zone">The time zone the series is laid out in</param>
    /// <returns>The recurrence rule</returns>
    private static Recurrence ToRecurrence(JsonElement pattern, JsonElement range, PstTimeZone zone)
    {
        var type = GetString(pattern, "type")?.ToLowerInvariant() ?? "";
        var relative = type is "relativemonthly" or "relativeyearly";

        var rule = new Recurrence
        {
            Frequency = type switch
            {
                "daily" => RecurrenceFrequency.Daily,
                "weekly" => RecurrenceFrequency.Weekly,
                "absolutemonthly" or "relativemonthly" => RecurrenceFrequency.Monthly,
                _ => RecurrenceFrequency.Yearly
            },
            Interval = pattern.TryGetProperty("interval", out var interval) && interval.TryGetInt32(out var i) && i > 0 ? i : 1,
            FirstDayOfWeek = Enum.TryParse<DayOfWeek>(GetString(pattern, "firstDayOfWeek"), true, out var firstDay) ? firstDay : DayOfWeek.Sunday
        };

        if (type == "weekly" || relative)
        {
            foreach (var day in GetStrings(pattern, "daysOfWeek"))
                if (Enum.TryParse<DayOfWeek>(day, true, out var parsed))
                    rule.Days |= (RecurrenceDays)(1 << (int)parsed);
        }

        if (relative)
        {
            rule.WeekOfMonth = GetString(pattern, "index")?.ToLowerInvariant() switch
            {
                "second" => 2,
                "third" => 3,
                "fourth" => 4,
                "last" => 5,
                _ => 1
            };
        }

        switch (GetString(range, "type")?.ToLowerInvariant())
        {
            case "numbered":
                rule.End = RecurrenceEnd.AfterCount;
                rule.Count = range.TryGetProperty("numberOfOccurrences", out var count) && count.TryGetInt32(out var c) ? c : 1;
                break;

            case "enddate":
                // The end date is a date in the zone of the series; noon of that day is inside it
                // whatever the offset
                if (DateTime.TryParseExact(GetString(range, "endDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var endDate))
                {
                    rule.End = RecurrenceEnd.ByDate;
                    rule.UntilUtc = zone.ToUtc(endDate.AddHours(12));
                }
                break;
        }

        return rule;
    }

    /// <summary>
    /// Reads the start or end of an event as UTC. An all-day event is stored as a date; it starts
    /// at midnight in the zone the event was made in, when that is known.
    /// </summary>
    /// <param name="root">The event</param>
    /// <param name="name">The property holding the time</param>
    /// <param name="isAllDay">Whether the event is an all-day event</param>
    /// <param name="eventZone">The zone the event was made in, if known</param>
    /// <returns>The time in UTC, or <c>null</c> if it is missing</returns>
    private static DateTime? ToEventTime(JsonElement root, string name, bool isAllDay, TimeZoneInfo? eventZone)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;

        if (isAllDay && eventZone != null && TryParseLocal(GetString(value, "dateTime"), out var date))
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), eventZone);

        return ToUtc(root, name);
    }

    /// <summary>
    /// Reads a Graph date-time-with-zone value as UTC
    /// </summary>
    /// <param name="root">The object holding the value</param>
    /// <param name="name">The property holding the value</param>
    /// <returns>The time in UTC, or <c>null</c> if it is missing or invalid</returns>
    private static DateTime? ToUtc(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;

        // Some timestamps are stored as plain strings
        if (value.ValueKind == JsonValueKind.String)
            return ParseTimestamp(value.GetString());

        if (value.ValueKind != JsonValueKind.Object || !TryParseLocal(GetString(value, "dateTime"), out var local))
            return null;

        var zone = FindZone(GetString(value, "timeZone"));
        if (zone == null)
            return DateTime.SpecifyKind(local, DateTimeKind.Utc);

        // A time the clocks skip over does not exist in the zone; it is read as the hour after
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
    }

    /// <summary>
    /// Finds a time zone by the name Graph gives it, which is a Windows or an IANA name
    /// </summary>
    /// <param name="name">The time zone name</param>
    /// <returns>The time zone, or <c>null</c> for UTC and for names that are not known</returns>
    private static TimeZoneInfo? FindZone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || UTC_ZONE_NAMES.Contains(name))
            return null;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the Windows name of a time zone, which is the name Outlook recognises
    /// </summary>
    /// <param name="zone">The time zone</param>
    /// <param name="name">The name the time zone was found by</param>
    /// <returns>The Windows name, or the given name if there is none</returns>
    private static string ToWindowsZoneName(TimeZoneInfo zone, string name)
        => TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windowsId) ? windowsId
            : zone.HasIanaId && TimeZoneInfo.TryConvertIanaIdToWindowsId(zone.Id, out windowsId) ? windowsId
            : name;

    /// <summary>
    /// Maps a Graph postal address
    /// </summary>
    /// <param name="root">The contact</param>
    /// <param name="name">The property holding the address</param>
    /// <returns>The address, or <c>null</c> if it is missing</returns>
    private static PostalAddress? ToAddress(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;

        return new PostalAddress
        {
            Street = GetString(value, "street"),
            City = GetString(value, "city"),
            State = GetString(value, "state"),
            PostalCode = GetString(value, "postalCode"),
            Country = GetString(value, "countryOrRegion")
        };
    }

    /// <summary>
    /// Maps a Graph importance
    /// </summary>
    /// <param name="value">The importance</param>
    /// <returns>The importance, or <c>null</c> if it is missing</returns>
    private static int? ToImportance(string? value)
        => value?.ToLowerInvariant() switch
        {
            "low" => PstBuilder.Messaging.PropertyTags.ImportanceLow,
            "normal" => PstBuilder.Messaging.PropertyTags.ImportanceNormal,
            "high" => PstBuilder.Messaging.PropertyTags.ImportanceHigh,
            _ => null
        };

    /// <summary>
    /// Reads a string property of a JSON object
    /// </summary>
    /// <param name="element">The JSON object</param>
    /// <param name="name">The property name</param>
    /// <returns>The value, or <c>null</c> if it is missing, empty or not a string</returns>
    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    /// <summary>
    /// Reads a boolean property of a JSON object
    /// </summary>
    /// <param name="element">The JSON object</param>
    /// <param name="name">The property name</param>
    /// <returns>The value, or <c>null</c> if it is missing or not a boolean</returns>
    private static bool? GetBoolean(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    /// <summary>
    /// Reads a property holding a list of strings
    /// </summary>
    /// <param name="element">The JSON object</param>
    /// <param name="name">The property name</param>
    /// <returns>The non-empty strings</returns>
    private static List<string> GetStrings(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : [];

    /// <summary>
    /// Reads a property holding a list of objects
    /// </summary>
    /// <param name="element">The JSON object</param>
    /// <param name="name">The property name</param>
    /// <returns>The objects</returns>
    private static IEnumerable<JsonElement> GetObjects(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
            : [];

    /// <summary>
    /// Parses a time without an offset, as Graph writes the time of an event
    /// </summary>
    /// <param name="value">The time</param>
    /// <param name="local">Receives the time, without a kind</param>
    /// <returns><c>true</c> if the value is a time</returns>
    private static bool TryParseLocal(string? value, out DateTime local)
        => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out local);

    /// <summary>
    /// Parses a timestamp as stored in the backup
    /// </summary>
    /// <param name="value">The timestamp</param>
    /// <returns>The time in UTC, or <c>null</c> if it is missing, invalid or unset</returns>
    internal static DateTime? ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) && parsed.Year > 1601
            ? parsed.UtcDateTime
            : null;
}
