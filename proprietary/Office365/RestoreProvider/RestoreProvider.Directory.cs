// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.Office365.SourceItems;

namespace Duplicati.Proprietary.Office365;

// Restores the Microsoft Entra ID directory: the machinery shared by the object types,
// and the users, groups and administrative units. The applications, roles and
// Conditional Access are in RestoreProvider.DirectoryAccess.cs.
//
// An object is restored in one of three ways. If it still exists it is updated. If it
// is among the deleted items it is brought back from there, which keeps its ID and so
// keeps everything that refers to it valid. Otherwise it is created, which gives it a
// new ID; the restore keeps a map from the IDs in the backup to the new ones and
// applies it to every reference it restores afterwards.
partial class RestoreProvider
{
    /// <summary>
    /// Whether a Conditional Access policy that is created or brought back keeps the state it had in the backup.
    /// </summary>
    private readonly bool _keepConditionalAccessState;

    /// <summary>
    /// Whether role assignments are restored.
    /// </summary>
    private readonly bool _restoreRoleAssignments;

    /// <summary>
    /// Map from the ID an object has in the backup to the ID it has in the target, for
    /// the objects whose ID changed. An ID that is not in the map is unchanged.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _directoryIdMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The target IDs of the objects this restore created or brought back from the deleted
    /// items. A request that refers to one of them can fail until the directory has
    /// replicated it, and is then tried again.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _freshDirectoryIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The target IDs of the objects this restore created, which have nothing but what the restore gives them.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _createdDirectoryIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The backup IDs of the objects that exist in the target and are left as they are,
    /// because existing items are not to be overwritten.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _untouchedDirectoryIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The delays between the attempts of a request that refers to an object the directory
    /// may not have replicated yet.
    /// </summary>
    private static readonly TimeSpan[] REPLICATION_RETRY_DELAYS = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];

    private const string V1 = "/v1.0";
    private const string DELETED_ITEMS = "/v1.0/directory/deletedItems";

    /// <summary>
    /// How an object ended up in the target.
    /// </summary>
    private enum DirectoryRestoreOutcome
    {
        /// <summary>The object could not be restored and was left out.</summary>
        Skipped,
        /// <summary>The object exists in the target.</summary>
        Existing,
        /// <summary>The object was brought back from the deleted items.</summary>
        Undeleted,
        /// <summary>The object was created and has a new ID.</summary>
        Created
    }

    /// <summary>
    /// A file of the restore that holds a directory object or a collection related to one.
    /// </summary>
    /// <param name="Path">The path of the file in the restore.</param>
    /// <param name="Id">The ID, in the backup, of the object the file belongs to.</param>
    /// <param name="Name">The name of the object, for messages.</param>
    /// <param name="Content">The parsed content.</param>
    private sealed record DirectoryItem(string Path, string Id, string Name, JsonNode Content);

    internal DirectoryRestoreApiImpl DirectoryRestoreApi => new DirectoryRestoreApiImpl(_apiHelper);

    /// <summary>
    /// Sends the requests of the directory restore. The bodies are JSON nodes, as the
    /// objects are restored from the JSON they were backed up as.
    /// </summary>
    internal class DirectoryRestoreApiImpl(APIHelper provider)
    {
        /// <summary>
        /// The URL that refers to a directory object in a reference request.
        /// </summary>
        /// <param name="id">The object ID.</param>
        /// <returns>The URL.</returns>
        public string ObjectUrl(string id)
            => $"{provider.GraphBaseUrl.TrimEnd('/')}/v1.0/directoryObjects/{Uri.EscapeDataString(id)}";

        /// <summary>
        /// Gets an object.
        /// </summary>
        /// <param name="path">The path of the object, starting with the API version.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The object, or <c>null</c> if it does not exist.</returns>
        public Task<JsonNode?> TryGetAsync(string path, CancellationToken ct)
            => SendAsync(HttpMethod.Get, path, null, true, ct);

        /// <summary>
        /// Sends a request that changes the directory.
        /// </summary>
        /// <param name="method">The HTTP method.</param>
        /// <param name="path">The path, starting with the API version.</param>
        /// <param name="body">The request body, or <c>null</c> for none.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The response body; an empty object if the response has none.</returns>
        public async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
            => await SendAsync(method, path, body, false, ct).ConfigureAwait(false) ?? new JsonObject();

        /// <summary>
        /// Lists the items of a collection.
        /// </summary>
        /// <param name="path">The path of the collection, starting with the API version.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The items.</returns>
        public async Task<List<JsonElement>> ListAsync(string path, CancellationToken ct)
            => await provider.GetAllGraphItemsAsync<JsonElement>(provider.GraphBaseUrl.TrimEnd('/') + path, ct).ToListAsync(ct).ConfigureAwait(false);

        private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, bool notFoundIsNull, CancellationToken ct)
        {
            var url = provider.GraphBaseUrl.TrimEnd('/') + path;
            var json = body?.ToJsonString();

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(method, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (json != null)
                    req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
            if (notFoundIsNull && resp.StatusCode == HttpStatusCode.NotFound)
                return null;

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);

            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject();
        }
    }

    /// <summary>
    /// Restores the directory objects that are part of the restore.
    /// </summary>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>An awaitable task.</returns>
    private async Task RestoreDirectory(CancellationToken cancel)
    {
        if (RestoreTarget == null)
            throw new InvalidOperationException("Restore target entry is not set");

        var hasDirectoryItems = _metadata.Values.Any(x => x.GetValueOrDefault("o365:Type")?.StartsWith("Directory", StringComparison.Ordinal) == true);
        if (!hasDirectoryItems)
            return;

        if (RestoreTarget.Type != SourceItemType.MetaRootDirectory)
        {
            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryInvalidTarget", null, $"Directory objects can only be restored to the directory of a tenant, and the restore target is of type {RestoreTarget.Type}. The directory objects are not restored.");
            return;
        }

        // The order follows the references: an object is restored before anything that refers to it
        (string Name, Func<CancellationToken, Task> Step)[] steps =
        [
            ("users", RestoreDirectoryUsers),
            ("groups", RestoreDirectoryGroups),
            ("administrative units", RestoreDirectoryAdministrativeUnits),
            ("applications", RestoreDirectoryApplications),
            ("service principals", RestoreDirectoryServicePrincipals),
            ("user managers", RestoreDirectoryUserManagers),
            ("group members and owners", RestoreDirectoryGroupReferences),
            ("administrative unit members", RestoreDirectoryAdministrativeUnitMembers),
            ("application owners and credentials", RestoreDirectoryApplicationReferences),
            ("application role assignments", RestoreDirectoryAppRoleAssignments),
            ("delegated permission grants", RestoreDirectoryPermissionGrants),
            ("role definitions", RestoreDirectoryRoleDefinitions),
            ("role assignments", RestoreDirectoryRoleAssignments),
            ("named locations", RestoreDirectoryNamedLocations),
            ("authentication strengths", RestoreDirectoryAuthenticationStrengths),
            ("authentication contexts", RestoreDirectoryAuthenticationContexts),
            ("Conditional Access policies", RestoreDirectoryConditionalAccessPolicies),
        ];

        foreach (var (name, step) in steps)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                await step(cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryStepFailed", ex, $"Failed to restore the directory {name}");
            }
        }

        RemoveDirectoryItemsThatAreNotRestored();
    }

    /// <summary>
    /// The directory items that are backed up for reference and that the restore does not write back.
    /// </summary>
    private static readonly IReadOnlyDictionary<SourceItemType, string> DIRECTORY_REFERENCE_TYPES = new Dictionary<SourceItemType, string>
    {
        [SourceItemType.DirectoryOrganization] = "organization settings",
        [SourceItemType.DirectoryDomain] = "domains",
        [SourceItemType.DirectorySubscribedSku] = "subscribed licenses",
        [SourceItemType.DirectoryRoleAssignmentSchedule] = "scheduled role assignments",
        [SourceItemType.DirectoryRoleManagementPolicy] = "role management policies",
        [SourceItemType.DirectoryRoleManagementPolicyAssignment] = "role management policy assignments",
        [SourceItemType.DirectoryPolicy] = "tenant-wide policies",
        [SourceItemType.DirectoryDeviceObject] = "devices",
        [SourceItemType.DirectoryDeviceOwners] = "device owner lists",
        [SourceItemType.DirectoryDeviceUsers] = "device user lists",
    };

    /// <summary>
    /// The folders of the directory, which hold no content of their own.
    /// </summary>
    private static readonly IReadOnlySet<SourceItemType> DIRECTORY_FOLDER_TYPES = new HashSet<SourceItemType>
    {
        SourceItemType.MetaRootDirectory,
        SourceItemType.DirectoryCollection,
        SourceItemType.DirectoryUser,
        SourceItemType.DirectoryGroup,
        SourceItemType.DirectoryAdministrativeUnit,
        SourceItemType.DirectoryApplication,
        SourceItemType.DirectoryServicePrincipal,
        SourceItemType.DirectoryDevice,
    };

    /// <summary>
    /// Removes the directory items that the restore does not write back, and reports
    /// how many there were of each kind.
    /// </summary>
    private void RemoveDirectoryItemsThatAreNotRestored()
    {
        var counts = new Dictionary<string, int>();
        foreach (var kv in _metadata)
        {
            if (!Enum.TryParse<SourceItemType>(kv.Value.GetValueOrDefault("o365:Type"), out var type))
                continue;

            if (DIRECTORY_REFERENCE_TYPES.TryGetValue(type, out var description))
            {
                // A file without content is one the restore found unchanged in the target
                if (_temporaryFiles.ContainsKey(kv.Key))
                    counts[description] = counts.GetValueOrDefault(description) + 1;
                CompleteDirectoryItem(kv.Key);
            }
            else if (DIRECTORY_FOLDER_TYPES.Contains(type))
            {
                CompleteDirectoryItem(kv.Key);
            }
        }

        if (counts.Count > 0)
            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryReferenceOnly", null,
                $"Some directory items are backed up for reference and cannot be written back to the tenant; restore them to a folder to read them. Not restored: {string.Join(", ", counts.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Value} {x.Key}"))}.");
    }

    /// <summary>
    /// Reads the files of one type from the restore.
    /// </summary>
    /// <param name="type">The item type.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>The items that have content.</returns>
    private async Task<List<DirectoryItem>> ReadDirectoryItemsAsync(SourceItemType type, CancellationToken cancel)
    {
        var result = new List<DirectoryItem>();
        foreach (var entry in GetMetadataByType(type))
        {
            var id = entry.Value.GetValueOrDefault("o365:Id");
            var file = _temporaryFiles.GetValueOrDefault(entry.Key);

            // A file without content is one the restore found unchanged in the target
            if (file == null || string.IsNullOrWhiteSpace(id))
            {
                CompleteDirectoryItem(entry.Key);
                continue;
            }

            try
            {
                JsonNode? content;
                using (var stream = SystemIO.IO_OS.FileOpenRead(file))
                    content = await JsonNode.ParseAsync(stream, cancellationToken: cancel).ConfigureAwait(false);

                if (content == null)
                {
                    CompleteDirectoryItem(entry.Key);
                    continue;
                }

                var name = entry.Value.GetValueOrDefault("o365:Name");
                result.Add(new DirectoryItem(entry.Key, id, string.IsNullOrWhiteSpace(name) ? id : name, content));
            }
            catch (JsonException ex)
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryInvalidContent", ex, $"The content of {entry.Key} is not valid JSON, skipping.");
            }
        }

        return result;
    }

    /// <summary>
    /// Marks a file of the restore as handled.
    /// </summary>
    /// <param name="path">The path of the file in the restore.</param>
    private void CompleteDirectoryItem(string path)
    {
        _metadata.TryRemove(path, out _);
        if (_temporaryFiles.TryRemove(path, out var file))
            file.Dispose();
    }

    /// <summary>
    /// Gets the ID an object has in the target.
    /// </summary>
    /// <param name="id">The ID the object has in the backup.</param>
    /// <returns>The ID in the target, which is the same unless the object was created again.</returns>
    private string MapDirectoryId(string id)
        => _directoryIdMap.GetValueOrDefault(id, id);

    /// <summary>
    /// Records where an object ended up in the target.
    /// </summary>
    /// <param name="backupId">The ID the object has in the backup.</param>
    /// <param name="targetId">The ID the object has in the target.</param>
    /// <param name="outcome">How the object ended up in the target.</param>
    private void RecordDirectoryObject(string backupId, string targetId, DirectoryRestoreOutcome outcome)
    {
        if (!string.Equals(backupId, targetId, StringComparison.OrdinalIgnoreCase))
            _directoryIdMap[backupId] = targetId;

        if (outcome == DirectoryRestoreOutcome.Created)
            _createdDirectoryIds[targetId] = true;

        if (outcome is DirectoryRestoreOutcome.Created or DirectoryRestoreOutcome.Undeleted)
            _freshDirectoryIds[targetId] = true;
        else if (outcome == DirectoryRestoreOutcome.Existing && _ignoreExisting)
            _untouchedDirectoryIds[backupId] = true;
    }

    /// <summary>
    /// Gets a string from a JSON node.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <returns>The string, or <c>null</c> if the node is missing, not a string or empty.</returns>
    private static string? DirectoryString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>
    /// Gets a boolean from a JSON node.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <returns>The value; <c>false</c> if the node is missing or not a boolean.</returns>
    private static bool DirectoryBool(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>
    /// Copies a value from the backup for use in a request: the IDs of objects that were
    /// created again are replaced by their new IDs, and nulls and annotations are left out.
    /// </summary>
    /// <remarks>
    /// Graph rejects an explicit null for a property that is not nullable, so a null is
    /// left out. A property that is empty in the backup is therefore not cleared in the target.
    /// </remarks>
    /// <param name="node">The value from the backup.</param>
    /// <returns>The value to send.</returns>
    private JsonNode CleanDirectoryValue(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var (name, value) in obj)
                    if (value != null && (!name.Contains('@') || name == DirectoryJson.ODATA_TYPE))
                        result[name] = CleanDirectoryValue(value);
                return result;

            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                    if (item != null)
                        items.Add(CleanDirectoryValue(item));
                return items;

            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(MapDirectoryId(text))!;

            default:
                return node.DeepClone();
        }
    }

    /// <summary>
    /// Builds a request body from the named properties of an object in the backup.
    /// </summary>
    /// <param name="source">The object from the backup.</param>
    /// <param name="names">The names of the properties to copy.</param>
    /// <returns>The request body, holding the properties that have a value.</returns>
    private JsonObject PickDirectoryProperties(JsonObject source, IEnumerable<string> names)
    {
        var result = new JsonObject();
        foreach (var name in names)
            if (source.TryGetPropertyValue(name, out var value) && value != null)
                result[name] = CleanDirectoryValue(value);
        return result;
    }

    /// <summary>
    /// Sends a request that changes the directory, trying again if it refers to an object
    /// that this restore just created or brought back and that the directory does not know yet.
    /// </summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path, starting with the API version.</param>
    /// <param name="body">The request body, or <c>null</c> for none.</param>
    /// <param name="involvedIds">The target IDs of the objects the request refers to.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>The response body.</returns>
    private async Task<JsonNode> SendDirectoryRequestAsync(HttpMethod method, string path, JsonNode? body, IEnumerable<string> involvedIds, CancellationToken cancel)
    {
        var mayNeedReplication = involvedIds.Any(_freshDirectoryIds.ContainsKey);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await DirectoryRestoreApi.SendAsync(method, path, body, cancel).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (mayNeedReplication && attempt < REPLICATION_RETRY_DELAYS.Length && IsNotYetReplicated(ex))
            {
                Log.WriteVerboseMessage(LOGTAG, "RestoreDirectoryAwaitingReplication", ex, "Waiting for the directory to replicate a restored object before sending {0} {1} again", method, path);
                await Task.Delay(REPLICATION_RETRY_DELAYS[attempt], cancel).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Determines whether a request failed because it refers to an object that does not exist,
    /// which is what a request sees until the directory has replicated a new object.
    /// </summary>
    private static bool IsNotYetReplicated(HttpRequestException ex)
        => ex.StatusCode == HttpStatusCode.NotFound
            || (ex.StatusCode == HttpStatusCode.BadRequest && ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Determines whether a request failed because what it adds is already there.
    /// </summary>
    private static bool IsAlreadyExists(Exception ex)
        => ex is HttpRequestException httpEx
            && (httpEx.StatusCode == HttpStatusCode.Conflict
                || (httpEx.StatusCode == HttpStatusCode.BadRequest
                    && (httpEx.Message.Contains("already exist", StringComparison.OrdinalIgnoreCase)
                        || httpEx.Message.Contains("RoleAssignmentExists", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Restores one object: updates it if it exists, brings it back if it is among the
    /// deleted items, and creates it otherwise.
    /// </summary>
    /// <param name="collectionPath">The path of the collection the object is in, starting with the API version.</param>
    /// <param name="deletedItemsPath">The path of the deleted items that can hold the object, or <c>null</c> if the kind of object is not kept after deletion.</param>
    /// <param name="id">The ID the object has in the backup.</param>
    /// <param name="buildUpdate">Builds the body that updates the object, given whether it exists or was brought back; <c>null</c> or an empty body leaves the object as it is.</param>
    /// <param name="buildCreate">Builds the body that creates the object; <c>null</c> if the object cannot be created.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>How the object ended up in the target, and its ID there; the ID is <c>null</c> if the object was skipped.</returns>
    private async Task<(DirectoryRestoreOutcome Outcome, string? Id)> RestoreDirectoryObjectAsync(
        string collectionPath,
        string? deletedItemsPath,
        string id,
        Func<DirectoryRestoreOutcome, JsonObject?> buildUpdate,
        Func<JsonObject?> buildCreate,
        CancellationToken cancel)
    {
        var escapedId = Uri.EscapeDataString(id);
        DirectoryRestoreOutcome outcome;

        if (await DirectoryRestoreApi.TryGetAsync($"{collectionPath}/{escapedId}", cancel).ConfigureAwait(false) != null)
        {
            outcome = DirectoryRestoreOutcome.Existing;
        }
        else if (deletedItemsPath != null && await IsAmongDeletedItemsAsync($"{deletedItemsPath}/{escapedId}", cancel).ConfigureAwait(false))
        {
            await DirectoryRestoreApi.SendAsync(HttpMethod.Post, $"{deletedItemsPath}/{escapedId}/restore", null, cancel).ConfigureAwait(false);
            outcome = DirectoryRestoreOutcome.Undeleted;
        }
        else
        {
            var create = buildCreate();
            return create == null
                ? (DirectoryRestoreOutcome.Skipped, null)
                : (DirectoryRestoreOutcome.Created, await CreateDirectoryObjectAsync(collectionPath, id, create, cancel).ConfigureAwait(false));
        }

        RecordDirectoryObject(id, id, outcome);

        // An object that was brought back is updated whatever the setting for existing
        // items is: it did not exist, and it comes back as it was when it was deleted
        if (outcome == DirectoryRestoreOutcome.Undeleted || !_ignoreExisting)
        {
            var update = buildUpdate(outcome);
            if (update != null && update.Count > 0)
                await SendDirectoryRequestAsync(HttpMethod.Patch, $"{collectionPath}/{escapedId}", update, [id], cancel).ConfigureAwait(false);
        }

        return (outcome, id);
    }

    /// <summary>
    /// Creates an object and records its new ID.
    /// </summary>
    /// <param name="collectionPath">The path of the collection the object is created in, starting with the API version.</param>
    /// <param name="id">The ID the object has in the backup.</param>
    /// <param name="create">The body that creates the object.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>The ID of the created object.</returns>
    private async Task<string> CreateDirectoryObjectAsync(string collectionPath, string id, JsonObject create, CancellationToken cancel)
    {
        var created = await DirectoryRestoreApi.SendAsync(HttpMethod.Post, collectionPath, create, cancel).ConfigureAwait(false);
        var newId = DirectoryString(created["id"])
            ?? throw new InvalidOperationException($"The object created in {collectionPath} was returned without an ID");

        RecordDirectoryObject(id, newId, DirectoryRestoreOutcome.Created);
        return newId;
    }

    /// <summary>
    /// Determines whether an object is among the deleted items. The deleted items of
    /// Conditional Access are only in the beta API, so a request that is refused is taken
    /// as "not there" and the object is created instead.
    /// </summary>
    private async Task<bool> IsAmongDeletedItemsAsync(string path, CancellationToken cancel)
    {
        try
        {
            return await DirectoryRestoreApi.TryGetAsync(path, cancel).ConfigureAwait(false) != null;
        }
        catch (HttpRequestException ex) when (SourceProvider.IsRefusedRequest(ex))
        {
            Log.WriteVerboseMessage(LOGTAG, "RestoreDirectoryDeletedItemsUnavailable", ex, "The deleted items could not be read at {0}", path);
            return false;
        }
    }

    /// <summary>
    /// Adds references, such as the members of a group, that are in the backup and not in the target.
    /// References that are in the target and not in the backup are left in place.
    /// </summary>
    /// <param name="description">What the references are, for messages; for instance "member of group X".</param>
    /// <param name="collectionPath">The path of the reference collection, starting with the API version; for instance <c>/v1.0/groups/{id}/members</c>.</param>
    /// <param name="ownerId">The target ID of the object that holds the references.</param>
    /// <param name="backupIds">The IDs, in the backup, of the referenced objects.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>An awaitable task.</returns>
    private async Task AddDirectoryReferencesAsync(string description, string collectionPath, string ownerId, IEnumerable<string> backupIds, CancellationToken cancel)
    {
        var wanted = backupIds.Select(MapDirectoryId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
            return;

        // An object that was just created has no references yet
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_createdDirectoryIds.ContainsKey(ownerId))
            foreach (var existing in await DirectoryRestoreApi.ListAsync($"{collectionPath}?$select=id", cancel).ConfigureAwait(false))
                if (DirectoryJson.GetString(existing, "id") is { } existingId)
                    present.Add(existingId);

        foreach (var referencedId in wanted)
        {
            if (cancel.IsCancellationRequested)
                break;
            if (present.Contains(referencedId))
                continue;

            try
            {
                var body = new JsonObject { ["@odata.id"] = DirectoryRestoreApi.ObjectUrl(referencedId) };
                await SendDirectoryRequestAsync(HttpMethod.Post, $"{collectionPath}/$ref", body, [ownerId, referencedId], cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAlreadyExists(ex))
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryReferenceFailed", ex, $"Failed to add {referencedId} as {description}");
            }
        }
    }

    /// <summary>
    /// Reads the IDs from a backed up collection of references.
    /// </summary>
    private static List<string> DirectoryReferenceIds(JsonNode content)
        => content is JsonArray array
            ? array.Select(x => DirectoryString(x?["id"])).Where(x => x != null).Select(x => x!).ToList()
            : [];

    /// <summary>
    /// Generates the password of a user account that is created again. It is not written
    /// anywhere: an administrator resets the password before the account is used.
    /// </summary>
    private static string GenerateDirectoryPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnpqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!#%+-=?_";
        const string all = upper + lower + digits + symbols;

        // One of each class first, so that the complexity rules are met whatever the rest is
        var chars = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)],
            lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)],
            symbols[RandomNumberGenerator.GetInt32(symbols.Length)],
        };
        while (chars.Count < 32)
            chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);

        return new string(chars.ToArray());
    }

    private static readonly string[] USER_UPDATE_PROPERTIES =
    [
        "accountEnabled", "ageGroup", "businessPhones", "city", "companyName", "consentProvidedForMinor", "country",
        "department", "displayName", "employeeHireDate", "employeeId", "employeeOrgData", "employeeType", "faxNumber",
        "givenName", "jobTitle", "mailNickname", "mobilePhone", "officeLocation", "onPremisesExtensionAttributes",
        "otherMails", "passwordPolicies", "postalCode", "preferredLanguage", "state", "streetAddress", "surname",
        "usageLocation", "userPrincipalName", "userType"
    ];

    /// <summary>
    /// The managers to set once every user is in place: the target ID of the user and the backup ID of the manager.
    /// </summary>
    private readonly ConcurrentQueue<(string UserId, string ManagerBackupId, string UserName)> _directoryManagersToRestore = new();

    private async Task RestoreDirectoryUsers(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryUserObject, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var user = item.Content.AsObject();
                var synced = DirectoryBool(user["onPremisesSyncEnabled"]);
                var principalName = DirectoryString(user["userPrincipalName"]);
                var isGuest = string.Equals(DirectoryString(user["userType"]), "Guest", StringComparison.OrdinalIgnoreCase)
                    || principalName?.Contains("#EXT#", StringComparison.OrdinalIgnoreCase) == true;

                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/users", DELETED_ITEMS, item.Id,
                    // The properties of a synchronized account are owned by the on-premises directory
                    _ => synced ? null : PickDirectoryProperties(user, USER_UPDATE_PROPERTIES),
                    () =>
                    {
                        if (synced)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryUserSynchronized", null, $"The user {item.Name} is synchronized from an on-premises directory and no longer exists in the tenant. It has to be restored on-premises and is skipped.");
                            return null;
                        }

                        if (isGuest)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryUserGuest", null, $"The guest user {item.Name} no longer exists in the tenant and is not among the deleted items. A guest has to be invited again and is skipped.");
                            return null;
                        }

                        var create = PickDirectoryProperties(user, USER_UPDATE_PROPERTIES);
                        if (create["accountEnabled"] == null || create["displayName"] == null || create["mailNickname"] == null || create["userPrincipalName"] == null)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryUserIncomplete", null, $"The user {item.Name} cannot be created, as the backup lacks one of the required properties accountEnabled, displayName, mailNickname and userPrincipalName. It is skipped.");
                            return null;
                        }

                        create["passwordProfile"] = new JsonObject
                        {
                            ["forceChangePasswordNextSignIn"] = true,
                            ["password"] = GenerateDirectoryPassword()
                        };
                        return create;
                    },
                    cancel).ConfigureAwait(false);

                if (outcome == DirectoryRestoreOutcome.Skipped || targetId == null)
                {
                    CompleteDirectoryItem(item.Path);
                    continue;
                }

                if (outcome == DirectoryRestoreOutcome.Created)
                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryUserCreated", null, $"The user {item.Name} was created again and has the new ID {targetId}. The account has a random password that is not recorded anywhere: reset the password before the account is used. Sign-in methods such as multifactor authentication have to be registered again.");

                var untouched = outcome == DirectoryRestoreOutcome.Existing && _ignoreExisting;
                if (!untouched && !synced)
                {
                    await RestoreDirectoryLicensesAsync("users", targetId, item.Name, user, cancel).ConfigureAwait(false);

                    if (DirectoryString(user["manager"]?["id"]) is { } managerId)
                        _directoryManagersToRestore.Enqueue((targetId, managerId, item.Name));
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryUserFailed", ex, $"Failed to restore the user {item.Name}");
            }
        }
    }

    /// <summary>
    /// Assigns the licenses an object had in the backup. Only licenses assigned to the
    /// object itself are assigned; one inherited from a group comes back with the membership.
    /// </summary>
    /// <param name="collection">The collection the object is in: users or groups.</param>
    /// <param name="targetId">The target ID of the object.</param>
    /// <param name="name">The name of the object, for messages.</param>
    /// <param name="backup">The object from the backup.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>An awaitable task.</returns>
    private async Task RestoreDirectoryLicensesAsync(string collection, string targetId, string name, JsonObject backup, CancellationToken cancel)
    {
        if (backup["assignedLicenses"] is not JsonArray assigned || assigned.Count == 0)
            return;

        // The assignment states tell a direct assignment from an inherited one; a group has none
        HashSet<string>? direct = null;
        if (backup["licenseAssignmentStates"] is JsonArray states)
            direct = states
                .Where(x => x != null && x["assignedByGroup"] == null)
                .Select(x => DirectoryString(x!["skuId"]))
                .Where(x => x != null)
                .Select(x => x!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var add = new JsonArray();
        foreach (var license in assigned)
        {
            var skuId = DirectoryString(license?["skuId"]);
            if (skuId == null || (direct != null && !direct.Contains(skuId)))
                continue;

            add.Add(new JsonObject
            {
                ["skuId"] = skuId,
                ["disabledPlans"] = license!["disabledPlans"]?.DeepClone() ?? new JsonArray()
            });
        }

        if (add.Count == 0)
            return;

        try
        {
            var body = new JsonObject { ["addLicenses"] = add, ["removeLicenses"] = new JsonArray() };
            await SendDirectoryRequestAsync(HttpMethod.Post, $"{V1}/{collection}/{Uri.EscapeDataString(targetId)}/assignLicense", body, [targetId], cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryLicensesFailed", ex, $"Failed to assign the licenses of {name}");
        }
    }

    private async Task RestoreDirectoryUserManagers(CancellationToken cancel)
    {
        while (_directoryManagersToRestore.TryDequeue(out var entry))
        {
            if (cancel.IsCancellationRequested)
                break;

            var managerId = MapDirectoryId(entry.ManagerBackupId);
            try
            {
                var body = new JsonObject { ["@odata.id"] = DirectoryRestoreApi.ObjectUrl(managerId) };
                await SendDirectoryRequestAsync(HttpMethod.Put, $"{V1}/users/{Uri.EscapeDataString(entry.UserId)}/manager/$ref", body, [entry.UserId, managerId], cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryManagerFailed", ex, $"Failed to set the manager of the user {entry.UserName}");
            }
        }
    }

    private static readonly string[] GROUP_UPDATE_PROPERTIES =
    [
        "classification", "description", "displayName", "mailNickname", "membershipRule", "membershipRuleProcessingState",
        "preferredLanguage", "visibility"
    ];

    private static readonly string[] GROUP_CREATE_PROPERTIES =
    [
        .. GROUP_UPDATE_PROPERTIES, "groupTypes", "isAssignableToRole", "mailEnabled", "securityEnabled"
    ];

    /// <summary>
    /// The backup IDs of the groups whose members are computed from a rule and cannot be added.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _dynamicDirectoryGroups = new(StringComparer.OrdinalIgnoreCase);

    private async Task RestoreDirectoryGroups(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryGroupObject, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var group = item.Content.AsObject();
                var synced = DirectoryBool(group["onPremisesSyncEnabled"]);
                var groupTypes = group["groupTypes"] is JsonArray types ? types.Select(DirectoryString).ToList() : [];
                var unified = groupTypes.Contains("Unified", StringComparer.OrdinalIgnoreCase);

                if (groupTypes.Contains("DynamicMembership", StringComparer.OrdinalIgnoreCase))
                    _dynamicDirectoryGroups[item.Id] = true;

                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/groups", DELETED_ITEMS, item.Id,
                    _ => synced ? null : PickDirectoryProperties(group, GROUP_UPDATE_PROPERTIES),
                    () =>
                    {
                        if (synced)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryGroupSynchronized", null, $"The group {item.Name} is synchronized from an on-premises directory and no longer exists in the tenant. It has to be restored on-premises and is skipped.");
                            return null;
                        }

                        // Graph only creates Microsoft 365 groups and security groups that are not mail-enabled
                        if (DirectoryBool(group["mailEnabled"]) && !unified)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryGroupMailEnabled", null, $"The group {item.Name} is a distribution list or a mail-enabled security group and no longer exists in the tenant. Such a group has to be created in Exchange and is skipped.");
                            return null;
                        }

                        return PickDirectoryProperties(group, GROUP_CREATE_PROPERTIES);
                    },
                    cancel).ConfigureAwait(false);

                if (outcome != DirectoryRestoreOutcome.Skipped && targetId != null)
                {
                    if (outcome == DirectoryRestoreOutcome.Created)
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryGroupCreated", null, $"The group {item.Name} was created again and has the new ID {targetId}. Permissions granted to the group outside of the directory, such as on SharePoint sites, refer to the old ID and have to be granted again.");

                    var untouched = outcome == DirectoryRestoreOutcome.Existing && _ignoreExisting;
                    if (!untouched && !synced)
                        await RestoreDirectoryLicensesAsync("groups", targetId, item.Name, group, cancel).ConfigureAwait(false);
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryGroupFailed", ex, $"Failed to restore the group {item.Name}");
            }
        }
    }

    /// <summary>
    /// Restores collections of references of one type, each stored as a file next to the object that holds them.
    /// </summary>
    /// <param name="type">The item type of the files.</param>
    /// <param name="description">What a reference is, for messages; for instance "member of the group".</param>
    /// <param name="collectionPath">Builds the path of the reference collection from the target ID of the object that holds it.</param>
    /// <param name="skip">Decides, from the backup ID of the object that holds the references, whether they are left out.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>An awaitable task.</returns>
    private async Task RestoreDirectoryReferenceFilesAsync(SourceItemType type, string description, Func<string, string> collectionPath, Func<string, bool> skip, CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(type, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                // An object that is left as it is keeps its references as they are
                if (!_untouchedDirectoryIds.ContainsKey(item.Id) && !skip(item.Id))
                {
                    var ownerId = MapDirectoryId(item.Id);
                    await AddDirectoryReferencesAsync($"{description} {ownerId}", collectionPath(Uri.EscapeDataString(ownerId)), ownerId, DirectoryReferenceIds(item.Content), cancel).ConfigureAwait(false);
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryReferencesFailed", ex, $"Failed to restore {item.Path}");
            }
        }
    }

    private async Task RestoreDirectoryGroupReferences(CancellationToken cancel)
    {
        // The members of a dynamic group follow from its rule
        await RestoreDirectoryReferenceFilesAsync(SourceItemType.DirectoryGroupMembers, "member of the group", id => $"{V1}/groups/{id}/members", _dynamicDirectoryGroups.ContainsKey, cancel).ConfigureAwait(false);
        await RestoreDirectoryReferenceFilesAsync(SourceItemType.DirectoryGroupOwners, "owner of the group", id => $"{V1}/groups/{id}/owners", _ => false, cancel).ConfigureAwait(false);
    }

    private static readonly string[] ADMINISTRATIVE_UNIT_PROPERTIES =
    [
        "description", "displayName", "membershipRule", "membershipRuleProcessingState", "membershipType", "visibility"
    ];

    /// <summary>
    /// The backup IDs of the administrative units whose members are computed from a rule and cannot be added.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _dynamicAdministrativeUnits = new(StringComparer.OrdinalIgnoreCase);

    private async Task RestoreDirectoryAdministrativeUnits(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryAdministrativeUnitObject, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var unit = item.Content.AsObject();
                if (string.Equals(DirectoryString(unit["membershipType"]), "Dynamic", StringComparison.OrdinalIgnoreCase))
                    _dynamicAdministrativeUnits[item.Id] = true;

                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/directory/administrativeUnits", DELETED_ITEMS, item.Id,
                    _ => PickDirectoryProperties(unit, ADMINISTRATIVE_UNIT_PROPERTIES),
                    () => PickDirectoryProperties(unit, ADMINISTRATIVE_UNIT_PROPERTIES),
                    cancel).ConfigureAwait(false);

                if (outcome == DirectoryRestoreOutcome.Created)
                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryAdministrativeUnitCreated", null, $"The administrative unit {item.Name} was created again and has the new ID {targetId}.");

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryAdministrativeUnitFailed", ex, $"Failed to restore the administrative unit {item.Name}");
            }
        }
    }

    private Task RestoreDirectoryAdministrativeUnitMembers(CancellationToken cancel)
        => RestoreDirectoryReferenceFilesAsync(SourceItemType.DirectoryAdministrativeUnitMembers, "member of the administrative unit", id => $"{V1}/directory/administrativeUnits/{id}/members", _dynamicAdministrativeUnits.ContainsKey, cancel);
}
