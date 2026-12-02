// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MimeKit;

namespace Duplicati.Proprietary.Office365;

partial class RestoreProvider
{
    internal EmailApiImpl EmailApi => new EmailApiImpl(_apiHelper);

    internal class EmailApiImpl(APIHelper provider)
    {
        /// <summary>
        /// Limit for ensuring we stay under the 4MB limit for simple email restore.
        /// </summary>
        private const long MAX_SIZE_FOR_SIMPLE_EMAIL_RESTORE = (long)((4 * 1024 * 1024) * (1 - 0.33)) - 1024; // 4MB - 33% base64 overhead - 1KB margin

        /// <summary>
        /// The MAPI message flags. Graph creates every message as a draft unless these are given,
        /// and it only accepts them when the message is created.
        /// </summary>
        private const string MESSAGE_FLAGS_PROPERTY = "Integer 0x0E07";

        /// <summary>
        /// The message flags of a message that is read and is not a draft. The read state is
        /// corrected afterwards, as it can be changed on any message.
        /// </summary>
        private const string MESSAGE_FLAGS_NOT_DRAFT = "1";

        /// <summary>
        /// The MAPI property with the time the message was delivered
        /// </summary>
        private const string DELIVERY_TIME_PROPERTY = "SystemTime 0x0E06";

        /// <summary>
        /// The MAPI property with the time the message was sent
        /// </summary>
        private const string SUBMIT_TIME_PROPERTY = "SystemTime 0x0039";

        /// <summary>
        /// Restores a message into a mail folder.
        /// </summary>
        /// <remarks>
        /// Graph has two ways to create a message. Uploading the MIME keeps all of the message,
        /// but always gives a draft, and the draft flag cannot be cleared afterwards. Creating
        /// the message from its parts allows it to be created as a message that is not a draft,
        /// but only keeps what Graph has properties for. A message that was not a draft is
        /// therefore created from its parts, unless it has content only the MIME can carry.
        /// </remarks>
        /// <param name="userId">The user that owns the mailbox</param>
        /// <param name="targetFolderId">The folder to restore the message into</param>
        /// <param name="contentStream">The MIME content of the message</param>
        /// <param name="metadataStream">The mailbox state stored with the message</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The id of the restored message</returns>
        public async Task<string> RestoreEmailToFolderAsync(
            string userId,
            string targetFolderId,
            Stream contentStream,
            Stream metadataStream,
            CancellationToken ct)
        {
            long length = 0;
            try { length = contentStream.Length; } catch { }

            var metadata = await ReadMetadataAsync(metadataStream, ct).ConfigureAwait(false);

            if (contentStream.CanSeek) contentStream.Position = 0;
            var message = await MimeMessage.LoadAsync(contentStream, ct).ConfigureAwait(false);

            var asDraft = WasDraft(metadata);
            var small = length <= MAX_SIZE_FOR_SIMPLE_EMAIL_RESTORE;

            string restoredId;
            if (small && (asDraft || NeedsMime(message)))
                restoredId = await RestoreEmailFromMimeAsync(userId, targetFolderId, contentStream, ct).ConfigureAwait(false);
            else
                restoredId = await RestoreEmailFromPartsAsync(userId, targetFolderId, message, metadata, asDraft, small, ct).ConfigureAwait(false);

            if (metadataStream != null)
                await PatchRestoredEmailMetadataAsync(userId, restoredId, metadataStream, ct).ConfigureAwait(false);

            return restoredId;
        }

        /// <summary>
        /// Reads the mailbox state stored with a message
        /// </summary>
        /// <param name="metadataStream">The stored state, if any</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The state, which is empty if there is none</returns>
        private static async Task<GraphEmailMessageMetadata> ReadMetadataAsync(Stream? metadataStream, CancellationToken ct)
        {
            if (metadataStream == null)
                return new GraphEmailMessageMetadata();

            if (metadataStream.CanSeek) metadataStream.Position = 0;
            return await JsonSerializer.DeserializeAsync<GraphEmailMessageMetadata>(metadataStream, APIHelper.GraphJsonOptions, ct).ConfigureAwait(false)
                ?? new GraphEmailMessageMetadata();
        }

        /// <summary>
        /// Whether a message was a draft when it was backed up
        /// </summary>
        /// <param name="metadata">The mailbox state stored with the message</param>
        /// <returns><c>true</c> if the message was a draft</returns>
        internal static bool WasDraft(GraphEmailMessageMetadata metadata)
            // Older backups do not have the flag. A message that was sent or received has a sender, and a draft seldom has one
            => metadata.IsDraft ?? (metadata.From?.EmailAddress == null && metadata.Sender?.EmailAddress == null);

        /// <summary>
        /// Whether a message has content that is lost unless its MIME is uploaded: a signature,
        /// encryption or a meeting request
        /// </summary>
        /// <param name="message">The message</param>
        /// <returns><c>true</c> if the message needs its MIME</returns>
        internal static bool NeedsMime(MimeMessage message)
        {
            var body = message.Body?.ContentType;
            if (body != null && (body.IsMimeType("multipart", "signed") || body.IsMimeType("multipart", "encrypted")))
                return true;

            return message.BodyParts.Any(p =>
                p.ContentType.IsMimeType("application", "pkcs7-mime")
                || p.ContentType.IsMimeType("application", "x-pkcs7-mime")
                || p.ContentType.IsMimeType("text", "calendar"));
        }

        /// <summary>
        /// Restores a message by uploading its MIME, which gives a draft, and moving it to the folder
        /// </summary>
        /// <param name="userId">The user that owns the mailbox</param>
        /// <param name="targetFolderId">The folder to restore the message into</param>
        /// <param name="contentStream">The MIME content of the message</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The id of the restored message</returns>
        private async Task<string> RestoreEmailFromMimeAsync(
            string userId,
            string targetFolderId,
            Stream contentStream,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = System.Uri.EscapeDataString(userId);

            // 1) Create draft message via MIME (always goes to Drafts by default)
            // POST /users/{id}/messages (MIME = base64 in text/plain body)
            var createUrl = $"{baseUrl}/v1.0/users/{user}/messages";

            using var base64TempFile = new Library.Utility.TempFile();

            // Produce base64(MIME) as a stream without holding it in memory.
            // We write once to disk so retries can reopen a fresh stream.
            if (contentStream.CanSeek) contentStream.Position = 0;

            await using (var outFs = new FileStream(base64TempFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            await using (var crypto = new System.Security.Cryptography.CryptoStream(
                outFs,
                new System.Security.Cryptography.ToBase64Transform(),
                System.Security.Cryptography.CryptoStreamMode.Write))
            {
                await contentStream.CopyToAsync(crypto, ct).ConfigureAwait(false);
                crypto.FlushFinalBlock();
                await outFs.FlushAsync(ct).ConfigureAwait(false);
            }

            async Task<HttpRequestMessage> createRequestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, createUrl);
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);

                req.Content = new StreamContent(new FileStream(base64TempFile, FileMode.Open, FileAccess.Read, FileShare.Read));
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                return req;
            }

            using var createResp = await provider.SendWithRetryShortAsync(
                createRequestFactory,
                ct).ConfigureAwait(false);

            await APIHelper.EnsureOfficeApiSuccessAsync(createResp, ct).ConfigureAwait(false);

            var createdId = await ReadIdAsync(createResp, ct).ConfigureAwait(false);

            // 2) Move to target folder (move returns a NEW message id)
            return await MoveMessageAsync(userId, createdId, targetFolderId, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Moves a message to a folder
        /// </summary>
        /// <param name="userId">The user that owns the mailbox</param>
        /// <param name="messageId">The message to move</param>
        /// <param name="targetFolderId">The folder to move it to</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The id the message has in the folder</returns>
        private async Task<string> MoveMessageAsync(string userId, string messageId, string targetFolderId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userId);

            // POST /users/{id}/messages/{id}/move
            var moveUrl = $"{baseUrl}/v1.0/users/{user}/messages/{Uri.EscapeDataString(messageId)}/move";

            async Task<HttpRequestMessage> moveRequestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, moveUrl);
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);

                var moveBody = JsonSerializer.SerializeToUtf8Bytes(new GraphMoveRequest { DestinationId = targetFolderId });
                req.Content = new ByteArrayContent(moveBody);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return req;
            }

            using var moveResp = await provider.SendWithRetryShortAsync(
                moveRequestFactory,
                ct).ConfigureAwait(false);

            await APIHelper.EnsureOfficeApiSuccessAsync(moveResp, ct).ConfigureAwait(false);

            return await ReadIdAsync(moveResp, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Restores a message by creating it from its parts
        /// </summary>
        /// <param name="userId">The user that owns the mailbox</param>
        /// <param name="targetFolderId">The folder to restore the message into</param>
        /// <param name="message">The parsed message</param>
        /// <param name="metadata">The mailbox state stored with the message</param>
        /// <param name="asDraft">Whether the message is restored as a draft</param>
        /// <param name="attachmentsInRequest">Whether the attachments are small enough to be sent with the message</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The id of the restored message</returns>
        private async Task<string> RestoreEmailFromPartsAsync(
            string userId,
            string targetFolderId,
            MimeMessage message,
            GraphEmailMessageMetadata metadata,
            bool asDraft,
            bool attachmentsInRequest,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userId);

            var request = new GraphCreateMessageRequest
            {
                Subject = message.Subject,
                Body = new GraphBody
                {
                    ContentType = message.HtmlBody != null ? "html" : "text",
                    Content = message.HtmlBody ?? message.TextBody ?? ""
                },
                From = ConvertToGraphRecipient(message.From),
                Sender = ConvertToGraphRecipient(message.Sender),
                ToRecipients = ConvertToGraphRecipients(message.To),
                CcRecipients = ConvertToGraphRecipients(message.Cc),
                BccRecipients = ConvertToGraphRecipients(message.Bcc)
            };

            var attachments = PartsToAttach(message);

            if (asDraft)
            {
                // A draft is created in the drafts folder, as before, and moved
                var created = await CreateMessageAsync($"{baseUrl}/v1.0/users/{user}/messages", request, ct).ConfigureAwait(false);
                foreach (var attachment in attachments)
                    await UploadAttachmentAsync(userId, created.Id, attachment, ct).ConfigureAwait(false);

                return await MoveMessageAsync(userId, created.Id, targetFolderId, ct).ConfigureAwait(false);
            }

            // The message identity and the reply addresses can only be set before the message stops being a draft
            request.ReplyTo = ConvertToGraphRecipients(message.ReplyTo);
            request.InternetMessageId = !string.IsNullOrWhiteSpace(metadata.InternetMessageId)
                ? metadata.InternetMessageId
                : string.IsNullOrWhiteSpace(message.MessageId) ? null : $"<{message.MessageId}>";

            request.SingleValueExtendedProperties = [new GraphSingleValueExtendedProperty { Id = MESSAGE_FLAGS_PROPERTY, Value = MESSAGE_FLAGS_NOT_DRAFT }];

            // Without these, the message shows the time of the restore
            var headerDate = message.Date == default ? (DateTimeOffset?)null : message.Date;
            if ((metadata.ReceivedDateTime ?? headerDate) is DateTimeOffset received)
                request.SingleValueExtendedProperties.Add(new GraphSingleValueExtendedProperty { Id = DELIVERY_TIME_PROPERTY, Value = FormatTime(received) });
            if ((metadata.SentDateTime ?? headerDate) is DateTimeOffset sent)
                request.SingleValueExtendedProperties.Add(new GraphSingleValueExtendedProperty { Id = SUBMIT_TIME_PROPERTY, Value = FormatTime(sent) });

            if (attachmentsInRequest)
            {
                // Sent with the message, so nothing has to be changed on it once it is no longer a draft
                var inRequest = new List<GraphCreateAttachmentRequest>();
                foreach (var attachment in attachments)
                    if (await CreateAttachmentRequestAsync(attachment, ct).ConfigureAwait(false) is { } attachmentRequest)
                        inRequest.Add(attachmentRequest);

                if (inRequest.Count > 0)
                    request.Attachments = inRequest;
            }

            // Created directly in the folder: POST /users/{id}/mailFolders/{id}/messages
            var createUrl = $"{baseUrl}/v1.0/users/{user}/mailFolders/{Uri.EscapeDataString(targetFolderId)}/messages";
            var restored = await CreateMessageAsync(createUrl, request, ct).ConfigureAwait(false);

            if (!attachmentsInRequest)
                foreach (var attachment in attachments)
                    await UploadAttachmentAsync(userId, restored.Id, attachment, ct).ConfigureAwait(false);

            return restored.Id;
        }

        /// <summary>
        /// Formats a time as the value of a MAPI time property
        /// </summary>
        /// <param name="time">The time</param>
        /// <returns>The formatted time</returns>
        private static string FormatTime(DateTimeOffset time)
            => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// The parts of a message that are restored as attachments: the attached files and
        /// messages, and the images the body refers to
        /// </summary>
        /// <param name="message">The message</param>
        /// <returns>The parts</returns>
        internal static List<MimeEntity> PartsToAttach(MimeMessage message)
        {
            var parts = message.Attachments.ToList();
            foreach (var part in message.BodyParts.OfType<MimePart>())
                if (!part.IsAttachment && part is not TextPart && !string.IsNullOrEmpty(part.ContentId) && !parts.Contains(part))
                    parts.Add(part);

            return parts;
        }

        private async Task<GraphCreatedMessage> CreateMessageAsync(string url, GraphCreateMessageRequest message, CancellationToken ct)
        {
            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Content = JsonContent.Create(message, options: APIHelper.IgnoreNullJsonOptions);
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);

            using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<GraphCreatedMessage>(s, cancellationToken: ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Failed to create draft message");
        }

        private async Task UploadAttachmentAsync(string userId, string messageId, MimeEntity attachment, CancellationToken ct)
        {
            if (attachment is MessagePart msgPart && msgPart.Message != null)
            {
                // Handle attached message as .eml file
                using var ms = new MemoryStream();
                await msgPart.Message.WriteToAsync(ms, ct);
                ms.Position = 0;

                // Create a fake MimePart for upload logic
                var fakePart = new MimePart("message", "rfc822")
                {
                    Content = new MimeContent(ms),
                    FileName = (msgPart.Message.Subject ?? "attached") + ".eml"
                };

                await UploadAttachmentAsync(userId, messageId, fakePart, ct);
                return;
            }

            if (attachment is not MimePart part || part.Content == null) return;

            // Check size
            long size = 0;
            using (var measure = new MemoryStream())
            {
                await part.Content.DecodeToAsync(measure, ct);
                size = measure.Length;
            }

            if (size < 3 * 1024 * 1024)
            {
                // Small attachment: POST /users/{id}/messages/{id}/attachments
                await UploadSmallAttachmentAsync(userId, messageId, part, size, ct);
            }
            else
            {
                // Large attachment: createUploadSession
                await UploadLargeAttachmentAsync(userId, messageId, part, size, ct);
            }
        }

        private async Task UploadSmallAttachmentAsync(string userId, string messageId, MimePart part, long size, CancellationToken ct)
        {
            if (part.Content == null) return;

            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userId);
            var msg = Uri.EscapeDataString(messageId);
            var url = $"{baseUrl}/v1.0/users/{user}/messages/{msg}/attachments";

            var attach = await CreateAttachmentRequestAsync(part, ct).ConfigureAwait(false);
            if (attach == null) return;

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Content = JsonContent.Create(attach, options: APIHelper.IgnoreNullJsonOptions);
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates the request for attaching a part of a message as a file. An attached message
        /// is attached as an .eml file.
        /// </summary>
        /// <param name="attachment">The part to attach</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The request, or <c>null</c> if the part has no content</returns>
        private static async Task<GraphCreateAttachmentRequest?> CreateAttachmentRequestAsync(MimeEntity attachment, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            string name;
            string? contentId = null;
            var contentType = attachment.ContentType.MimeType;

            if (attachment is MessagePart msgPart && msgPart.Message != null)
            {
                await msgPart.Message.WriteToAsync(ms, ct).ConfigureAwait(false);
                name = (msgPart.Message.Subject ?? "attached") + ".eml";
            }
            else if (attachment is MimePart part && part.Content != null)
            {
                await part.Content.DecodeToAsync(ms, ct).ConfigureAwait(false);
                name = part.FileName ?? "attachment";
                contentId = part.ContentId;
            }
            else
            {
                return null;
            }

            return new GraphCreateAttachmentRequest
            {
                ODataType = "#microsoft.graph.fileAttachment",
                Name = name,
                ContentType = contentType,
                Size = (int)ms.Length,
                IsInline = !string.IsNullOrEmpty(contentId),
                ContentId = contentId,
                ContentBytes = Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length)
            };
        }

        private async Task UploadLargeAttachmentAsync(string userId, string messageId, MimePart part, long size, CancellationToken ct)
        {
            if (part.Content == null) return;

            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userId);
            var msg = Uri.EscapeDataString(messageId);
            var url = $"{baseUrl}/v1.0/users/{user}/messages/{msg}/attachments/createUploadSession";

            var attachmentItem = new GraphAttachmentItem
            {
                AttachmentType = "file",
                Name = part.FileName ?? "attachment",
                Size = size
            };

            var body = new { AttachmentItem = attachmentItem };

            async Task<HttpRequestMessage> sessionRequestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Content = JsonContent.Create(body);
                return req;
            }

            using var sessionResp = await provider.SendWithRetryShortAsync(sessionRequestFactory, ct).ConfigureAwait(false);
            await APIHelper.EnsureOfficeApiSuccessAsync(sessionResp, ct).ConfigureAwait(false);

            using var sessionStream = await sessionResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var session = await JsonSerializer.DeserializeAsync<GraphUploadSession>(sessionStream, cancellationToken: ct).ConfigureAwait(false);

            if (session?.UploadUrl == null) throw new InvalidOperationException("Failed to create upload session");

            // Upload chunks
            using var contentStream = new MemoryStream();
            await part.Content.DecodeToAsync(contentStream, ct);
            contentStream.Position = 0;

            await provider.UploadFileToSessionAsync(session.UploadUrl, contentStream, ct);
        }

        private GraphRecipient? ConvertToGraphRecipient(InternetAddressList? addresses)
        {
            var addr = addresses?.Mailboxes.FirstOrDefault();
            if (addr == null) return null;
            return new GraphRecipient
            {
                EmailAddress = new GraphEmailAddress { Name = addr.Name, Address = addr.Address }
            };
        }

        private GraphRecipient? ConvertToGraphRecipient(InternetAddress? address)
        {
            if (address is MailboxAddress mailbox)
            {
                return new GraphRecipient
                {
                    EmailAddress = new GraphEmailAddress { Name = mailbox.Name, Address = mailbox.Address }
                };
            }
            return null;
        }

        private List<GraphRecipient>? ConvertToGraphRecipients(InternetAddressList? addresses)
        {
            if (addresses == null || addresses.Count == 0) return null;
            return addresses.Mailboxes.Select(addr => new GraphRecipient
            {
                EmailAddress = new GraphEmailAddress { Name = addr.Name, Address = addr.Address }
            }).ToList();
        }

        private static async Task<string> ReadIdAsync(HttpResponseMessage resp, CancellationToken ct)
        {
            await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var created = await JsonSerializer.DeserializeAsync<GraphCreatedMessage>(s, cancellationToken: ct)
                .ConfigureAwait(false);

            if (created?.Id is null || created.Id.Length == 0)
                throw new InvalidOperationException("Graph did not return an id in the response body.");

            return created.Id;
        }

        public async Task PatchRestoredEmailMetadataAsync(
            string userIdOrUpn,
            string restoredMessageId,
            Stream metadataStream, // seekable
            CancellationToken cancellationToken)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var msg = Uri.EscapeDataString(restoredMessageId);

            var url = $"{baseUrl}/v1.0/users/{user}/messages/{msg}";

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };

            // Deserialize from the seekable stream (no buffering)
            if (metadataStream.CanSeek) metadataStream.Position = 0;
            var metadata = await JsonSerializer.DeserializeAsync<GraphEmailMessageMetadata>(
                metadataStream, jsonOptions, cancellationToken).ConfigureAwait(false)
                ?? new GraphEmailMessageMetadata();

            var patch = new GraphEmailMessagePatch
            {
                IsRead = metadata.IsRead,
                Importance = metadata.Importance,
                Categories = metadata.Categories,
                Flag = metadata.Flag
            };

            // Write PATCH payload to a temp file so retries can reopen a fresh stream
            using var tempFile = new Library.Utility.TempFile();
            await using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                await JsonSerializer.SerializeAsync(fs, patch, jsonOptions, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            async Task<HttpRequestMessage> requestFactory(CancellationToken ct)
            {
                var req = new HttpRequestMessage(HttpMethod.Patch, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, ct).ConfigureAwait(false);

                // New stream per attempt (safe for retries; avoids in-memory buffering)
                var bodyStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                req.Content = new StreamContent(bodyStream);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(
                requestFactory,
                cancellationToken).ConfigureAwait(false);

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, cancellationToken).ConfigureAwait(false);
        }

        public async Task<GraphMailFolder?> GetChildFolderAsync(
            string userIdOrUpn,
            string parentFolderId,
            string displayName,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var parent = Uri.EscapeDataString(parentFolderId);
            var filterName = displayName.Replace("'", "''");

            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/{parent}/childFolders?$filter=displayName eq '{filterName}'&$top=1";

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(
                requestFactory,
                ct).ConfigureAwait(false);

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var result = await JsonSerializer.DeserializeAsync<GraphPage<GraphMailFolder>>(stream, cancellationToken: ct).ConfigureAwait(false);

            return result?.Value?.FirstOrDefault();
        }

        public async Task<GraphMailFolder> CreateMailFolderAsync(
            string userIdOrUpn,
            string parentFolderId,
            string displayName,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var parent = Uri.EscapeDataString(parentFolderId);

            // POST /users/{id}/mailFolders/{id}/childFolders
            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/{parent}/childFolders";

            var body = new GraphCreateMailFolderRequest
            {
                DisplayName = displayName
            };

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
                => new HttpRequestMessage(HttpMethod.Post, new Uri(url))
                {
                    Headers =
                    {
                        Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false)
                    },
                    Content = JsonContent.Create(body)
                };

            using var resp = await provider.SendWithRetryShortAsync(
                requestFactory,
                ct).ConfigureAwait(false);

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);

            await using var respStream =
                await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            var created = await JsonSerializer.DeserializeAsync<GraphMailFolder>(
                respStream,
                cancellationToken: ct).ConfigureAwait(false);

            if (created is null || string.IsNullOrWhiteSpace(created.Id))
                throw new InvalidOperationException("Graph did not return the created folder id.");

            return created;
        }

        public async Task<bool> EmailExistsInFolderByInternetMessageIdAsync(
            string userIdOrUpn,
            string folderIdOrWellKnownName,
            string internetMessageId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            // Escape OData string literals (single quotes doubled)
            var imid = internetMessageId.Replace("'", "''");
            var folder = folderIdOrWellKnownName.Replace("'", "''");

            // Constrain by both internetMessageId AND parentFolderId
            var url =
                $"{baseUrl}/v1.0/users/{user}/messages" +
                $"?$filter=internetMessageId eq '{imid}' and parentFolderId eq '{folder}'" +
                $"&$select=id" +
                $"&$top=1";

            using var stream = await provider.GetGraphItemAsStreamAsync(
                url, "application/json", ct).ConfigureAwait(false);

            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct)
                .ConfigureAwait(false);

            return doc.RootElement.TryGetProperty("value", out var value) &&
                   value.ValueKind == JsonValueKind.Array &&
                   value.GetArrayLength() > 0;
        }

        public async Task UpdateMailboxSettingsAsync(string userIdOrUpn, GraphMailboxSettings settings, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var url = $"{baseUrl}/v1.0/users/{user}/mailboxSettings";

            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

            await provider.PatchGraphItemAsync(url, content, ct);
        }

        public async Task CreateMessageRuleAsync(string userIdOrUpn, GraphMessageRule rule, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/inbox/messageRules";

            // Remove ID and read-only properties before creating
            rule.Id = "";
            rule.IsReadOnly = null;
            rule.HasError = null;

            var json = JsonSerializer.Serialize(rule, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

            await provider.PostGraphItemAsync<GraphMessageRule>(url, content, ct);
        }
    }
}