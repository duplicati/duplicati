// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net;
using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using Google;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;

namespace Duplicati.Proprietary.GoogleWorkspace;

partial class RestoreProvider
{
    private GmailRestoreHelper? _gmailRestoreHelper = null;
    internal GmailRestoreHelper GmailRestore => _gmailRestoreHelper ??= new GmailRestoreHelper(this);

    internal class GmailRestoreHelper(RestoreProvider Provider)
    {
        private string? _targetUserId = null;
        private string? _targetLabelId = null;
        private bool _hasLoadedTargetInfo = false;

        /// <summary>
        /// The labels that hide a message from its other labels
        /// </summary>
        private static readonly string[] HIDING_LABELS = ["TRASH", "SPAM"];

        /// <summary>
        /// The labels that Gmail only accepts when a message is created
        /// </summary>
        private static readonly string[] FIXED_LABELS = ["SENT", "DRAFT"];

        /// <summary>
        /// The ids of the labels that Gmail manages in the target mailbox, loaded when first needed
        /// </summary>
        private HashSet<string>? _systemLabelIds = null;

        /// <summary>
        /// The Message-Ids of the messages this restore has created. Another message with one of them
        /// is a different message from the backup, not a copy that was in the mailbox already.
        /// </summary>
        private readonly HashSet<string> _importedMessageIds = [];

        public async Task<(string? UserId, string? LabelId)> GetUserIdAndLabelTarget(CancellationToken cancel)
        {
            if (_hasLoadedTargetInfo)
            {
                if (string.IsNullOrWhiteSpace(_targetUserId) || string.IsNullOrWhiteSpace(_targetLabelId))
                    return (null, null);
                return (_targetUserId!, _targetLabelId!);
            }

            var target = Provider.RestoreTarget;
            if (target == null)
                throw new InvalidOperationException("Restore target is not set");

            if (target.Type == SourceItemType.User)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:Id");
                if (!string.IsNullOrWhiteSpace(_targetUserId))
                    _targetLabelId = await GetDefaultRestoreTargetLabel(_targetUserId, cancel);
            }
            else if (target.Type == SourceItemType.UserGmail)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:UserId");
                if (string.IsNullOrWhiteSpace(_targetUserId))
                    throw new InvalidOperationException("User ID is not set");
                _targetLabelId = await GetDefaultRestoreTargetLabel(_targetUserId, cancel);
            }
            else if (target.Type == SourceItemType.GmailLabel)
            {
                _targetUserId = target.Metadata.GetValueOrDefault("gsuite:UserId");
                _targetLabelId = target.Metadata.GetValueOrDefault("gsuite:Id");
            }
            else
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreGmailInvalidTargetType", null, $"Restore target type {target.Type} is not valid for restoring Gmail items.");
            }

            _hasLoadedTargetInfo = true;

            if (string.IsNullOrWhiteSpace(_targetUserId) || string.IsNullOrWhiteSpace(_targetLabelId))
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreGmailMissingIds", null, $"Missing target userId or labelId for restoring Gmail items.");
                return (null, null);
            }

            return (_targetUserId, _targetLabelId);
        }

        private async Task<string> GetDefaultRestoreTargetLabel(string userId, CancellationToken cancel)
        {
            const string RESTORED_LABEL_NAME = "Restored";

            var gmailService = Provider._apiHelper.GetGmailService(userId);

            // Check if label already exists
            var labelsResponse = await gmailService.Users.Labels.List(userId).ExecuteAsync(cancel);
            var existingLabel = labelsResponse.Labels?.FirstOrDefault(l =>
                l.Name?.Equals(RESTORED_LABEL_NAME, StringComparison.OrdinalIgnoreCase) == true);

            if (existingLabel != null)
                return existingLabel.Id;

            // Create new label
            var newLabel = new Label
            {
                Name = RESTORED_LABEL_NAME,
                LabelListVisibility = "labelShow",
                MessageListVisibility = "show"
            };

            var createdLabel = await gmailService.Users.Labels.Create(newLabel, userId).ExecuteAsync(cancel);
            return createdLabel.Id;
        }

        public async Task<string?> RestoreLabelFromMetadata(string userId, Dictionary<string, string?> metadata, CancellationToken cancel)
        {
            var labelName = metadata.GetValueOrDefault("gsuite:Name");
            if (string.IsNullOrWhiteSpace(labelName))
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreLabelMissingName", null, "Label name is missing in metadata, skipping.");
                return null;
            }

            var gmailService = Provider._apiHelper.GetGmailService(userId);

            // Check if label already exists
            var labelsResponse = await gmailService.Users.Labels.List(userId).ExecuteAsync(cancel);
            var existingLabel = labelsResponse.Labels?.FirstOrDefault(l =>
                l.Name?.Equals(labelName, StringComparison.OrdinalIgnoreCase) == true);

            if (existingLabel != null && Provider._ignoreExisting)
            {
                Log.WriteInformationMessage(LOGTAG, "RestoreLabelSkipExisting", $"Label {labelName} already exists, skipping.");
                return existingLabel.Id;
            }

            // Build label from metadata
            var label = new Label
            {
                Name = labelName,
                LabelListVisibility = metadata.GetValueOrDefault("gsuite:LabelListVisibility") ?? "labelShow",
                MessageListVisibility = metadata.GetValueOrDefault("gsuite:MessageListVisibility") ?? "show"
            };

            // Add color if present in metadata
            var colorBackground = metadata.GetValueOrDefault("gsuite:ColorBackground");
            var colorText = metadata.GetValueOrDefault("gsuite:ColorText");
            if (!string.IsNullOrEmpty(colorBackground) || !string.IsNullOrEmpty(colorText))
            {
                label.Color = new LabelColor
                {
                    BackgroundColor = colorBackground,
                    TextColor = colorText
                };
            }

            if (existingLabel != null)
            {
                // Update existing label
                var updatedLabel = await gmailService.Users.Labels.Update(label, userId, existingLabel.Id).ExecuteAsync(cancel);
                Log.WriteInformationMessage(LOGTAG, "RestoreLabelUpdated", $"Updated existing label: {labelName}");
                return updatedLabel.Id;
            }
            else
            {
                // Create new label
                var createdLabel = await gmailService.Users.Labels.Create(label, userId).ExecuteAsync(cancel);
                Log.WriteInformationMessage(LOGTAG, "RestoreLabelCreated", $"Created new label: {labelName}");
                return createdLabel.Id;
            }
        }

        /// <summary>
        /// Finds a message by its Message-Id
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="messageId">The value of the Message-Id header</param>
        /// <param name="includeHidden">Whether to look in the trash and in spam too</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The message without its content, or <c>null</c> if it is not in the mailbox</returns>
        private async Task<Message?> FindMessage(string userId, string messageId, bool includeHidden, CancellationToken cancel)
        {
            var gmailService = Provider._apiHelper.GetGmailService(userId);
            var searchRequest = gmailService.Users.Messages.List(userId);
            searchRequest.Q = $"rfc822msgid:{messageId}";
            searchRequest.IncludeSpamTrash = includeHidden;
            var searchResponse = await searchRequest.ExecuteAsync(cancel);

            foreach (var candidate in searchResponse.Messages ?? [])
            {
                var getRequest = gmailService.Users.Messages.Get(userId, candidate.Id);
                getRequest.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Metadata;
                var message = await getRequest.ExecuteAsync(cancel);
                if (message.Payload?.Headers?.Any(h => string.Equals(h.Name, "Message-Id", StringComparison.OrdinalIgnoreCase) && h.Value == messageId) == true)
                    return message;
            }

            return null;
        }

        /// <summary>
        /// Gets the ids of the labels that Gmail manages in the target mailbox, such as the inbox and the unread state
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The ids of the system labels</returns>
        private async Task<HashSet<string>> GetSystemLabelIds(string userId, CancellationToken cancel)
        {
            if (_systemLabelIds != null)
                return _systemLabelIds;

            var response = await Provider._apiHelper.GetGmailService(userId).Users.Labels.List(userId).ExecuteAsync(cancel);
            return _systemLabelIds = (response.Labels ?? [])
                .Where(x => string.Equals(x.Type, "system", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(x.Id))
                .Select(x => x.Id)
                .ToHashSet();
        }

        /// <summary>
        /// Adds labels to a message
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="id">The id of the message</param>
        /// <param name="labelIds">The ids of the labels to add</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns><c>true</c> if the labels were added, <c>false</c> if Gmail refused the request</returns>
        private async Task<bool> TryAddLabels(string userId, string id, IList<string> labelIds, CancellationToken cancel)
        {
            try
            {
                await Provider._apiHelper.GetGmailService(userId).Users.Messages.Modify(new ModifyMessageRequest { AddLabelIds = labelIds }, userId, id).ExecuteAsync(cancel);
                return true;
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.BadRequest)
            {
                return false;
            }
        }

        /// <summary>
        /// Adds labels to a message, and leaves out the ones that Gmail refuses
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="id">The id of the message</param>
        /// <param name="labelIds">The ids of the labels to add</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>A task that completes when the labels are added</returns>
        private async Task AddLabels(string userId, string id, IList<string> labelIds, CancellationToken cancel)
        {
            if (labelIds.Count == 0 || await TryAddLabels(userId, id, labelIds, cancel))
                return;

            // Gmail does not say which label it refuses, so each one is tried on its own
            foreach (var labelId in labelIds)
                if (labelIds.Count == 1 || !await TryAddLabels(userId, id, [labelId], cancel))
                    Log.WriteWarningMessage(LOGTAG, "RestoreMessageLabelRefused", null, $"Gmail does not accept the label {labelId} for message {id}, the message is restored without it.");
        }

        /// <summary>
        /// Creates a message with labels. If Gmail refuses some of the labels, the message is created without them.
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="raw">The content of the message, base64url encoded</param>
        /// <param name="labelIds">The ids of the labels</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>The message as Gmail reports it</returns>
        private async Task<Message> ImportMessage(string userId, string raw, IList<string> labelIds, CancellationToken cancel)
        {
            var gmailService = Provider._apiHelper.GetGmailService(userId);
            try
            {
                return await gmailService.Users.Messages.Import(new Message { Raw = raw, LabelIds = labelIds }, userId).ExecuteAsync(cancel);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.BadRequest && labelIds.Count > 1)
            {
                // Gmail does not say which label it refuses. The message is created with the first label
                // that is accepted, starting with the ones that can only be set then, and gets the others after that.
                var ordered = labelIds.OrderBy(x => FIXED_LABELS.Contains(x) ? 0 : 1).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    Message created;
                    try
                    {
                        created = await gmailService.Users.Messages.Import(new Message { Raw = raw, LabelIds = [ordered[i]] }, userId).ExecuteAsync(cancel);
                    }
                    catch (GoogleApiException inner) when (inner.HttpStatusCode == HttpStatusCode.BadRequest)
                    {
                        continue;
                    }

                    foreach (var refused in ordered.Take(i))
                        Log.WriteWarningMessage(LOGTAG, "RestoreMessageLabelRefused", null, $"Gmail does not accept the label {refused} for message {created.Id}, the message is restored without it.");

                    await AddLabels(userId, created.Id, ordered.Skip(i + 1).ToList(), cancel);
                    return created;
                }

                // No label made a difference, so the labels are not what Gmail refuses
                throw;
            }
        }

        /// <summary>
        /// Restores a message with its labels. If the message was in the mailbox before the restore,
        /// only the labels of the user that it does not have are added to it.
        /// </summary>
        /// <param name="userId">The user the mailbox belongs to</param>
        /// <param name="labelIds">The ids of the labels</param>
        /// <param name="messageStream">The content of the message</param>
        /// <param name="messageId">The value of the Message-Id header</param>
        /// <param name="cancel">The cancellation token</param>
        /// <returns>A task that completes when the message is restored</returns>
        public async Task RestoreMessage(string userId, IReadOnlyCollection<string> labelIds, Stream messageStream, string? messageId, CancellationToken cancel)
        {
            var gmailService = Provider._apiHelper.GetGmailService(userId);

            // With one of the hiding labels the only copy would be missing from the other labels
            var visibleLabelIds = labelIds.Except(HIDING_LABELS).ToList();

            // A copy in the trash does not stand in for a message that is restored to another label,
            // and a message that this restore created is not a copy of the next one with the same Message-Id
            if (!Provider._ignoreExisting && !string.IsNullOrWhiteSpace(messageId) && !_importedMessageIds.Contains(messageId)
                && await FindMessage(userId, messageId, visibleLabelIds.Count == 0, cancel) is { } existing)
            {
                Log.WriteInformationMessage(LOGTAG, "RestoreMessageSkipDuplicate", $"Message with Message-Id {messageId} already exists, skipping.");

                // The system labels hold the state of the message, such as unread and in the inbox.
                // That state is newer in the mailbox than in the backup, so only the labels of the user are added.
                var systemLabelIds = await GetSystemLabelIds(userId, cancel);
                var missingLabelIds = labelIds.Except(existing.LabelIds ?? []).Except(systemLabelIds).Except(HIDING_LABELS).Except(FIXED_LABELS).ToList();
                await AddLabels(userId, existing.Id, missingLabelIds, cancel);
                return;
            }

            // Read the EML content and base64url encode it
            using var memoryStream = new MemoryStream();
            await messageStream.CopyToAsync(memoryStream, cancel);
            var rawBytes = memoryStream.ToArray();
            var base64UrlRaw = ToBase64Url(rawBytes);

            // Import the message
            var importLabelIds = visibleLabelIds.Count > 0 ? visibleLabelIds : labelIds.ToList();
            var imported = await ImportMessage(userId, base64UrlRaw, importLabelIds, cancel);
            if (!string.IsNullOrWhiteSpace(messageId))
                _importedMessageIds.Add(messageId);

            // Gmail can answer with a copy that was already in the trash or in spam instead of creating
            // a message. That copy is taken out of there, or the message would not be under its labels.
            var hidingLabelIds = (imported.LabelIds ?? []).Intersect(HIDING_LABELS).Except(importLabelIds).ToList();
            if (hidingLabelIds.Count > 0 && !string.IsNullOrEmpty(imported.Id))
            {
                await gmailService.Users.Messages.Modify(new ModifyMessageRequest { RemoveLabelIds = hidingLabelIds }, userId, imported.Id).ExecuteAsync(cancel);
                await AddLabels(userId, imported.Id, importLabelIds.Except(imported.LabelIds ?? []).Except(FIXED_LABELS).ToList(), cancel);
            }
        }

        private static string ToBase64Url(byte[] bytes)
        {
            var base64 = Convert.ToBase64String(bytes);
            return base64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        public async Task RestoreSettings(string userId, Stream settingsStream, CancellationToken cancel)
        {
            var settings = await JsonSerializer.DeserializeAsync<ImapSettings>(settingsStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            if (settings == null) return;

            var gmailService = Provider._apiHelper.GetGmailService(userId);
            await gmailService.Users.Settings.UpdateImap(settings, userId).ExecuteAsync(cancel);
        }

        public async Task RestoreFilter(string userId, Stream filterStream, CancellationToken cancel)
        {
            var filter = await JsonSerializer.DeserializeAsync<Filter>(filterStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            if (filter == null) return;

            var gmailService = Provider._apiHelper.GetGmailService(userId);
            await gmailService.Users.Settings.Filters.Create(filter, userId).ExecuteAsync(cancel);
        }

        public async Task RestoreForwarding(string userId, Stream forwardingStream, CancellationToken cancel)
        {
            var forwarding = await JsonSerializer.DeserializeAsync<AutoForwarding>(forwardingStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            if (forwarding == null) return;

            var gmailService = Provider._apiHelper.GetGmailService(userId);
            await gmailService.Users.Settings.UpdateAutoForwarding(forwarding, userId).ExecuteAsync(cancel);
        }

        public async Task RestoreVacation(string userId, Stream vacationStream, CancellationToken cancel)
        {
            var vacation = await JsonSerializer.DeserializeAsync<VacationSettings>(vacationStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            if (vacation == null) return;

            var gmailService = Provider._apiHelper.GetGmailService(userId);
            await gmailService.Users.Settings.UpdateVacation(vacation, userId).ExecuteAsync(cancel);
        }

        public async Task RestoreSignature(string userId, string sendAsEmail, Stream signatureStream, CancellationToken cancel)
        {
            var sendAs = await JsonSerializer.DeserializeAsync<SendAs>(signatureStream, GoogleApiJsonDeserializer.Options, cancellationToken: cancel);
            if (sendAs == null) return;

            var gmailService = Provider._apiHelper.GetGmailService(userId);
            await gmailService.Users.Settings.SendAs.Update(sendAs, userId, sendAsEmail).ExecuteAsync(cancel);
        }
    }

    private async Task RestoreGmailLabels(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var labels = GetMetadataByType(SourceItemType.GmailLabel);
        if (labels.Count == 0)
            return;

        (var userId, var defaultLabelId) = await GmailRestore.GetUserIdAndLabelTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId))
            return;

        foreach (var label in labels)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = label.Key;
                var metadata = label.Value;

                // Restore label using metadata (no content entry needed for labels)
                var newLabelId = await GmailRestore.RestoreLabelFromMetadata(userId, metadata, cancel);
                if (newLabelId != null)
                {
                    _restoredLabelMap[originalPath] = newLabelId;
                }

                _metadata.TryRemove(originalPath, out _);
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreGmailLabelsFailed", ex, $"Failed to restore label {label.Key}");
            }
        }
    }

    private async Task RestoreGmailMessages(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var messages = GetMetadataByType(SourceItemType.GmailMessage);
        if (messages.Count == 0)
            return;

        (var userId, var defaultLabelId) = await GmailRestore.GetUserIdAndLabelTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(defaultLabelId))
            return;

        // A backup has a message once for each of its labels, with the same id
        foreach (var copies in messages.GroupBy(x => (x.Value.GetValueOrDefault("gsuite:Id") ?? x.Key, x.Value.GetValueOrDefault("gsuite:Message-Id"))))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var labelIds = new HashSet<string>();
                var restoredPaths = new List<string>();
                foreach (var originalPath in copies.Select(x => x.Key))
                {
                    // Find the .eml file in the message folder
                    if (!_temporaryFiles.ContainsKey(originalPath))
                    {
                        Log.WriteWarningMessage(LOGTAG, "RestoreGmailMessagesMissingContent", null, $"Missing .eml file for message {originalPath}, skipping.");
                        continue;
                    }

                    // Determine target label
                    var parentPath = Util.AppendDirSeparator(Path.GetDirectoryName(originalPath.TrimEnd(Path.DirectorySeparatorChar)) ?? "");
                    labelIds.Add(_restoredLabelMap.GetValueOrDefault(parentPath, defaultLabelId));
                    restoredPaths.Add(originalPath);
                }

                if (restoredPaths.Count == 0)
                    continue;

                // The Message-Id is used for duplicate detection
                using (var contentStream = SystemIO.IO_OS.FileOpenRead(_temporaryFiles[restoredPaths[0]]))
                {
                    await GmailRestore.RestoreMessage(userId, labelIds, contentStream, copies.Key.Item2, cancel);
                }

                foreach (var originalPath in restoredPaths)
                {
                    _metadata.TryRemove(originalPath, out _);
                    _temporaryFiles.TryRemove(originalPath, out var emlFile);
                    emlFile?.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreGmailMessagesFailed", ex, $"Failed to restore message {copies.First().Key}");
            }
        }
    }

    private async Task RestoreGmailSettings(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var settings = GetMetadataByType(SourceItemType.GmailSettings);
        if (settings.Count == 0)
            return;

        (var userId, _) = await GmailRestore.GetUserIdAndLabelTarget(cancel);
        if (string.IsNullOrWhiteSpace(userId))
            return;

        foreach (var setting in settings)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var originalPath = setting.Key;
                var contentEntry = _temporaryFiles.GetValueOrDefault(originalPath);

                if (contentEntry == null)
                {
                    Log.WriteWarningMessage(LOGTAG, "RestoreGmailSettingsMissingContent", null, $"Missing content for setting {originalPath}, skipping.");
                    continue;
                }

                var settingType = setting.Value.GetValueOrDefault("gsuite:SettingType");

                using (var contentStream = SystemIO.IO_OS.FileOpenRead(contentEntry))
                {
                    switch (settingType)
                    {
                        case "ImapSettings":
                            await GmailRestore.RestoreSettings(userId, contentStream, cancel);
                            break;
                        case "Filter":
                            await GmailRestore.RestoreFilter(userId, contentStream, cancel);
                            break;
                        case "AutoForwarding":
                            await GmailRestore.RestoreForwarding(userId, contentStream, cancel);
                            break;
                        case "VacationSettings":
                            await GmailRestore.RestoreVacation(userId, contentStream, cancel);
                            break;
                        case "SendAs":
                            var sendAsEmail = setting.Value.GetValueOrDefault("gsuite:SendAsEmail") ?? userId;
                            await GmailRestore.RestoreSignature(userId, sendAsEmail, contentStream, cancel);
                            break;
                        default:
                            Log.WriteWarningMessage(LOGTAG, "RestoreGmailSettingsUnknownType", null, $"Unknown setting type {settingType} for {originalPath}, skipping.");
                            break;
                    }
                }

                _metadata.TryRemove(originalPath, out _);
                _temporaryFiles.TryRemove(originalPath, out var contentFile);
                contentFile?.Dispose();
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreGmailSettingsFailed", ex, $"Failed to restore setting {setting.Key}");
            }
        }
    }
}
