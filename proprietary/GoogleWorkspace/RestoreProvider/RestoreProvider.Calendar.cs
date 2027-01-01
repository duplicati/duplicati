// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net;
using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using Google;
using Google.Apis.Calendar.v3.Data;

namespace Duplicati.Proprietary.GoogleWorkspace;

partial class RestoreProvider
{
    private CalendarRestoreHelper? _calendarRestoreHelper = null;
    internal CalendarRestoreHelper CalendarRestore => _calendarRestoreHelper ??= new CalendarRestoreHelper(this);

    internal class CalendarRestoreHelper(RestoreProvider Provider)
    {
        private string? _targetUserId = null;
        private string? _targetCalendarId = null;
        private bool _hasLoadedTargetInfo = false;

        /// <summary>
        /// The status of an event that takes place
        /// </summary>
        private const string CONFIRMED_STATUS = "confirmed";

        /// <summary>
        /// The events found for an iCalendar id, with the events this restore has added since.
        /// A series and its occurrences share the id, so the calendar is asked once for all of them.
        /// </summary>
        private readonly Dictionary<(string UserId, string CalendarId, string ICalUID), List<Event>> _eventsByICalUID = new();

        /// <summary>
        /// The ids of the events this restore has put in the calendar, as opposed to the
        /// events it found there
        /// </summary>
        private readonly HashSet<string> _restoredEventIds = new();

        public async Task<(string? UserId, string? CalendarId)> GetUserIdAndCalendarTarget(CancellationToken cancel)
        {
            if (_hasLoadedTargetInfo)
            {
                if (string.IsNullOrWhiteSpace(_targetUserId) || string.IsNullOrWhiteSpace(_targetCalendarId))
                    return (null, null);
                return (_targetUserId!, _targetCalendarId!);
            }

            var target = Provider.RestoreTarget;
            if (target == null)
                throw new InvalidOperationException("Restore target is not set");

            if (target.Type == SourceItemType.User)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:Id");
                if (!string.IsNullOrWhiteSpace(_targetUserId))
                    _targetCalendarId = await GetDefaultRestoreTargetCalendar(_targetUserId, cancel);
            }
            else if (target.Type == SourceItemType.UserCalendar)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:UserId");
                if (!string.IsNullOrWhiteSpace(_targetUserId))
                    _targetCalendarId = await GetDefaultRestoreTargetCalendar(_targetUserId, cancel);
            }
            else if (target.Type == SourceItemType.Calendar)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:UserId");
                _targetCalendarId = target.Metadata.GetValueOrDefault("gsuite:Id");
            }
            else
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreCalendarInvalidTargetType", null, $"Restore target type {target.Type} is not valid for restoring calendar events.");
            }

            _hasLoadedTargetInfo = true;

            if (string.IsNullOrWhiteSpace(_targetUserId) || string.IsNullOrWhiteSpace(_targetCalendarId))
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreCalendarMissingIds", null, $"Missing target userId or calendarId for restoring calendar events.");
                return (null, null);
            }

            return (_targetUserId, _targetCalendarId);
        }

        private async Task<string> GetDefaultRestoreTargetCalendar(string userId, CancellationToken cancel)
        {
            const string RESTORED_CALENDAR_NAME = "Restored";

            var calendarService = Provider._apiHelper.GetCalendarService(userId);

            // Check if calendar already exists
            var calendars = await calendarService.CalendarList.List().ExecuteAsync(cancel);
            var existingCalendar = calendars.Items?.FirstOrDefault(c =>
                c.Summary?.Equals(RESTORED_CALENDAR_NAME, StringComparison.OrdinalIgnoreCase) == true);

            if (existingCalendar != null)
                return existingCalendar.Id;

            // Create new calendar
            var newCalendar = new Calendar
            {
                Summary = RESTORED_CALENDAR_NAME,
                TimeZone = "UTC"
            };

            var createdCalendar = await calendarService.Calendars.Insert(newCalendar).ExecuteAsync(cancel);
            return createdCalendar.Id;
        }

        /// <summary>
        /// Finds the events with an iCalendar id, which are a single event, or a series and
        /// its changed and cancelled occurrences
        /// </summary>
        /// <param name="userId">The user the calendar is accessed as</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="iCalUID">The iCalendar id</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The events</returns>
        private async Task<List<Event>> FindEventsByICalUID(string userId, string calendarId, string iCalUID, CancellationToken cancel)
        {
            if (_eventsByICalUID.TryGetValue((userId, calendarId, iCalUID), out var known))
                return known;

            var request = Provider._apiHelper.GetCalendarService(userId).Events.List(calendarId);
            request.ICalUID = iCalUID;

            var result = new List<Event>();
            do
            {
                var page = await request.ExecuteAsync(cancel);
                result.AddRange(page.Items ?? []);
                request.PageToken = page.NextPageToken;
            } while (!string.IsNullOrEmpty(request.PageToken));

            _eventsByICalUID[(userId, calendarId, iCalUID)] = result;
            return result;
        }

        /// <summary>
        /// Adds an event this restore created or changed to the events known for its iCalendar id,
        /// so that later lookups see it without asking the calendar again
        /// </summary>
        /// <param name="userId">The user the calendar is accessed as</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="calendarEvent">The event as the calendar returned it</param>
        private void RememberEvent(string userId, string calendarId, Event calendarEvent)
        {
            if (string.IsNullOrWhiteSpace(calendarEvent.ICalUID) || !_eventsByICalUID.TryGetValue((userId, calendarId, calendarEvent.ICalUID), out var known))
                return;

            known.RemoveAll(x => x.Id == calendarEvent.Id);
            known.Add(calendarEvent);
        }

        /// <summary>
        /// Gets a series by its id. The id is only the same as in the backup when the
        /// calendar is the one the backup was made from.
        /// </summary>
        /// <param name="userId">The user the calendar is accessed as</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="seriesId">The id of the series</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The series, or <c>null</c> if the calendar has no series with the id</returns>
        private async Task<Event?> FindSeriesById(string userId, string calendarId, string seriesId, CancellationToken cancel)
        {
            try
            {
                var series = await Provider._apiHelper.GetCalendarService(userId).Events.Get(calendarId, seriesId).ExecuteAsync(cancel);

                // A deleted event is still returned, as cancelled
                return series.Recurrence == null || string.Equals(series.Status, CalendarSourceEntry.CANCELLED_STATUS, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : series;
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async Task<string?> CreateEvent(string userId, string calendarId, Event eventItem, CancellationToken cancel)
        {
            var calendarService = Provider._apiHelper.GetCalendarService(userId);

            // Check for duplicates by iCalUID if available
            if (!Provider._ignoreExisting && !string.IsNullOrWhiteSpace(eventItem.ICalUID))
            {
                // The occurrences of a series have the iCalUID of the series, so a series is
                // only found if there is an event that recurs
                var existingEvents = await FindEventsByICalUID(userId, calendarId, eventItem.ICalUID, cancel);
                var duplicate = existingEvents.FirstOrDefault(e =>
                    eventItem.Recurrence == null || e.Recurrence != null);

                if (duplicate != null)
                {
                    Log.WriteInformationMessage(LOGTAG, "CreateEventSkipDuplicate", $"Event with ICalUID {eventItem.ICalUID} already exists, skipping.");
                    return duplicate.Id;
                }
            }

            // Clean up properties that shouldn't be sent on creation
            eventItem.Id = null;
            eventItem.ETag = null;
            eventItem.HtmlLink = null;
            eventItem.CreatedRaw = null;
            eventItem.UpdatedRaw = null;

            GoogleApiException conflict;
            try
            {
                var createdEvent = await calendarService.Events.Insert(eventItem, calendarId).ExecuteAsync(cancel);
                RememberEvent(userId, calendarId, createdEvent);
                _restoredEventIds.Add(createdEvent.Id);
                return createdEvent.Id;
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Conflict)
            {
                // Google makes the id of an event from its iCalUID, and refuses an id that the
                // calendar has, also if the event with the id was deleted
                conflict = ex;
            }

            if (!string.IsNullOrWhiteSpace(eventItem.ICalUID))
            {
                if (Provider._ignoreExisting)
                {
                    // Existing items are not looked at, so the event is restored as a copy,
                    // and the copy gets an id of its own when it has no iCalUID
                    eventItem.ICalUID = null;
                    var copiedEvent = await calendarService.Events.Insert(eventItem, calendarId).ExecuteAsync(cancel);
                    RememberEvent(userId, calendarId, copiedEvent);
                    _restoredEventIds.Add(copiedEvent.Id);
                    return copiedEvent.Id;
                }

                var deletedEvent = await FindDeletedEvent(userId, calendarId, eventItem.ICalUID, cancel);
                if (deletedEvent != null)
                {
                    // A deleted event keeps its id, so it is brought back by an update.
                    // The update is refused with a sequence below the one the calendar has.
                    eventItem.Id = deletedEvent.Id;
                    eventItem.Sequence = Math.Max(eventItem.Sequence ?? 0, deletedEvent.Sequence ?? 0);
                    if (string.IsNullOrEmpty(eventItem.Status) || string.Equals(eventItem.Status, CalendarSourceEntry.CANCELLED_STATUS, StringComparison.OrdinalIgnoreCase))
                        eventItem.Status = CONFIRMED_STATUS;

                    var restoredEvent = await calendarService.Events.Update(eventItem, calendarId, deletedEvent.Id).ExecuteAsync(cancel);
                    RememberEvent(userId, calendarId, restoredEvent);
                    _restoredEventIds.Add(restoredEvent.Id);
                    Log.WriteInformationMessage(LOGTAG, "CreateEventRestoreDeleted", $"Event with ICalUID {eventItem.ICalUID} was deleted in the calendar, restoring it.");
                    return restoredEvent.Id;
                }
            }

            Log.WriteWarningMessage(LOGTAG, "CreateEventConflict", conflict, Strings.CalendarEventAlreadyExists(eventItem.Summary ?? eventItem.ICalUID ?? ""));
            return null;
        }

        /// <summary>
        /// Finds an event that was deleted from the calendar by its iCalendar id. A deleted
        /// event is kept as cancelled and is left out of a normal listing.
        /// </summary>
        /// <param name="userId">The user the calendar is accessed as</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="iCalUID">The iCalendar id</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The deleted event, or <c>null</c> if there is none</returns>
        private async Task<Event?> FindDeletedEvent(string userId, string calendarId, string iCalUID, CancellationToken cancel)
        {
            var request = Provider._apiHelper.GetCalendarService(userId).Events.List(calendarId);
            request.ICalUID = iCalUID;
            request.ShowDeleted = true;

            do
            {
                var page = await request.ExecuteAsync(cancel);

                // A cancelled occurrence of a series is not a deleted event
                var deleted = page.Items?.FirstOrDefault(e =>
                    string.IsNullOrEmpty(e.RecurringEventId)
                    && string.Equals(e.Status, CalendarSourceEntry.CANCELLED_STATUS, StringComparison.OrdinalIgnoreCase));
                if (deleted != null)
                    return deleted;

                request.PageToken = page.NextPageToken;
            } while (!string.IsNullOrEmpty(request.PageToken));

            return null;
        }

        /// <summary>
        /// Restores a changed or cancelled occurrence of a series by applying it to the
        /// occurrence with the same original start in the restored series
        /// </summary>
        /// <param name="userId">The user the calendar is accessed as</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="seriesId">The id of the restored series, or <c>null</c> if the series is not part of the restore</param>
        /// <param name="occurrence">The occurrence from the backup</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The id of the occurrence in the calendar, or <c>null</c> if there is nothing to restore it to</returns>
        public async Task<string?> RestoreOccurrence(string userId, string calendarId, string? seriesId, Event occurrence, CancellationToken cancel)
        {
            // When existing items are ignored, nothing in the calendar is looked up, so an
            // occurrence without its series in the restore is not applied to a series there
            if (!Provider._ignoreExisting && seriesId == null && string.IsNullOrWhiteSpace(occurrence.ICalUID) && !string.IsNullOrEmpty(occurrence.RecurringEventId))
            {
                // A cancelled occurrence can come without an iCalUID, and without its series in
                // the restore there is none to use instead, so the series is looked up by its id
                var series = await FindSeriesById(userId, calendarId, occurrence.RecurringEventId, cancel);
                seriesId = series?.Id;
                occurrence.ICalUID = series?.ICalUID;
            }

            if (!Provider._ignoreExisting && !string.IsNullOrWhiteSpace(occurrence.ICalUID))
            {
                // A series this restore has put in the calendar has no changes of the user to
                // keep. An occurrence that was in the calendar without the series is still
                // listed as changed, but Google has put it back at its original start.
                var seriesIsRestored = seriesId != null && _restoredEventIds.Contains(seriesId);

                var existingEvents = await FindEventsByICalUID(userId, calendarId, occurrence.ICalUID, cancel);
                var duplicate = seriesIsRestored ? null : existingEvents.FirstOrDefault(e => HasSameOriginalStart(e, occurrence));
                if (duplicate != null)
                {
                    Log.WriteInformationMessage(LOGTAG, "RestoreOccurrenceSkipDuplicate", $"The occurrence {occurrence.Id} was already changed in the calendar, skipping.");
                    return duplicate.Id;
                }

                seriesId ??= existingEvents.FirstOrDefault(e => e.Recurrence != null)?.Id;
            }

            var isCancelled = string.Equals(occurrence.Status, CalendarSourceEntry.CANCELLED_STATUS, StringComparison.OrdinalIgnoreCase);
            if (seriesId == null)
            {
                if (isCancelled)
                {
                    Log.WriteInformationMessage(LOGTAG, "RestoreOccurrenceNoSeries", $"The cancelled occurrence {occurrence.Id} has no series in the calendar, skipping.");
                    return null;
                }

                // Without its series the occurrence is restored on its own. Google makes the id
                // from the iCalUID, and with the id of the occurrence it stores the event as an
                // occurrence of the series the calendar does not have. If the id is in use, as
                // it is when existing items are ignored and the series is there, CreateEvent
                // makes a single event instead.
                Log.WriteInformationMessage(LOGTAG, "RestoreOccurrenceAsSingleEvent", $"The occurrence {occurrence.Id} has no series in the restore or in the calendar, restoring it on its own.");
                occurrence.ICalUID = $"{occurrence.Id}@google.com";
                occurrence.RecurringEventId = null;
                occurrence.OriginalStartTime = null;
                return await CreateEvent(userId, calendarId, occurrence, cancel);
            }

            var calendarService = Provider._apiHelper.GetCalendarService(userId);
            var originalStart = occurrence.OriginalStartTime?.DateTimeRaw ?? occurrence.OriginalStartTime?.Date;
            var instancesRequest = calendarService.Events.Instances(calendarId, seriesId);
            instancesRequest.OriginalStart = originalStart;
            var instances = await instancesRequest.ExecuteAsync(cancel);
            var instance = instances.Items?.FirstOrDefault(e => HasSameOriginalStart(e, occurrence));
            if (instance == null)
            {
                if (!isCancelled)
                    Log.WriteWarningMessage(LOGTAG, "RestoreOccurrenceNotFound", null, Strings.CalendarOccurrenceNotFound(occurrence.Summary ?? occurrence.Id, originalStart ?? ""));
                return null;
            }

            if (isCancelled)
            {
                instance.Status = CalendarSourceEntry.CANCELLED_STATUS;
                occurrence = instance;
            }
            else
            {
                // An update replaces the whole event, so it has to keep what identifies the occurrence
                occurrence.Id = instance.Id;
                occurrence.ICalUID = instance.ICalUID;
                occurrence.RecurringEventId = instance.RecurringEventId;
                occurrence.OriginalStartTime = instance.OriginalStartTime;
                occurrence.Sequence = instance.Sequence;
                occurrence.ETag = null;
                occurrence.HtmlLink = null;
                occurrence.CreatedRaw = null;
                occurrence.UpdatedRaw = null;
            }

            var updatedEvent = await calendarService.Events.Update(occurrence, calendarId, instance.Id).ExecuteAsync(cancel);
            RememberEvent(userId, calendarId, updatedEvent);
            return updatedEvent.Id;
        }

        /// <summary>
        /// Checks if two events are the same occurrence of a series. The original start stays
        /// the same when an occurrence is moved.
        /// </summary>
        /// <param name="first">The first event</param>
        /// <param name="second">The second event</param>
        /// <returns><c>true</c> if both have the same original start; <c>false</c> otherwise</returns>
        private static bool HasSameOriginalStart(Event first, Event second)
            => first.OriginalStartTime != null && second.OriginalStartTime != null
                && first.OriginalStartTime.Date == second.OriginalStartTime.Date
                && first.OriginalStartTime.DateTimeDateTimeOffset == second.OriginalStartTime.DateTimeDateTimeOffset;

        public async Task AddAttachment(string userId, string calendarId, string eventId, string fileName, Stream contentStream, string mimeType, CancellationToken cancel)
        {
            var calendarService = Provider._apiHelper.GetCalendarService(userId);

            // Google Calendar API doesn't support direct attachment uploads
            // Attachments need to be stored in Drive and linked
            // For now, we log a warning
            Log.WriteWarningMessage(LOGTAG, "CalendarAttachmentsNotSupported", null, $"Calendar attachments are not directly supported in Google Calendar API. File: {fileName}");
        }

        public async Task RestoreAcls(string userId, string calendarId, Stream aclStream, CancellationToken cancel)
        {
            var calendarService = Provider._apiHelper.GetCalendarService(userId);

            // Deserialize the ACL list
            Acl? acl;
            try
            {
                acl = await JsonSerializer.DeserializeAsync<Acl>(aclStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            }
            catch (Exception ex)
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreCalendarAclInvalid", ex, $"Invalid ACL data for calendar {calendarId}");
                return;
            }

            if (acl?.Items == null || acl.Items.Count == 0)
                return;

            foreach (var aclRule in acl.Items)
            {
                try
                {
                    // Skip owner permissions (can't change ownership easily)
                    if (aclRule.Role == "owner")
                        continue;

                    // Create a new ACL rule without the ID and ETag (these are assigned by Google)
                    var newAclRule = new AclRule
                    {
                        Role = aclRule.Role,
                        Scope = aclRule.Scope != null ? new AclRule.ScopeData
                        {
                            Type = aclRule.Scope.Type,
                            Value = aclRule.Scope.Value
                        } : null
                    };

                    await calendarService.Acl.Insert(newAclRule, calendarId).ExecuteAsync(cancel);
                }
                catch (Exception ex)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreCalendarAclFailed", ex, $"Failed to restore ACL rule with role {aclRule.Role} for calendar {calendarId}");
                }
            }
        }
    }

    private async Task RestoreCalendarEvents(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var events = GetMetadataByType(SourceItemType.CalendarEvent);
        if (events.Count == 0)
            return;

        (var userId, var calendarId) = await CalendarRestore.GetUserIdAndCalendarTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(calendarId))
            return;

        // Group attachments by event path
        var attachments = GetMetadataByType(SourceItemType.CalendarEventAttachment)
            .GroupBy(k => Util.AppendDirSeparator(Path.GetDirectoryName(k.Key.TrimEnd(Path.DirectorySeparatorChar)) ?? ""))
            .ToDictionary(g => g.Key, g => g.ToList());

        var calendarEvents = new List<(string Path, Event Event)>();
        foreach (var eventItem in events)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = eventItem.Key;
                var contentPath = SystemIO.IO_OS.PathCombine(originalPath, "content.json");
                var contentEntry = _temporaryFiles.GetValueOrDefault(contentPath);

                if (contentEntry == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreCalendarEventsMissingContent", null, $"Missing content for event {originalPath}, skipping.");
                    continue;
                }

                Event? calendarEvent;
                using (var contentStream = SystemIO.IO_OS.FileOpenRead(contentEntry))
                {
                    calendarEvent = await JsonSerializer.DeserializeAsync<Event>(contentStream, cancellationToken: cancel);
                }

                if (calendarEvent == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreCalendarEventsInvalidContent", null, $"Invalid content for event {originalPath}, skipping.");
                    continue;
                }

                calendarEvents.Add((originalPath, calendarEvent));
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreCalendarEventsFailed", ex, $"Failed to restore event {eventItem.Key}");
            }
        }

        // The occurrences are applied to the restored series, so the series have to be there first
        var restoredEventIds = new Dictionary<string, string>();

        // The ids of all events in the restore, with the iCalUID if the event could be read
        var iCalUIDs = new Dictionary<string, string?>();
        foreach (var eventItem in events)
            if (eventItem.Value.GetValueOrDefault("gsuite:Id") is { } id)
                iCalUIDs[id] = null;
        foreach (var (_, calendarEvent) in calendarEvents)
            if (calendarEvent.Id != null)
                iCalUIDs[calendarEvent.Id] = calendarEvent.ICalUID;

        foreach (var (originalPath, calendarEvent) in calendarEvents.OrderBy(x => !string.IsNullOrEmpty(x.Event.RecurringEventId)))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var contentPath = SystemIO.IO_OS.PathCombine(originalPath, "content.json");
                var icsPath = SystemIO.IO_OS.PathCombine(originalPath, "event.ics");

                var originalId = calendarEvent.Id;
                string? newEventId;
                if (string.IsNullOrEmpty(calendarEvent.RecurringEventId))
                {
                    newEventId = await CalendarRestore.CreateEvent(userId, calendarId, calendarEvent, cancel);
                }
                else
                {
                    var seriesId = restoredEventIds.GetValueOrDefault(calendarEvent.RecurringEventId);
                    if (iCalUIDs.TryGetValue(calendarEvent.RecurringEventId, out var seriesICalUID) && seriesId == null)
                    {
                        Log.WriteWarningMessage(LOGTAG, "RestoreOccurrenceSeriesNotRestored", null, Strings.CalendarSeriesNotRestored(calendarEvent.Summary ?? calendarEvent.Id ?? originalPath));
                        continue;
                    }

                    // Google does not promise an iCalUID for cancelled occurrences
                    calendarEvent.ICalUID ??= seriesICalUID;
                    newEventId = await CalendarRestore.RestoreOccurrence(userId, calendarId, seriesId, calendarEvent, cancel);
                }

                if (newEventId != null && originalId != null)
                    restoredEventIds[originalId] = newEventId;

                // Restore attachments if any
                var eventPathWithSep = Util.AppendDirSeparator(originalPath);
                if (newEventId != null && attachments.TryGetValue(eventPathWithSep, out var eventAttachments))
                {
                    foreach (var att in eventAttachments)
                    {
                        try
                        {
                            var attPath = att.Key;
                            var attMetadata = att.Value;
                            var name = attMetadata.GetValueOrDefault("gsuite:Name") ?? "attachment";
                            var mimeType = attMetadata.GetValueOrDefault("gsuite:MimeType") ?? "application/octet-stream";

                            if (_temporaryFiles.TryRemove(attPath, out var attContent))
                            {
                                using var attStream = SystemIO.IO_OS.FileOpenRead(attContent);
                                await CalendarRestore.AddAttachment(userId, calendarId, newEventId, name, attStream, mimeType, cancel);
                                _metadata.TryRemove(attPath, out _);
                                attContent?.Dispose();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreCalendarAttachmentFailed", ex, $"Failed to restore attachment for event {originalPath}");
                        }
                    }
                }

                _metadata.TryRemove(originalPath, out _);
                _metadata.TryRemove(contentPath, out _);
                _temporaryFiles.TryRemove(contentPath, out var cFile);
                cFile?.Dispose();

                // We do not use the ICS file for restore, so we can remove it
                _metadata.TryRemove(icsPath, out _);
                _temporaryFiles.TryRemove(icsPath, out var iFile);
                iFile?.Dispose();

            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreCalendarEventsFailed", ex, $"Failed to restore event {originalPath}");
            }
        }
    }

    private async Task RestoreCalendarAcls(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var aclEntries = GetMetadataByType(SourceItemType.CalendarEventACL);
        if (aclEntries.Count == 0)
            return;

        (var userId, var calendarId) = await CalendarRestore.GetUserIdAndCalendarTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(calendarId))
            return;

        foreach (var aclEntry in aclEntries)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = aclEntry.Key;
                var contentEntry = _temporaryFiles.GetValueOrDefault(originalPath);

                if (contentEntry == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreCalendarAclsMissingContent", null, $"Missing content for ACL {originalPath}, skipping.");
                    continue;
                }

                using (var contentStream = SystemIO.IO_OS.FileOpenRead(contentEntry))
                {
                    await CalendarRestore.RestoreAcls(userId, calendarId, contentStream, cancel);
                }

                _metadata.TryRemove(originalPath, out _);
                _temporaryFiles.TryRemove(originalPath, out var contentFile);
                contentFile?.Dispose();
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreCalendarAclsFailed", ex, $"Failed to restore ACLs for {aclEntry.Key}");
            }
        }
    }
}
