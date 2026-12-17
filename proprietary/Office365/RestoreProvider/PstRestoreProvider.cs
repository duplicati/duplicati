// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Utility;
using Duplicati.Proprietary.Office365.SourceItems;
using PstBuilder.Eml;
using PstBuilder.Messaging;

namespace Duplicati.Proprietary.Office365;

/// <summary>
/// Restores the mail, calendars, contacts and tasks of a Microsoft 365 backup into an Outlook data
/// file (.pst) instead of into a tenant. The restored files are staged in temporary files, and the
/// data file is written when the restore is finalized.
/// </summary>
public sealed class PstRestoreProvider : IRestoreDestinationProviderModule
{
    /// <summary>
    /// Log tag for PstRestoreProvider
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType<PstRestoreProvider>();

    /// <summary>
    /// The folder that receives messages stored directly in the root of the mailbox
    /// </summary>
    private const string ROOT_MESSAGES_FOLDER = "Mailbox root";

    /// <summary>
    /// The folder that receives the contacts that are not in a contact folder
    /// </summary>
    private const string CONTACTS_FOLDER = "Contacts";

    /// <summary>
    /// The folder that receives events whose calendar is not part of the restore
    /// </summary>
    private const string CALENDAR_FOLDER = "Calendar";

    /// <summary>
    /// The folder that receives tasks whose task list is not part of the restore
    /// </summary>
    private const string TASKS_FOLDER = "Tasks";

    /// <summary>
    /// The container class of a mail folder
    /// </summary>
    private const string MAIL_FOLDER_CLASS = "IPF.Note";

    /// <summary>
    /// The container class of a calendar folder
    /// </summary>
    private const string CALENDAR_FOLDER_CLASS = "IPF.Appointment";

    /// <summary>
    /// The container class of a contacts folder
    /// </summary>
    private const string CONTACT_FOLDER_CLASS = "IPF.Contact";

    /// <summary>
    /// The container class of a task folder
    /// </summary>
    private const string TASK_FOLDER_CLASS = "IPF.Task";

    /// <summary>
    /// The message flag marking a message as read (MSGFLAG_READ)
    /// </summary>
    private const int MSGFLAG_READ = 0x1;

    /// <summary>
    /// The name Graph gives the default To Do list
    /// </summary>
    private const string DEFAULT_TASK_LIST = "defaultList";

    /// <summary>
    /// The metadata key naming the well-known role of a mail folder, for backups that record it
    /// </summary>
    private const string WELL_KNOWN_NAME_KEY = "o365:WellKnownName";

    /// <summary>
    /// The roles of the mail folders, by the well-known name Graph gives them and by the English
    /// display name they have in a mailbox that was created in English. An older backup does not
    /// record the well-known name, so from such a backup a mailbox in another language gets no
    /// mail folder roles.
    /// </summary>
    private static readonly Dictionary<string, SpecialFolder> MAIL_FOLDER_ROLES = new(StringComparer.OrdinalIgnoreCase)
    {
        { "inbox", SpecialFolder.Inbox },
        { "outbox", SpecialFolder.Outbox },
        { "sentitems", SpecialFolder.SentItems },
        { "sent items", SpecialFolder.SentItems },
        { "deleteditems", SpecialFolder.DeletedItems },
        { "deleted items", SpecialFolder.DeletedItems },
        { "drafts", SpecialFolder.Drafts }
    };

    /// <summary>
    /// The path of the data file to write
    /// </summary>
    private readonly string _pstPath;

    /// <summary>
    /// Whether an existing data file may be replaced
    /// </summary>
    private readonly bool _overwrite;

    /// <summary>
    /// Temporary files holding the restored content, by restore path
    /// </summary>
    private readonly ConcurrentDictionary<string, TempFile> _temporaryFiles = new();

    /// <summary>
    /// Metadata recorded during the restore, by restore path without a trailing separator
    /// </summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, string?>> _metadata = new();

    /// <summary>
    /// The state of writing one data file: what has been written, and which staged files were used
    /// </summary>
    /// <param name="Session">The export session</param>
    /// <param name="IncludeUserFolders">Whether the user owning an item is a folder level</param>
    /// <param name="Total">The number of items to write</param>
    /// <param name="Progress">The progress callback</param>
    private sealed record WriteState(PstExportSession Session, bool IncludeUserFolders, int Total, Action<double>? Progress)
    {
        /// <summary>
        /// The staged files that have been used
        /// </summary>
        public HashSet<string> Consumed { get; } = [];

        /// <summary>
        /// The roles given out, by folder path
        /// </summary>
        public Dictionary<string, SpecialFolder> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The container class of the folders that separate the kinds of items, by folder path
        /// </summary>
        public Dictionary<string, string> FolderOwners { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The names given to folders that share their name with a folder of another kind, by
        /// container class and original folder path
        /// </summary>
        public Dictionary<(string FolderClass, string Path), string> Renamed { get; } = [];

        public int Messages { get; set; }
        public int Events { get; set; }
        public int Contacts { get; set; }
        public int Tasks { get; set; }
        public int Failed { get; set; }
        public int Processed { get; set; }

        /// <summary>
        /// Reports that an item has been handled
        /// </summary>
        public void ItemDone()
        {
            Processed++;
            Progress?.Invoke(Total == 0 ? 1.0 : Math.Min(1.0, Processed / (double)Total));
        }
    }

    /// <summary>
    /// Default constructor, only used for loading metadata about the provider
    /// </summary>
    public PstRestoreProvider()
    {
        _pstPath = null!;
        _overwrite = false;
    }

    /// <summary>
    /// Constructs the provider with the given URL and options
    /// </summary>
    /// <param name="url">The destination URL, naming the data file to write</param>
    /// <param name="options">The options for the restore operation</param>
    public PstRestoreProvider(string url, Dictionary<string, string?> options)
    {
        var uri = new RelaxedUri(url);
        var path = uri.HostAndPath;
        if (string.IsNullOrWhiteSpace(path))
            throw new UserInformationException(Strings.PstRestoreMissingPath(OptionsHelper.PstModuleKey), "PstRestoreMissingPath");

        _pstPath = Path.GetFullPath(path);
        _overwrite = Library.Utility.Utility.ParseBoolOption(options, "overwrite");
    }

    /// <inheritdoc />
    public string Key => OptionsHelper.PstModuleKey;

    /// <inheritdoc />
    public string DisplayName => Strings.PstProviderDisplayName;

    /// <inheritdoc />
    public string Description => Strings.PstProviderDescription;

    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands => [];

    /// <inheritdoc />
    public string TargetDestination => _pstPath;

    /// <inheritdoc />
    public Task Initialize(CancellationToken cancel)
    {
        var folder = Path.GetDirectoryName(_pstPath);
        if (string.IsNullOrEmpty(folder) || !SystemIO.IO_OS.DirectoryExists(new PathString(folder)))
            throw new UserInformationException(Strings.PstRestoreFolderMissing(folder ?? ""), "PstRestoreFolderMissing");

        if (SystemIO.IO_OS.DirectoryExists(new PathString(_pstPath)))
            throw new UserInformationException(Strings.PstRestoreTargetIsFolder(_pstPath), "PstRestoreTargetIsFolder");

        if (!_overwrite && SystemIO.IO_OS.FileExists(new PathString(_pstPath)))
            throw new UserInformationException(Strings.PstRestoreTargetExists(_pstPath, "overwrite"), "PstRestoreTargetExists");

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task Test(CancellationToken cancellationToken)
        => Initialize(cancellationToken);

    /// <inheritdoc />
    public Task<bool> CreateFolderIfNotExists(string path, CancellationToken cancel)
        // Folders are created in the data file from the recorded metadata
        => Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> FileExists(string path, CancellationToken cancel)
        => Task.FromResult(_temporaryFiles.ContainsKey(path));

    /// <inheritdoc />
    public Task<Stream> OpenWrite(string path, CancellationToken cancel)
    {
        var file = _temporaryFiles.GetOrAdd(path, _ => new TempFile());
        return Task.FromResult<Stream>(SystemIO.IO_OS.FileOpenWrite(file));
    }

    /// <inheritdoc />
    public Task<Stream> OpenRead(string path, CancellationToken cancel)
    {
        if (!_temporaryFiles.TryGetValue(path, out var file))
            throw new FileNotFoundException($"File not found: {path}");

        return Task.FromResult<Stream>(SystemIO.IO_OS.FileOpenRead(file));
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadWrite(string path, CancellationToken cancel)
    {
        var file = _temporaryFiles.GetOrAdd(path, _ => new TempFile());
        return Task.FromResult<Stream>(SystemIO.IO_OS.FileOpenReadWrite(file));
    }

    /// <inheritdoc />
    public Task<long> GetFileLength(string path, CancellationToken cancel)
    {
        if (!_temporaryFiles.TryGetValue(path, out var file))
            throw new FileNotFoundException($"File not found: {path}");

        return Task.FromResult(SystemIO.IO_OS.FileLength(file));
    }

    /// <inheritdoc />
    public Task<bool> HasReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.FromResult(false);

    /// <inheritdoc />
    public Task ClearReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task<bool> WriteMetadata(string path, Dictionary<string, string?> metadata, bool restoreSymlinkMetadata, bool restorePermissions, bool hasRestoredEntriesBelow, CancellationToken cancel)
    {
        _metadata[TrimSeparator(path)] = metadata;
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task DeleteFolder(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task DeleteFile(string path, CancellationToken cancel)
    {
        if (_temporaryFiles.TryRemove(path, out var file))
            file.Dispose();

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IList<string> GetPriorityFiles() => Array.Empty<string>();

    /// <inheritdoc />
    public async Task Finalize(Action<double>? progressCallback, bool isComplete, CancellationToken cancel)
    {
        try
        {
            var emails = GetMetadataByType(SourceItemType.UserMailboxEmail);
            var events = GetMetadataByType(SourceItemType.CalendarEvent);
            var contacts = GetMetadataByType(SourceItemType.UserContact);
            var tasks = GetMetadataByType(SourceItemType.TaskListTask);
            var folderCount = GetMetadataByType(SourceItemType.UserMailboxFolder).Count + GetMetadataByType(SourceItemType.Calendar).Count
                + GetMetadataByType(SourceItemType.UserContactFolder).Count + GetMetadataByType(SourceItemType.TaskList).Count;

            var contactGroups = GetMetadataByType(SourceItemType.UserContactGroup);
            var total = emails.Count + events.Count + contacts.Count + contactGroups.Count + tasks.Count;
            if (total == 0 && folderCount == 0)
            {
                Log.WriteWarningMessage(LOGTAG, "PstRestoreNothingToWrite", null, $"The restore contains no mail, calendars, contacts or tasks, so no data file was written to {_pstPath}.");
                return;
            }

            // With several users in one restore, each user gets a top-level folder
            var includeUserFolders = GetMetadataByType(SourceItemType.User).Count > 1;

            PstExportResult result;
            WriteState state;
            using (var session = PstExportSession.Create(_pstPath))
            {
                state = new WriteState(session, includeUserFolders, total, progressCallback);
                await CreateFoldersAsync(state, contacts.Count + contactGroups.Count > 0, cancel).ConfigureAwait(false);
                await AddMessagesAsync(state, emails, cancel).ConfigureAwait(false);
                await AddEventsAsync(state, events, cancel).ConfigureAwait(false);
                await AddContactsAsync(state, contacts, cancel).ConfigureAwait(false);
                await AddContactGroupsAsync(state, contactGroups, cancel).ConfigureAwait(false);
                await AddTasksAsync(state, tasks, cancel).ConfigureAwait(false);
                result = await session.CompleteAsync(cancel).ConfigureAwait(false);
            }

            // An item that could not be written, for instance because of an attachment too large for
            // a data file, was left out by the writer; the rest of the restore is not affected
            foreach (var failure in result.Failures)
            {
                state.Failed++;
                if (failure.MessageClass.StartsWith("IPM.Appointment", StringComparison.OrdinalIgnoreCase)) state.Events--;
                else if (failure.MessageClass.StartsWith("IPM.Contact", StringComparison.OrdinalIgnoreCase) || failure.MessageClass.StartsWith("IPM.DistList", StringComparison.OrdinalIgnoreCase)) state.Contacts--;
                else if (failure.MessageClass.StartsWith("IPM.Task", StringComparison.OrdinalIgnoreCase)) state.Tasks--;
                else state.Messages--;
                Log.WriteWarningMessage(LOGTAG, "PstRestoreItemFailed", failure.Error, $"Failed to write \"{failure.Subject}\" to the data file: {failure.Error.Message}");
            }

            var otherItems = _temporaryFiles.Keys.Count(x => !state.Consumed.Contains(x));
            if (otherItems > 0)
                Log.WriteWarningMessage(LOGTAG, "PstRestoreSkippedItems", null, $"Only mail, calendars, contacts and tasks are written to the data file; {otherItems} restored file(s) of other types were skipped.");

            Log.WriteInformationMessage(LOGTAG, "PstRestoreCompleted", $"Wrote {state.Messages} message(s), {state.Events} calendar item(s), {state.Contacts} contact(s) and {state.Tasks} task(s) to {string.Join(", ", result.Parts.Select(x => x.Name))}; {state.Failed} item(s) could not be written.");
        }
        finally
        {
            ReleaseTemporaryFiles();
        }
    }

    /// <inheritdoc />
    public void Dispose()
        => ReleaseTemporaryFiles();

    /// <summary>
    /// Deletes the staged files and forgets the recorded metadata
    /// </summary>
    private void ReleaseTemporaryFiles()
    {
        foreach (var key in _temporaryFiles.Keys.ToList())
            if (_temporaryFiles.TryRemove(key, out var file))
                file.Dispose();

        _metadata.Clear();
    }

    /// <summary>
    /// Runs the mapping of one item, counting and logging a failure instead of stopping the restore
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="path">The restore path of the item</param>
    /// <param name="add">Maps and adds the item; returns <c>false</c> if the item could not be read</param>
    /// <returns>An awaitable task</returns>
    private static async Task TryAddAsync(WriteState state, string path, Func<Task<bool>> add)
    {
        try
        {
            if (!await add().ConfigureAwait(false))
                state.Failed++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.Failed++;
            Log.WriteWarningMessage(LOGTAG, "PstRestoreItemFailed", ex, $"Failed to add {path} to the data file: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates the folders of the restore, including the empty ones, and gives the folders Outlook
    /// treats specially their role. A data file has one Inbox, one default calendar and so on, so
    /// the roles are only given out when the restore is of a single user.
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="hasContacts">Whether the restore has contacts</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task CreateFoldersAsync(WriteState state, bool hasContacts, CancellationToken cancel)
    {
        async Task SetRoleAsync(string folderPath, SpecialFolder role)
        {
            if (state.IncludeUserFolders || state.Roles.ContainsValue(role) || state.Roles.ContainsKey(folderPath))
                return;

            state.Roles[folderPath] = role;
            await state.Session.SetSpecialFolderAsync(folderPath, role, cancel).ConfigureAwait(false);
        }

        foreach (var folder in GetMetadataByType(SourceItemType.UserMailboxFolder))
        {
            var folderPath = GetFolderPath(folder.Key, state, false, SourceItemType.UserMailboxFolder, MAIL_FOLDER_CLASS, null, ROOT_MESSAGES_FOLDER);
            await state.Session.EnsureFolderAsync(folderPath, MAIL_FOLDER_CLASS, cancel).ConfigureAwait(false);

            // Only a top-level folder can be one of the standard mail folders
            if (FolderPath.Split(folderPath).Length != 1)
                continue;

            var name = folder.Value.GetValueOrDefault(WELL_KNOWN_NAME_KEY);
            if (string.IsNullOrWhiteSpace(name))
                name = folder.Value.GetValueOrDefault("o365:Name");
            if (!string.IsNullOrWhiteSpace(name) && MAIL_FOLDER_ROLES.TryGetValue(name.Trim(), out var role))
                await SetRoleAsync(folderPath, role).ConfigureAwait(false);
        }

        foreach (var calendar in GetMetadataByType(SourceItemType.Calendar))
        {
            var folderPath = GetFolderPath(calendar.Key, state, false, SourceItemType.Calendar, CALENDAR_FOLDER_CLASS, null, CALENDAR_FOLDER);
            await state.Session.EnsureFolderAsync(folderPath, CALENDAR_FOLDER_CLASS, cancel).ConfigureAwait(false);
            if (string.Equals(calendar.Value.GetValueOrDefault("o365:IsDefaultCalendar"), bool.TrueString, StringComparison.OrdinalIgnoreCase))
                await SetRoleAsync(folderPath, SpecialFolder.Calendar).ConfigureAwait(false);
        }

        // The contacts that are not in a contact folder go to a folder of their own, which is the
        // default contacts folder; the contact folders are its subfolders
        var contactFolders = GetMetadataByType(SourceItemType.UserContactFolder);
        if (hasContacts || contactFolders.Count > 0)
        {
            var rootPaths = GetMetadataByType(SourceItemType.UserContact).Concat(GetMetadataByType(SourceItemType.UserContactGroup)).Concat(contactFolders)
                .Select(x => GetFolderPath(x.Key, state, false, SourceItemType.User, CONTACT_FOLDER_CLASS, CONTACTS_FOLDER, null))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var folderPath in rootPaths)
            {
                await state.Session.EnsureFolderAsync(folderPath, CONTACT_FOLDER_CLASS, cancel).ConfigureAwait(false);
                await SetRoleAsync(folderPath, SpecialFolder.Contacts).ConfigureAwait(false);
            }

            foreach (var folder in contactFolders)
                await state.Session.EnsureFolderAsync(GetFolderPath(folder.Key, state, false, SourceItemType.UserContactFolder, CONTACT_FOLDER_CLASS, CONTACTS_FOLDER, null), CONTACT_FOLDER_CLASS, cancel).ConfigureAwait(false);
        }

        foreach (var list in GetMetadataByType(SourceItemType.TaskList))
        {
            var folderPath = GetFolderPath(list.Key, state, false, SourceItemType.TaskList, TASK_FOLDER_CLASS, null, TASKS_FOLDER);
            await state.Session.EnsureFolderAsync(folderPath, TASK_FOLDER_CLASS, cancel).ConfigureAwait(false);
            if (string.Equals(list.Value.GetValueOrDefault("o365:WellknownListName"), DEFAULT_TASK_LIST, StringComparison.OrdinalIgnoreCase))
                await SetRoleAsync(folderPath, SpecialFolder.Tasks).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds the mail
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="emails">The messages</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AddMessagesAsync(WriteState state, List<KeyValuePair<string, Dictionary<string, string?>>> emails, CancellationToken cancel)
    {
        foreach (var email in emails)
        {
            cancel.ThrowIfCancellationRequested();
            await TryAddAsync(state, email.Key, async () =>
            {
                var folderPath = GetFolderPath(email.Key, state, true, SourceItemType.UserMailboxFolder, MAIL_FOLDER_CLASS, null, ROOT_MESSAGES_FOLDER);
                var item = await ReadMessageAsync(state, email.Key, email.Value, GetRole(state.Roles, folderPath), cancel).ConfigureAwait(false);
                if (item == null)
                    return false;

                await state.Session.AddMessageAsync(folderPath, item, MAIL_FOLDER_CLASS, cancel).ConfigureAwait(false);
                state.Messages++;
                return true;
            }).ConfigureAwait(false);
            state.ItemDone();
        }
    }

    /// <summary>
    /// Adds the calendar events. A changed occurrence of a series is stored as an event of its own
    /// in the backup, so the events are all read first and the changed occurrences are recorded on
    /// their series before anything is written.
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="events">The events</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AddEventsAsync(WriteState state, List<KeyValuePair<string, Dictionary<string, string?>>> events, CancellationToken cancel)
    {
        var read = new List<(string Path, string Id, string? SeriesId, string Type, JsonDocument Document, AppointmentItem Item)>();
        try
        {
            foreach (var entry in events)
            {
                cancel.ThrowIfCancellationRequested();
                var added = read.Count;
                await TryAddAsync(state, entry.Key, async () =>
                {
                    var doc = await ReadJsonAsync(state, SystemIO.IO_OS.PathCombine(entry.Key, "content.json"), cancel).ConfigureAwait(false);
                    if (doc == null)
                        return false;

                    read.Add((
                        entry.Key,
                        GetString(doc.RootElement, "id") ?? entry.Value.GetValueOrDefault("o365:Id") ?? "",
                        GetString(doc.RootElement, "seriesMasterId"),
                        GetString(doc.RootElement, "type")?.ToLowerInvariant() ?? "",
                        doc,
                        PstItemMapper.ToAppointment(doc.RootElement)));
                    return true;
                }).ConfigureAwait(false);

                // An event that could not be read is done; the others are done when they are written
                if (read.Count == added)
                    state.ItemDone();
            }

            var series = read.Where(x => x.Type == "seriesmaster" && !string.IsNullOrEmpty(x.Id))
                .GroupBy(x => x.Id)
                .ToDictionary(x => x.Key, x => x.First().Item);

            // The occurrences that are written as part of their series
            var partOfSeries = new HashSet<string>();
            foreach (var entry in read)
            {
                if (string.IsNullOrEmpty(entry.SeriesId) || !series.TryGetValue(entry.SeriesId, out var master))
                    continue;

                if (entry.Type == "occurrence" || PstItemMapper.AddException(master, entry.Document.RootElement, entry.Item))
                    partOfSeries.Add(entry.Path);
            }

            foreach (var entry in read)
            {
                cancel.ThrowIfCancellationRequested();
                await TryAddAsync(state, entry.Path, async () =>
                {
                    if (!partOfSeries.Contains(entry.Path))
                    {
                        var message = entry.Item.ToMessageItem();
                        message.Attachments.AddRange(GetEventAttachments(state, entry.Path));

                        var folderPath = GetFolderPath(entry.Path, state, true, SourceItemType.Calendar, CALENDAR_FOLDER_CLASS, null, CALENDAR_FOLDER);
                        await state.Session.AddMessageAsync(folderPath, message, CALENDAR_FOLDER_CLASS, cancel).ConfigureAwait(false);
                    }

                    state.Events++;
                    return true;
                }).ConfigureAwait(false);
                state.ItemDone();
            }
        }
        finally
        {
            foreach (var entry in read)
                entry.Document.Dispose();
        }
    }

    /// <summary>
    /// Adds the contacts
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="contacts">The contacts</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AddContactsAsync(WriteState state, List<KeyValuePair<string, Dictionary<string, string?>>> contacts, CancellationToken cancel)
    {
        foreach (var contact in contacts)
        {
            cancel.ThrowIfCancellationRequested();
            await TryAddAsync(state, contact.Key, async () =>
            {
                using var doc = await ReadJsonAsync(state, contact.Key, cancel).ConfigureAwait(false);
                if (doc == null)
                    return false;

                var item = PstItemMapper.ToContact(doc.RootElement);
                var photoPath = ReplaceExtension(contact.Key, ".json", ".photo");
                if (_temporaryFiles.TryGetValue(photoPath, out var photoFile))
                {
                    state.Consumed.Add(photoPath);
                    item.Photo = await File.ReadAllBytesAsync(photoFile, cancel).ConfigureAwait(false);
                }

                var folderPath = GetFolderPath(contact.Key, state, true, SourceItemType.UserContactFolder, CONTACT_FOLDER_CLASS, CONTACTS_FOLDER, null);
                await state.Session.AddContactAsync(folderPath, item, cancel).ConfigureAwait(false);
                state.Contacts++;
                return true;
            }).ConfigureAwait(false);
            state.ItemDone();
        }
    }

    /// <summary>
    /// Adds the contact groups, as distribution lists. The members of a group are stored next to it.
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="groups">The contact groups</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AddContactGroupsAsync(WriteState state, List<KeyValuePair<string, Dictionary<string, string?>>> groups, CancellationToken cancel)
    {
        foreach (var group in groups)
        {
            cancel.ThrowIfCancellationRequested();
            await TryAddAsync(state, group.Key, async () =>
            {
                using var doc = await ReadJsonAsync(state, group.Key, cancel).ConfigureAwait(false);
                if (doc == null)
                    return false;

                var membersPath = ReplaceExtension(group.Key, ".json", ".members.json");
                using var members = _temporaryFiles.ContainsKey(membersPath) ? await ReadJsonAsync(state, membersPath, cancel).ConfigureAwait(false) : null;

                var folderPath = GetFolderPath(group.Key, state, true, SourceItemType.UserContactFolder, CONTACT_FOLDER_CLASS, CONTACTS_FOLDER, null);
                await state.Session.AddDistributionListAsync(folderPath, PstItemMapper.ToDistributionList(doc.RootElement, members?.RootElement), cancel).ConfigureAwait(false);
                state.Contacts++;
                return true;
            }).ConfigureAwait(false);
            state.ItemDone();
        }
    }

    /// <summary>
    /// Adds the tasks
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="tasks">The tasks</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AddTasksAsync(WriteState state, List<KeyValuePair<string, Dictionary<string, string?>>> tasks, CancellationToken cancel)
    {
        foreach (var task in tasks)
        {
            cancel.ThrowIfCancellationRequested();
            await TryAddAsync(state, task.Key, async () =>
            {
                using var doc = await ReadJsonAsync(state, task.Key, cancel).ConfigureAwait(false);
                if (doc == null)
                    return false;

                var folderPath = GetFolderPath(task.Key, state, true, SourceItemType.TaskList, TASK_FOLDER_CLASS, null, TASKS_FOLDER);
                await state.Session.AddTaskAsync(folderPath, PstItemMapper.ToTask(doc.RootElement), cancel).ConfigureAwait(false);
                state.Tasks++;
                return true;
            }).ConfigureAwait(false);
            state.ItemDone();
        }
    }

    /// <summary>
    /// Gets the attachments of an event, which are read from their staged files when the event is written
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="eventPath">The restore path of the event</param>
    /// <returns>The attachments</returns>
    private List<AttachmentItem> GetEventAttachments(WriteState state, string eventPath)
    {
        var result = new List<AttachmentItem>();
        var prefix = TrimSeparator(eventPath) + Path.DirectorySeparatorChar;
        foreach (var file in _temporaryFiles.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!_metadata.TryGetValue(file.Key, out var metadata) || metadata.GetValueOrDefault("o365:Type") != SourceItemType.CalendarEventAttachment.ToString())
                continue;

            state.Consumed.Add(file.Key);
            var name = metadata.GetValueOrDefault("o365:Name");
            result.Add(AttachmentItem.FromFile(file.Value, string.IsNullOrWhiteSpace(name) ? "attachment" : name, metadata.GetValueOrDefault("o365:ContentType")));
        }

        return result;
    }

    /// <summary>
    /// Builds the message to store from the staged content and metadata of a backed up message
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="emailPath">The restore path of the message</param>
    /// <param name="minorMetadata">The metadata recorded for the message</param>
    /// <param name="folderRole">The role of the folder the message is in, if it has one</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The message, or <c>null</c> if the content is missing</returns>
    private async Task<MessageItem?> ReadMessageAsync(WriteState state, string emailPath, Dictionary<string, string?> minorMetadata, SpecialFolder? folderRole, CancellationToken cancel)
    {
        var contentPath = SystemIO.IO_OS.PathCombine(emailPath, "content.eml");
        var metadataPath = SystemIO.IO_OS.PathCombine(emailPath, "metadata.json");
        state.Consumed.Add(metadataPath);
        if (!_temporaryFiles.TryGetValue(contentPath, out var contentFile))
        {
            Log.WriteWarningMessage(LOGTAG, "PstRestoreMissingContent", null, $"Missing email content for {emailPath}, skipping.");
            return null;
        }

        state.Consumed.Add(contentPath);

        // The mailbox state is not part of the MIME content, so it is read from the metadata file,
        // with the metadata recorded on the entry as the fallback
        var mailbox = new PstItemMapper.MessageState(
            null,
            null,
            PstItemMapper.ParseTimestamp(minorMetadata.GetValueOrDefault("o365:ReceivedDateTime")),
            PstItemMapper.ParseTimestamp(minorMetadata.GetValueOrDefault("o365:SentDateTime")),
            minorMetadata.GetValueOrDefault("o365:InternetMessageId"),
            null,
            [],
            FollowUpFlag.None,
            null,
            null);

        if (_temporaryFiles.TryGetValue(metadataPath, out var metadataFile))
        {
            using var metadataStream = SystemIO.IO_OS.FileOpenRead(metadataFile);
            using var doc = await JsonDocument.ParseAsync(metadataStream, default, cancel).ConfigureAwait(false);
            var stored = PstItemMapper.ToMessageState(doc.RootElement);
            mailbox = stored with
            {
                ReceivedUtc = stored.ReceivedUtc ?? mailbox.ReceivedUtc,
                SentUtc = stored.SentUtc ?? mailbox.SentUtc,
                InternetMessageId = stored.InternetMessageId ?? mailbox.InternetMessageId
            };
        }

        // The large attachments are read from the staged file when the message is written, so the
        // file has to stay until the data file is complete, which it does
        var item = EmlMapper.ToMessageItemFromFile(contentFile, mailbox.ReceivedUtc, mailbox.SentUtc, mailbox.IsRead == false ? 0 : MSGFLAG_READ, EmlMapper.DefaultStreamThreshold);

        if (mailbox.Importance != null)
            item.Importance = mailbox.Importance.Value;
        if (mailbox.Categories.Count > 0)
        {
            item.Categories.Clear();
            item.Categories.AddRange(mailbox.Categories);
        }

        if (mailbox.ConversationIndex != null)
            item.ConversationIndex = mailbox.ConversationIndex;
        if (string.IsNullOrWhiteSpace(item.InternetMessageId) && !string.IsNullOrWhiteSpace(mailbox.InternetMessageId))
            item.InternetMessageId = mailbox.InternetMessageId;

        item.FollowUpFlag = mailbox.Flag;
        item.FlagCompleteTimeUtc = mailbox.FlagCompletedUtc;

        // An older backup does not record whether a message is a draft, and none records whether it
        // was sent by the owner, so the folder it is in decides
        item.IsDraft = mailbox.IsDraft ?? (item.IsDraft || folderRole == SpecialFolder.Drafts);
        item.IsFromMe = folderRole is SpecialFolder.SentItems or SpecialFolder.Outbox;

        return item;
    }

    /// <summary>
    /// Reads a staged JSON file
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="path">The restore path of the file</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The document, or <c>null</c> if the file is missing</returns>
    private async Task<JsonDocument?> ReadJsonAsync(WriteState state, string path, CancellationToken cancel)
    {
        if (!_temporaryFiles.TryGetValue(path, out var file))
        {
            Log.WriteWarningMessage(LOGTAG, "PstRestoreMissingContent", null, $"Missing content for {path}, skipping.");
            return null;
        }

        state.Consumed.Add(path);
        using var stream = SystemIO.IO_OS.FileOpenRead(file);
        return await JsonDocument.ParseAsync(stream, default, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the role of the folder at a path, which is the role of the folder itself or of the
    /// standard folder it is inside
    /// </summary>
    /// <param name="roles">The roles given out, by folder path</param>
    /// <param name="folderPath">The folder path</param>
    /// <returns>The role, or <c>null</c> if the folder has none</returns>
    private static SpecialFolder? GetRole(Dictionary<string, SpecialFolder> roles, string folderPath)
    {
        // The folder itself, or the nearest folder above it, that has a role
        var names = FolderPath.Split(folderPath);
        for (var length = names.Length; length > 0; length--)
            if (roles.TryGetValue(FolderPath.FromNames(names[..length]), out var role))
                return role;

        return null;
    }

    /// <summary>
    /// Builds the folder path in the data file for a restored folder or item, from the display
    /// names recorded on the folders above it
    /// </summary>
    /// <param name="path">The restore path of the folder or item</param>
    /// <param name="state">The write state</param>
    /// <param name="isItem">Whether the path is an item, so the path itself is not a folder level</param>
    /// <param name="folderType">The type of the entries that are folder levels; <see cref="SourceItemType.User"/> for none</param>
    /// <param name="folderClass">The container class of the folder</param>
    /// <param name="rootName">A folder all the folders are placed in, or <c>null</c> for the top level</param>
    /// <param name="fallbackName">The folder to use when there is no folder level above the item, or <c>null</c> for none</param>
    /// <returns>The folder path, built from the exact folder names</returns>
    private string GetFolderPath(string path, WriteState state, bool isItem, SourceItemType folderType, string folderClass, string? rootName, string? fallbackName)
    {
        var includeUserFolders = state.IncludeUserFolders;
        var folderNames = new List<string>();
        string? userName = null;
        var current = TrimSeparator(path);
        if (isItem)
            current = Path.GetDirectoryName(current);

        // Walk up to the restore target; levels that are not folders of the wanted kind, such as
        // the mailbox itself or a calendar group, do not show up in the data file
        while (!string.IsNullOrEmpty(current) && current.Length >= _pstPath.Length)
        {
            if (_metadata.TryGetValue(current, out var metadata) && Enum.TryParse<SourceItemType>(metadata.GetValueOrDefault("o365:Type"), out var type))
            {
                var name = metadata.GetValueOrDefault("o365:Name");
                name = ToFolderName(string.IsNullOrWhiteSpace(name) ? Path.GetFileName(current) : name);

                if (type == SourceItemType.User)
                    userName = name;
                else if (type == folderType)
                    folderNames.Add(name);
            }

            current = Path.GetDirectoryName(current);
        }

        if (folderNames.Count == 0 && fallbackName != null)
            folderNames.Add(fallbackName);

        if (rootName != null)
            folderNames.Add(rootName);

        if (includeUserFolders && userName != null)
            folderNames.Add(userName);

        folderNames.Reverse();
        return PlaceFolder(state, folderNames, folderClass);
    }

    /// <summary>
    /// Keeps the folders of different kinds apart. A mailbox can have a mail folder and a calendar
    /// of the same name, which would be one folder in the data file, holding both the mail and the
    /// events. The kind that comes second gets its kind added to the name.
    /// </summary>
    /// <param name="state">The write state</param>
    /// <param name="folderNames">The names of the folder levels, outermost first</param>
    /// <param name="folderClass">The container class of the folder</param>
    /// <returns>The folder path</returns>
    private static string PlaceFolder(WriteState state, List<string> folderNames, string folderClass)
    {
        // The level that separates the kinds: the top level, or the one below the user
        var level = state.IncludeUserFolders ? 1 : 0;
        if (folderNames.Count <= level)
            return FolderPath.FromNames(folderNames.ToArray());

        var names = folderNames.ToArray();
        var original = FolderPath.FromNames(names[..(level + 1)]);
        if (state.Renamed.TryGetValue((folderClass, original), out var renamed))
        {
            names[level] = renamed;
        }
        else if (state.FolderOwners.TryGetValue(original, out var owner) && owner != folderClass)
        {
            var kind = folderClass switch
            {
                CALENDAR_FOLDER_CLASS => "Calendar",
                CONTACT_FOLDER_CLASS => "Contacts",
                TASK_FOLDER_CLASS => "Tasks",
                _ => "Mail"
            };

            var counter = 1;
            do
            {
                names[level] = counter == 1 ? $"{folderNames[level]} ({kind})" : $"{folderNames[level]} ({kind} {counter})";
                counter++;
            } while (state.FolderOwners.ContainsKey(FolderPath.FromNames(names[..(level + 1)])));

            state.Renamed[(folderClass, original)] = names[level];
            state.FolderOwners[FolderPath.FromNames(names[..(level + 1)])] = folderClass;
        }
        else
        {
            state.FolderOwners[original] = folderClass;
        }

        return FolderPath.FromNames(names);
    }

    /// <summary>
    /// Gets the recorded metadata entries of a source item type
    /// </summary>
    /// <param name="type">The source item type</param>
    /// <returns>The entries, ordered by path</returns>
    private List<KeyValuePair<string, Dictionary<string, string?>>> GetMetadataByType(SourceItemType type)
        => _metadata
            .Where(kv => kv.Value.GetValueOrDefault("o365:Type") == type.ToString())
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Removes trailing directory separators from a path
    /// </summary>
    /// <param name="path">The path</param>
    /// <returns>The path without trailing separators</returns>
    private static string TrimSeparator(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>
    /// Makes a display name a folder name; the name is kept as it is, slashes included
    /// </summary>
    /// <param name="name">The display name</param>
    /// <returns>The folder name</returns>
    private static string ToFolderName(string name)
        => name.Trim();

    /// <summary>
    /// Replaces the extension of a path
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="oldExtension">The extension to replace</param>
    /// <param name="newExtension">The new extension</param>
    /// <returns>The path with the new extension, or the path as it is if it has another extension</returns>
    private static string ReplaceExtension(string path, string oldExtension, string newExtension)
        => path.EndsWith(oldExtension, StringComparison.OrdinalIgnoreCase)
            ? path[..^oldExtension.Length] + newExtension
            : path;

    /// <summary>
    /// Reads a string property of a JSON object
    /// </summary>
    /// <param name="element">The JSON object</param>
    /// <param name="name">The property name</param>
    /// <returns>The value, or <c>null</c> if it is missing or not a string</returns>
    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
