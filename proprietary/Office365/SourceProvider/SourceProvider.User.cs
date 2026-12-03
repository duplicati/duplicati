// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Duplicati.Library.Interface;

namespace Duplicati.Proprietary.Office365;

partial class SourceProvider
{
    internal UserEmailApiImpl UserEmailApi => new UserEmailApiImpl(_apiHelper);

    internal class UserEmailApiImpl(APIHelper provider)
    {
        /// <summary>
        /// Lists all messages in the user's mailbox (across all folders) using paging via @odata.nextLink.
        /// Requires Microsoft Graph application permission Mail.Read (or Mail.ReadBasic.All for limited fields).
        /// </summary>
        internal IAsyncEnumerable<GraphMessage> ListAllEmailsAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var select = GraphSelectBuilder.BuildSelect<GraphMessage>();

            // Consider adding $filter=receivedDateTime ge ... for incremental runs.
            var url =
                $"{baseUrl}/v1.0/users/{user}/messages" +
                $"?$select={Uri.EscapeDataString(select)}" +
                "&$orderby=receivedDateTime asc" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphMessage>(url, ct);
        }

        /// <summary>
        /// Walks the delta endpoint of a mail folder. Without a stored link every message in the
        /// folder is reported; with one, only the messages created, changed or removed since the
        /// link was issued, removed ones carrying the <c>@removed</c> annotation. The walk pages
        /// with <c>$skiptoken</c> over a server-side snapshot and ends with a <c>@odata.deltaLink</c>,
        /// handed to <paramref name="deltaLink"/>, unlike the plain messages listing, which pages
        /// with <c>$skip</c> and has been observed to restart from the beginning at the end of
        /// large folders.
        /// </summary>
        /// <param name="userIdOrUpn">The user id or principal name</param>
        /// <param name="folderId">The mail folder id</param>
        /// <param name="storedToken">The delta token stored by the previous walk, or <c>null</c> for a full walk</param>
        /// <param name="deltaLink">Receives the delta link the walk ends with</param>
        /// <param name="deduplicate">If <c>true</c>, a message reported on an earlier page is skipped, which
        /// suits a full walk; if <c>false</c>, every report is returned so the caller can let the last one win,
        /// which an incremental walk needs as a later report is the newer state</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The messages reported by the walk</returns>
        internal IAsyncEnumerable<GraphMessage> ListMessagesDeltaAsync(
            string userIdOrUpn,
            string folderId,
            string? storedToken,
            DeltaLinkHolder deltaLink,
            bool deduplicate,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var folder = Uri.EscapeDataString(folderId);
            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/{folder}/messages/delta";

            // The select is only given on the first request; Graph encodes it in the token,
            // and the link it returns carries the token alone
            url += string.IsNullOrWhiteSpace(storedToken)
                ? $"?$select={Uri.EscapeDataString(GraphSelectBuilder.BuildSelect<GraphMessage>())}"
                : $"?$deltatoken={Uri.EscapeDataString(storedToken)}";

            return provider.GetAllGraphDeltaItemsAsync<GraphMessage>(url, m => m.Id, deltaLink, deduplicate, ct);
        }

        internal async Task<GraphMailFolder> GetMailRootFolderAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var select = GraphSelectBuilder.BuildSelect<GraphMailFolder>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/mailFolders/msgfolderroot" +
                $"?$select={Uri.EscapeDataString(select)}";

            var folder = await provider.GetGraphItemAsync<GraphMailFolder>(url, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(folder.Id))
                throw new UserInformationException("Failed to read root mail folder.", nameof(SourceProvider));

            return folder;
        }

        /// <summary>
        /// The well-known names of the mail folders that have a role in a mailbox. The folder
        /// resource does not carry its well-known name in v1.0, so each is looked up by name.
        /// </summary>
        private static readonly string[] WELL_KNOWN_MAIL_FOLDERS = ["inbox", "drafts", "sentitems", "deleteditems", "outbox", "junkemail", "archive"];

        /// <summary>
        /// Finds the standard mail folders of a mailbox, which have a display name that follows
        /// the language of the mailbox and so cannot be recognised by name
        /// </summary>
        /// <param name="userIdOrUpn">The user owning the mailbox</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The well-known name of each standard folder, by folder id</returns>
        internal async Task<Dictionary<string, string>> GetWellKnownMailFolderNamesAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var name in WELL_KNOWN_MAIL_FOLDERS)
            {
                try
                {
                    var folder = await provider.GetGraphItemAsync<GraphMailFolder>($"{baseUrl}/v1.0/users/{user}/mailFolders/{name}?$select=id", ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(folder.Id))
                        result.TryAdd(folder.Id, name);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                {
                    // The mailbox does not have this folder, such as an archive folder that was never made
                }
            }

            return result;
        }

        /// <summary>
        /// Enumerates mail folders under a given folder. Use folderId = "msgfolderroot" to list top-level folders.
        /// For a full tree, call this recursively for each returned folder.
        /// </summary>
        internal IAsyncEnumerable<GraphMailFolder> ListMailChildFoldersAsync(string userIdOrUpn, string folderId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var folder = Uri.EscapeDataString(folderId);
            var select = GraphSelectBuilder.BuildSelect<GraphMailFolder>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/mailFolders/{folder}/childFolders" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphMailFolder>(url, ct);
        }

        internal Task<Stream> GetEmailContentStreamAsync(string userIdOrUpn, string messageId, CancellationToken ct)
        {
            // MIME (RFC 822) content of the message
            // Graph returns message/rfc822
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var msg = Uri.EscapeDataString(messageId);

            var url = $"{baseUrl}/v1.0/users/{user}/messages/{msg}/$value";
            return provider.GetGraphResponseAsRealStreamAsync(url, "message/rfc822", ct);
        }

        internal Task<Stream> GetEmailMetadataStreamAsync(string userIdOrUpn, string messageId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var msg = Uri.EscapeDataString(messageId);

            // Mailbox-specific state that is NOT preserved in RFC822
            var select =
                "id,parentFolderId,isRead,isDraft,importance,categories,flag," +
                "conversationId,conversationIndex,internetMessageId," +
                "receivedDateTime,sentDateTime,createdDateTime,lastModifiedDateTime," +
                "from,toRecipients,ccRecipients,bccRecipients,replyTo,sender,subject,hasAttachments";

            var url = $"{baseUrl}/v1.0/users/{user}/messages/{msg}?$select={Uri.EscapeDataString(select)}";
            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }

        internal IAsyncEnumerable<GraphMessageRule> ListMessageRulesAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var select = GraphSelectBuilder.BuildSelect<GraphMessageRule>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/mailFolders/inbox/messageRules" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphMessageRule>(url, ct);
        }

        internal Task<Stream> GetMessageRuleStreamAsync(string userIdOrUpn, string ruleId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var rule = Uri.EscapeDataString(ruleId);
            var select = GraphSelectBuilder.BuildSelect<GraphMessageRule>();

            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/inbox/messageRules/{rule}?$select={Uri.EscapeDataString(select)}";
            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }

        internal Task<Stream> GetMailboxSettingsStreamAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphMailboxSettings>();
            var url = $"{baseUrl}/v1.0/users/{user}/mailboxSettings?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }

        internal async Task UpdateMailboxSettingsAsync(string userIdOrUpn, GraphMailboxSettings settings, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var url = $"{baseUrl}/v1.0/users/{user}/mailboxSettings";

            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

            await provider.PatchGraphItemAsync(url, content, ct);
        }

        internal async Task CreateMessageRuleAsync(string userIdOrUpn, GraphMessageRule rule, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var url = $"{baseUrl}/v1.0/users/{user}/mailFolders/inbox/messageRules";

            // Remove ID and read-only properties before creating
            rule.Id = "";
            rule.IsReadOnly = null;
            rule.HasError = null;

            var json = JsonSerializer.Serialize(rule, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

            await provider.PostGraphItemAsync<GraphMessageRule>(url, content, ct);
        }
    }

    internal ContactsApiImpl ContactsApi => new ContactsApiImpl(_apiHelper);
    internal class ContactsApiImpl(APIHelper provider)
    {
        /// <summary>
        /// Enumerates all contacts in the user's default Contacts container.
        /// For contact folders too, enumerate /contactFolders and then /contactFolders/{id}/contacts.
        /// Requires Microsoft Graph application permission Contacts.Read (or Contacts.ReadWrite).
        /// </summary>
        internal IAsyncEnumerable<GraphContact> ListAllContactsAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var select = GraphSelectBuilder.BuildSelect<GraphContact>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/contacts" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphContact>(url, ct);
        }

        internal IAsyncEnumerable<GraphContactFolder> ListContactFoldersAsync(string userIdOrUpn, string? parentFolderId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var select = GraphSelectBuilder.BuildSelect<GraphContactFolder>();

            string url;
            if (string.IsNullOrWhiteSpace(parentFolderId))
            {
                url = $"{baseUrl}/v1.0/users/{user}/contactFolders" +
                      $"?$select={Uri.EscapeDataString(select)}" +
                      $"&$top={APIHelper.GENERAL_PAGE_SIZE}";
            }
            else
            {
                var parent = Uri.EscapeDataString(parentFolderId);
                url = $"{baseUrl}/v1.0/users/{user}/contactFolders/{parent}/childFolders" +
                      $"?$select={Uri.EscapeDataString(select)}" +
                      $"&$top={APIHelper.GENERAL_PAGE_SIZE}";
            }

            return provider.GetAllGraphItemsAsync<GraphContactFolder>(url, ct);
        }

        internal IAsyncEnumerable<GraphContact> ListContactsInFolderAsync(string userIdOrUpn, string folderId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var folder = Uri.EscapeDataString(folderId);
            var select = GraphSelectBuilder.BuildSelect<GraphContact>();

            var url = $"{baseUrl}/v1.0/users/{user}/contactFolders/{folder}/contacts" +
                      $"?$select={Uri.EscapeDataString(select)}" +
                      $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphContact>(url, ct);
        }

        internal Task<Stream> GetContactPhotoStreamAsync(string userIdOrUpn, string contactId, string? folderId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var contact = Uri.EscapeDataString(contactId);

            string url;
            if (string.IsNullOrWhiteSpace(folderId))
            {
                url = $"{baseUrl}/v1.0/users/{user}/contacts/{contact}/photo/$value";
            }
            else
            {
                var folder = Uri.EscapeDataString(folderId);
                url = $"{baseUrl}/v1.0/users/{user}/contactFolders/{folder}/contacts/{contact}/photo/$value";
            }

            return provider.GetGraphResponseAsRealStreamAsync(url, "application/octet-stream", ct);
        }

        internal IAsyncEnumerable<GraphRecipient> ListContactGroupMembersAsync(
            string userIdOrUpn,
            string contactGroupId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var group = Uri.EscapeDataString(contactGroupId);

            var select = GraphSelectBuilder.BuildSelect<GraphRecipient>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/contacts/{group}/members" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphRecipient>(url, ct);
        }

        internal IAsyncEnumerable<GraphRecipient> ListContactGroupMembersAsync(
            string userIdOrUpn,
            string contactFolderId,
            string contactGroupId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var folder = Uri.EscapeDataString(contactFolderId);
            var group = Uri.EscapeDataString(contactGroupId);

            var select = GraphSelectBuilder.BuildSelect<GraphRecipient>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/contactFolders/{folder}/contacts/{group}/members" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphRecipient>(url, ct);
        }

        internal async Task<bool> IsContactGroupAsync(string userIdOrUpn, string contactId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var id = Uri.EscapeDataString(contactId);

            var url = $"{baseUrl}/v1.0/users/{user}/contacts/{id}/members?$top=1";

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
                return true;

            // Contacts will typically fail with 400/404 for the 'members' segment.
            if (resp.StatusCode == HttpStatusCode.BadRequest ||
                resp.StatusCode == HttpStatusCode.NotFound)
                return false;

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);
            return false;
        }
    }

    internal TodoApiImpl TodoApi => new TodoApiImpl(_apiHelper);

    internal class TodoApiImpl(APIHelper provider)
    {
        internal IAsyncEnumerable<GraphTodoTaskList> ListUserTaskListsAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoTaskList>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphTodoTaskList>(url, ct);
        }

        internal IAsyncEnumerable<GraphTodoTask> ListTaskListTasksAsync(string userIdOrUpn, string taskListId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoTask>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphTodoTask>(url, ct);
        }

        internal IAsyncEnumerable<GraphTodoChecklistItem> ListTaskChecklistItemsAsync(
            string userIdOrUpn,
            string taskListId,
            string taskId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);
            var task = Uri.EscapeDataString(taskId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoChecklistItem>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks/{task}/checklistItems" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphTodoChecklistItem>(url, ct);
        }

        internal IAsyncEnumerable<GraphTodoLinkedResource> ListTaskLinkedResourcesAsync(
            string userIdOrUpn,
            string taskListId,
            string taskId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);
            var task = Uri.EscapeDataString(taskId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoLinkedResource>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks/{task}/linkedResources" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphTodoLinkedResource>(url, ct);
        }

        internal Task<Stream> GetTaskStreamAsync(
            string userIdOrUpn,
            string taskListId,
            string taskId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);
            var task = Uri.EscapeDataString(taskId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoTask>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks/{task}" +
                $"?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }

        internal Task<Stream> GetTaskChecklistItemStreamAsync(
            string userIdOrUpn,
            string taskListId,
            string taskId,
            string checklistItemId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);
            var task = Uri.EscapeDataString(taskId);
            var item = Uri.EscapeDataString(checklistItemId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoChecklistItem>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks/{task}/checklistItems/{item}" +
                $"?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }

        internal Task<Stream> GetTaskLinkedResourceStreamAsync(
            string userIdOrUpn,
            string taskListId,
            string taskId,
            string linkedResourceId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var list = Uri.EscapeDataString(taskListId);
            var task = Uri.EscapeDataString(taskId);
            var lr = Uri.EscapeDataString(linkedResourceId);

            var select = GraphSelectBuilder.BuildSelect<GraphTodoLinkedResource>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/todo/lists/{list}/tasks/{task}/linkedResources/{lr}" +
                $"?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }
    }

    internal OnenoteApiImpl OnenoteApi => new OnenoteApiImpl(_apiHelper);

    internal class OnenoteApiImpl(APIHelper provider)
    {
        internal IAsyncEnumerable<GraphNotebook> ListUserNotebooksAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphNotebook>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/onenote/notebooks" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphNotebook>(url, ct);
        }

        internal IAsyncEnumerable<GraphOnenoteSectionGroup> ListNotebookSectionGroupsAsync(string notebookId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var nb = Uri.EscapeDataString(notebookId);

            var select = GraphSelectBuilder.BuildSelect<GraphOnenoteSectionGroup>();
            var url =
                $"{baseUrl}/v1.0/onenote/notebooks/{nb}/sectionGroups" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphOnenoteSectionGroup>(url, ct);
        }

        internal IAsyncEnumerable<GraphOnenoteSectionGroup> ListSectionGroupSectionGroupsAsync(string sectionGroupId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var sg = Uri.EscapeDataString(sectionGroupId);

            var select = GraphSelectBuilder.BuildSelect<GraphOnenoteSectionGroup>();
            var url =
                $"{baseUrl}/v1.0/onenote/sectionGroups/{sg}/sectionGroups" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphOnenoteSectionGroup>(url, ct);
        }
        internal IAsyncEnumerable<GraphOnenoteSection> ListSectionGroupSectionsAsync(string sectionGroupId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var sg = Uri.EscapeDataString(sectionGroupId);

            var select = GraphSelectBuilder.BuildSelect<GraphOnenoteSection>();
            var url =
                $"{baseUrl}/v1.0/onenote/sectionGroups/{sg}/sections" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphOnenoteSection>(url, ct);
        }

        internal IAsyncEnumerable<GraphOnenotePage> ListSectionPagesAsync(string sectionId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var section = Uri.EscapeDataString(sectionId);

            var select = GraphSelectBuilder.BuildSelect<GraphOnenotePage>();
            var url =
                $"{baseUrl}/v1.0/onenote/sections/{section}/pages" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphOnenotePage>(url, ct);
        }

        internal Task<Stream> GetOnenotePageContentStreamAsync(string contentUrl, CancellationToken ct)
        {
            // contentUrl is typically an absolute Microsoft Graph URL. Use it as-is.
            // Page content is HTML; Accept header is optional but helps.
            return provider.GetGraphResponseAsRealStreamAsync(contentUrl, "text/html", ct);
        }
    }

    internal OneDriveApiImpl OneDriveApi => new OneDriveApiImpl(_apiHelper);

    internal class OneDriveApiImpl(APIHelper provider)
    {

        /// <summary>
        /// Walks the delta endpoint of a drive. Without a stored link every item in the drive is
        /// reported, including the root item; with one, only the items created, changed, moved or
        /// removed since the link was issued, removed ones carrying the <c>deleted</c> facet. The
        /// response is flat, every item naming its parent in <c>parentReference</c>, and an item
        /// may be reported on more than one page of the same walk, in which case the later
        /// occurrence is the newer state, so the items are not de-duplicated here.
        /// </summary>
        /// <param name="driveId">The drive id</param>
        /// <param name="storedToken">The delta token stored by the previous walk, or <c>null</c> for a full walk</param>
        /// <param name="deltaLink">Receives the delta link the walk ends with</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The items reported by the walk</returns>
        internal IAsyncEnumerable<GraphDriveItem> ListDriveDeltaAsync(
            string driveId,
            string? storedToken,
            DeltaLinkHolder deltaLink,
            CancellationToken ct)
        {
            var url = string.IsNullOrWhiteSpace(storedToken)
                ? BuildDriveDeltaStartUrl(driveId, null)
                : BuildDriveDeltaContinueUrl(driveId, storedToken);
            return provider.GetAllGraphDeltaItemsAsync<GraphDriveItem>(url, x => x.Id, deltaLink, false, ct);
        }

        /// <summary>
        /// Gets a delta token describing the current state of a drive without listing its items,
        /// by asking for the delta with <c>token=latest</c>. A walk started from the token reports
        /// what changes after this call.
        /// </summary>
        /// <param name="driveId">The drive id</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The delta token</returns>
        internal async Task<string> GetDriveDeltaLatestTokenAsync(string driveId, CancellationToken ct)
        {
            var holder = new DeltaLinkHolder();
            await foreach (var _ in provider.GetAllGraphDeltaItemsAsync<GraphDriveItem>(BuildDriveDeltaStartUrl(driveId, "latest"), x => x.Id, holder, false, ct).ConfigureAwait(false))
            {
                // A latest-token request reports no items
            }

            return DeltaToken.FromDriveDeltaLink(holder.DeltaLink)
                ?? throw new UserInformationException($"The drive delta for {driveId} did not return a delta link with a token: {holder.DeltaLink}", "DriveDeltaTokenMissing");
        }

        /// <summary>
        /// Builds the URL that starts a new delta walk of a drive. The query options are given
        /// on this first request only; Graph encodes them in the token it returns.
        /// </summary>
        /// <param name="driveId">The drive id</param>
        /// <param name="token">The special token to pass, such as <c>latest</c>, or <c>null</c> for a full walk</param>
        /// <returns>The URL</returns>
        private string BuildDriveDeltaStartUrl(string driveId, string? token)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var select = GraphSelectBuilder.BuildSelect<GraphDriveItem>();

            var url =
                $"{baseUrl}/v1.0/drives/{drive}/root/delta" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            if (!string.IsNullOrWhiteSpace(token))
                url += $"&token={Uri.EscapeDataString(token)}";

            return url;
        }

        /// <summary>
        /// Builds the URL that continues a delta walk of a drive from a stored token. The
        /// token alone is sent, as a delta link would be: the query options of the first
        /// request are encoded in the token and must not be repeated.
        /// </summary>
        /// <param name="driveId">The drive id</param>
        /// <param name="token">The stored delta token</param>
        /// <returns>The URL</returns>
        private string BuildDriveDeltaContinueUrl(string driveId, string token)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            return $"{baseUrl}/v1.0/drives/{drive}/root/delta?token={Uri.EscapeDataString(token)}";
        }

        /// <summary>
        /// Gets the root item of a drive, whose id is the parent of the top-level items
        /// </summary>
        /// <param name="driveId">The drive id</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The root item</returns>
        internal async Task<GraphDriveItem> GetDriveRootAsync(string driveId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var url = $"{baseUrl}/v1.0/drives/{drive}/root?$select=id";

            var root = await provider.GetGraphItemAsync<GraphDriveItem>(url, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(root.Id))
                throw new UserInformationException("Failed to read the root item of the drive.", nameof(SourceProvider));

            return root;
        }

        internal IAsyncEnumerable<GraphDriveItem> ListDriveRootChildrenAsync(string driveId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);

            var select = GraphSelectBuilder.BuildSelect<GraphDriveItem>();
            var url =
                $"{baseUrl}/v1.0/drives/{drive}/root/children" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphDriveItem>(url, ct);
        }

        internal IAsyncEnumerable<GraphDrive> ListUserDrivesAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphDrive>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/drives" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            bool? EvaluateStatusCode(HttpResponseMessage m)
            {
                return m.StatusCode switch
                {
                    HttpStatusCode.ServiceUnavailable => false,
                    _ => null,
                };
            }

            // Map 503 to success, as it means the user has no OneDrive provisioned.
            return WithTryCatch(
                provider.GetAllGraphItemsAsync<GraphDrive>(url, EvaluateStatusCode, ct),
                ex => ex is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.ServiceUnavailable,
                ct);
        }

        private async IAsyncEnumerable<T> WithTryCatch<T>(IAsyncEnumerable<T> source, Func<Exception, bool>? ignoreException, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var enumerator = source.GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        yield break;
                }
                catch (Exception ex)
                {
                    if (ignoreException?.Invoke(ex) != true)
                        throw;

                    yield break;
                }

                yield return enumerator.Current;
            }
        }

        internal async Task<GraphDrive> GetUserPrimaryDriveAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphDrive>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/drive" +
                $"?$select={Uri.EscapeDataString(select)}";

            var drive = await provider.GetGraphItemAsync<GraphDrive>(url, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(drive.Id))
                throw new UserInformationException("Failed to read user's primary drive.", nameof(SourceProvider));

            return drive;
        }

        internal IAsyncEnumerable<GraphDriveItem> ListDriveFolderChildrenAsync(
            string driveId,
            string folderItemId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var folder = Uri.EscapeDataString(folderItemId);

            var select = GraphSelectBuilder.BuildSelect<GraphDriveItem>();
            var url =
                $"{baseUrl}/v1.0/drives/{drive}/items/{folder}/children" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphDriveItem>(url, ct);
        }

        internal Task<Stream> GetDriveItemContentStreamAsync(string driveId, string itemId, long? expectedLength, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var item = Uri.EscapeDataString(itemId);

            // Returns the file content stream (302 redirect handled by HttpClient by default)
            var url = $"{baseUrl}/v1.0/drives/{drive}/items/{item}/content";
            return provider.GetGraphResponseAsRealStreamAsync(url, "application/octet-stream", expectedLength, ct);
        }

        internal IAsyncEnumerable<GraphPermission> GetDriveItemPermissionsAsync(
            string driveId,
            string itemId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var item = Uri.EscapeDataString(itemId);

            var select = GraphSelectBuilder.BuildSelect<GraphPermission>();
            var url =
                $"{baseUrl}/v1.0/drives/{drive}/items/{item}/permissions" +
                $"?$select={Uri.EscapeDataString(select)}";

            return provider.GetAllGraphItemsAsync<GraphPermission>(url, ct);
        }

        /// <summary>
        /// Fetches a single drive item. A single-item request reports the item's own
        /// metadata, which for some SharePoint internals differs from what the
        /// children listing reports.
        /// </summary>
        internal Task<GraphDriveItem> GetDriveItemAsync(string driveId, string itemId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var item = Uri.EscapeDataString(itemId);
            var select = GraphSelectBuilder.BuildSelect<GraphDriveItem>();

            var url =
                $"{baseUrl}/v1.0/drives/{drive}/items/{item}?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsync<GraphDriveItem>(url, ct);
        }

        internal Task<Stream> GetDriveItemMetadataStreamAsync(
            string driveId,
            string itemId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var drive = Uri.EscapeDataString(driveId);
            var item = Uri.EscapeDataString(itemId);

            var select =
                "id,name,parentReference,webUrl,eTag,cTag,size," +
                "createdDateTime,lastModifiedDateTime,createdBy,lastModifiedBy," +
                "fileSystemInfo,file,folder,package,shared,deleted";

            var url =
                $"{baseUrl}/v1.0/drives/{drive}/items/{item}?$select={Uri.EscapeDataString(select)}";

            return provider.GetGraphItemAsStreamAsync(url, "application/json", ct);
        }
    }

    internal CalendarApiImpl CalendarApi => new CalendarApiImpl(_apiHelper);

    internal class CalendarApiImpl(APIHelper provider)
    {
        internal IAsyncEnumerable<GraphCalendarGroup> ListUserCalendarGroupsAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphCalendarGroup>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/calendarGroups" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphCalendarGroup>(url, ct);
        }

        internal IAsyncEnumerable<GraphCalendar> ListUserCalendarsInCalendarGroupAsync(
            string userIdOrUpn,
            string calendarGroupId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var group = Uri.EscapeDataString(calendarGroupId);

            var select = GraphSelectBuilder.BuildSelect<GraphCalendar>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/calendarGroups/{group}/calendars" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphCalendar>(url, ct);
        }

        internal IAsyncEnumerable<GraphEvent> ListCalendarEventsAsync(string userIdOrUpn, string calendarId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var cal = Uri.EscapeDataString(calendarId);

            var select = GraphSelectBuilder.BuildSelect<GraphEvent>();

            // Order by createdDateTime to give the paged event feed a stable ordering, reducing
            // the chance that the same event is returned on more than one page. Graph does not
            // support ordering/filtering events by 'id'. createdDateTime is immutable, so it is a
            // stable sort key. The source entry still de-duplicates by event id as a safety net.
            var url =
                $"{baseUrl}/v1.0/users/{user}/calendars/{cal}/events" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$orderby={Uri.EscapeDataString("createdDateTime")}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphEvent>(url, ct);
        }

        /// <summary>
        /// The fields stored for an event
        /// </summary>
        private const string EVENT_CONTENT_SELECT =
            "id,subject,createdDateTime,lastModifiedDateTime,start,end,isAllDay,isCancelled," +
            "location,organizer,attendees,recurrence,seriesMasterId,type,iCalUId," +
            "body,bodyPreview,importance,sensitivity,categories,showAs,responseStatus,onlineMeeting,webLink," +
            "originalStart,originalStartTimeZone,originalEndTimeZone,isReminderOn,reminderMinutesBeforeStart," +
            "isOrganizer,responseRequested";

        /// <summary>
        /// Reads an event as it is stored in the backup. The changed and the deleted occurrences
        /// of a series are not events of the calendar, so for a series they are read with it:
        /// the changed occurrences as <c>exceptionOccurrences</c> and the deleted ones as
        /// <c>cancelledOccurrences</c>.
        /// </summary>
        /// <param name="userIdOrUpn">The user owning the calendar</param>
        /// <param name="calendarId">The calendar</param>
        /// <param name="eventId">The event</param>
        /// <param name="isSeriesMaster">Whether the event is a recurring series</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The event</returns>
        internal async Task<Stream> GetCalendarEventStreamAsync(
            string userIdOrUpn,
            string calendarId,
            string eventId,
            bool isSeriesMaster,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var cal = Uri.EscapeDataString(calendarId);
            var ev = Uri.EscapeDataString(eventId);
            var url = $"{baseUrl}/v1.0/users/{user}/calendars/{cal}/events/{ev}";

            if (isSeriesMaster)
            {
                try
                {
                    return await provider.GetGraphItemAsStreamAsync(
                        $"{url}?$select={Uri.EscapeDataString(EVENT_CONTENT_SELECT + ",cancelledOccurrences")}&$expand=exceptionOccurrences",
                        "application/json", ct).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    // The service does not offer the occurrences of a series, so the series is stored without them
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "EventOccurrencesNotAvailable", ex, "The changed and deleted occurrences of the recurring event {0} of user {1} could not be read, so the series is stored without them", eventId, userIdOrUpn);
                }
            }

            return await provider.GetGraphItemAsStreamAsync($"{url}?$select={Uri.EscapeDataString(EVENT_CONTENT_SELECT)}", "application/json", ct).ConfigureAwait(false);
        }

        internal IAsyncEnumerable<GraphAttachment> ListCalendarEventAttachmentsAsync(
            string userIdOrUpn,
            string calendarId,
            string eventId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var cal = Uri.EscapeDataString(calendarId);
            var ev = Uri.EscapeDataString(eventId);

            var select = GraphSelectBuilder.BuildSelect<GraphAttachment>([
                nameof(GraphAttachment.ContentBytes),
                nameof(GraphAttachment.ContentId)
            ]);

            var url =
                $"{baseUrl}/v1.0/users/{user}/calendars/{cal}/events/{ev}/attachments" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphAttachment>(url, ct);
        }

        internal Task<Stream> GetCalendarEventAttachmentStreamAsync(
            string userIdOrUpn,
            string calendarId,
            string eventId,
            string attachmentId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);
            var cal = Uri.EscapeDataString(calendarId);
            var ev = Uri.EscapeDataString(eventId);
            var att = Uri.EscapeDataString(attachmentId);

            var url = $"{baseUrl}/v1.0/users/{user}/calendars/{cal}/events/{ev}/attachments/{att}/$value";
            return provider.GetGraphResponseAsRealStreamAsync(url, "application/octet-stream", ct);
        }
    }

    internal UserPlannerApiImpl UserPlannerApi => new UserPlannerApiImpl(_apiHelper);

    internal class UserPlannerApiImpl(APIHelper provider)
    {
        internal IAsyncEnumerable<GraphPlannerTask> ListUserAssignedPlannerTasksAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphPlannerTask>();

            var url =
                $"{baseUrl}/v1.0/users/{user}/planner/tasks" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphPlannerTask>(url, ct);
        }
    }

    internal ChatApiImpl ChatApi => new ChatApiImpl(_apiHelper);
    internal class ChatApiImpl(APIHelper provider)
    {
        /// <summary>
        /// Gets the id of the tenant being backed up, which the chats it hosts carry
        /// </summary>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The tenant id, or <c>null</c> if it cannot be determined</returns>
        internal Task<string?> GetOwnTenantIdAsync(CancellationToken ct)
            => provider.GetTenantIdAsync(ct);

        internal IAsyncEnumerable<GraphChat> ListUserChatsAsync(string userIdOrUpn, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var user = Uri.EscapeDataString(userIdOrUpn);

            var select = GraphSelectBuilder.BuildSelect<GraphChat>();
            var url =
                $"{baseUrl}/v1.0/users/{user}/chats" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.CHATS_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphChat>(url, ct);
        }

        internal IAsyncEnumerable<GraphChatMember> ListChatMembersAsync(string chatId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var chat = Uri.EscapeDataString(chatId);

            // The chat members endpoint does not support any OData query options;
            // Graph rejects $top with HTTP 400, so the request carries no $select or $top
            var url = $"{baseUrl}/v1.0/chats/{chat}/members";

            return provider.GetAllGraphItemsAsync<GraphChatMember>(url, ct);
        }

        internal IAsyncEnumerable<GraphChatMessage> ListChatMessagesAsync(string chatId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var chat = Uri.EscapeDataString(chatId);

            // Chat messages support only $top (max 50), $orderby and $filter; $select is not supported
            var url =
                $"{baseUrl}/v1.0/chats/{chat}/messages" +
                $"?$top={APIHelper.CHATS_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphChatMessage>(url, ct);
        }


        public IAsyncEnumerable<GraphChatHostedContent> ListChatHostedContentsAsync(
            string chatId,
            string messageId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var chat = Uri.EscapeDataString(chatId);
            var msg = Uri.EscapeDataString(messageId);

            var select = GraphSelectBuilder.BuildSelect<GraphChatHostedContent>();
            var url =
                $"{baseUrl}/v1.0/chats/{chat}/messages/{msg}/hostedContents" +
                $"?$select={Uri.EscapeDataString(select)}" +
                $"&$top={APIHelper.GENERAL_PAGE_SIZE}";

            return provider.GetAllGraphItemsAsync<GraphChatHostedContent>(url, ct);
        }

        public Task<Stream> GetChatHostedContentValueStreamAsync(
            string chatId,
            string messageId,
            string hostedContentId,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var chat = Uri.EscapeDataString(chatId);
            var msg = Uri.EscapeDataString(messageId);
            var hc = Uri.EscapeDataString(hostedContentId);

            var url =
                $"{baseUrl}/v1.0/chats/{chat}/messages/{msg}/hostedContents/{hc}/$value";

            return provider.GetGraphItemAsStreamAsync(url, "application/octet-stream", ct);
        }
    }
}
