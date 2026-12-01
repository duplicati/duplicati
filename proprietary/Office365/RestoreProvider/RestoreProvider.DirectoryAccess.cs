// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Globalization;
using System.Text.Json.Nodes;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.Office365.SourceItems;

namespace Duplicati.Proprietary.Office365;

// Restores the parts of the directory that decide who can do what: applications and
// service principals with their permissions, roles, and Conditional Access. The
// machinery is in RestoreProvider.Directory.cs.
partial class RestoreProvider
{
    private const string BETA_CONDITIONAL_ACCESS_DELETED_ITEMS = "/beta/identity/conditionalAccess/deletedItems";

    private static readonly string[] APPLICATION_CREATE_PROPERTIES =
    [
        "api", "appRoles", "description", "displayName", "groupMembershipClaims", "info", "isDeviceOnlyAuthSupported",
        "isFallbackPublicClient", "notes", "optionalClaims", "parentalControlSettings", "publicClient",
        "requiredResourceAccess", "serviceManagementReference", "signInAudience", "spa", "tags", "web"
    ];

    private static readonly string[] APPLICATION_UPDATE_PROPERTIES =
    [
        .. APPLICATION_CREATE_PROPERTIES, "identifierUris"
    ];

    /// <summary>
    /// Builds the body that creates or updates an application.
    /// </summary>
    private JsonObject BuildDirectoryApplication(JsonObject application, IEnumerable<string> names)
    {
        var result = PickDirectoryProperties(application, names);

        // The logo is uploaded separately and its URL cannot be set
        (result["info"] as JsonObject)?.Remove("logoUrl");
        return result;
    }

    private async Task RestoreDirectoryApplications(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryApplicationObject, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var application = item.Content.AsObject();
                var backupAppId = DirectoryString(application["appId"]);

                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/applications", DELETED_ITEMS, item.Id,
                    _ => BuildDirectoryApplication(application, APPLICATION_UPDATE_PROPERTIES),
                    // The identifier URIs usually hold the application ID, which is not known until the application exists
                    () => BuildDirectoryApplication(application, APPLICATION_CREATE_PROPERTIES),
                    cancel).ConfigureAwait(false);

                if (outcome == DirectoryRestoreOutcome.Created && targetId != null)
                {
                    var created = await DirectoryRestoreApi.TryGetAsync($"{V1}/applications/{Uri.EscapeDataString(targetId)}", cancel).ConfigureAwait(false);
                    var newAppId = DirectoryString(created?["appId"]);

                    // The service principals and the Conditional Access policies refer to the application by this ID
                    if (backupAppId != null && newAppId != null)
                        _directoryIdMap[backupAppId] = newAppId;

                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryApplicationCreated", null, $"The application {item.Name} was created again and has the new application (client) ID {newAppId}. Its secrets and certificates are not in the backup: issue new credentials and reconfigure the clients that use the application.");

                    if (application["identifierUris"] is JsonArray uris && uris.Count > 0)
                    {
                        try
                        {
                            var mapped = new JsonArray();
                            foreach (var uri in uris.Select(DirectoryString).Where(x => x != null))
                                mapped.Add(backupAppId != null && newAppId != null ? uri!.Replace(backupAppId, newAppId, StringComparison.OrdinalIgnoreCase) : uri);

                            await SendDirectoryRequestAsync(HttpMethod.Patch, $"{V1}/applications/{Uri.EscapeDataString(targetId)}", new JsonObject { ["identifierUris"] = mapped }, [targetId], cancel).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryApplicationUrisFailed", ex, $"Failed to set the identifier URIs of the application {item.Name}");
                        }
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryApplicationFailed", ex, $"Failed to restore the application {item.Name}");
            }
        }
    }

    private static readonly string[] SERVICE_PRINCIPAL_UPDATE_PROPERTIES =
    [
        "accountEnabled", "appRoleAssignmentRequired", "loginUrl", "notes", "notificationEmailAddresses", "tags"
    ];

    private async Task RestoreDirectoryServicePrincipals(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryServicePrincipalObject, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var principal = item.Content.AsObject();
                var appId = DirectoryString(principal["appId"]) is { } backupAppId ? MapDirectoryId(backupAppId) : null;

                // Creating the principal is left to the code below, which first looks for another one to take its place
                var missing = false;
                await RestoreDirectoryObjectAsync($"{V1}/servicePrincipals", DELETED_ITEMS, item.Id,
                    _ => PickDirectoryProperties(principal, SERVICE_PRINCIPAL_UPDATE_PROPERTIES),
                    () =>
                    {
                        missing = true;
                        return null;
                    },
                    cancel).ConfigureAwait(false);

                if (missing)
                {
                    if (string.Equals(DirectoryString(principal["servicePrincipalType"]), "ManagedIdentity", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryManagedIdentity", null, $"The service principal {item.Name} is a managed identity and no longer exists in the tenant. It is created by the Azure resource it belongs to and is skipped.");
                    }
                    else if (appId == null)
                    {
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryServicePrincipalIncomplete", null, $"The service principal {item.Name} cannot be created, as the backup lacks its application ID. It is skipped.");
                    }
                    // A tenant has one service principal per application. If another one exists for
                    // the application, as is the case for the applications of Microsoft when restoring
                    // to another tenant, that one takes the place of the one in the backup.
                    else if (DirectoryString((await DirectoryRestoreApi.TryGetAsync($"{V1}/servicePrincipals(appId='{Uri.EscapeDataString(appId)}')", cancel).ConfigureAwait(false))?["id"]) is { } replacementId)
                    {
                        RecordDirectoryObject(item.Id, replacementId, DirectoryRestoreOutcome.Existing);
                    }
                    else
                    {
                        var create = PickDirectoryProperties(principal, SERVICE_PRINCIPAL_UPDATE_PROPERTIES);
                        create["appId"] = appId;
                        var targetId = await CreateDirectoryObjectAsync($"{V1}/servicePrincipals", item.Id, create, cancel).ConfigureAwait(false);
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryServicePrincipalCreated", null, $"The service principal {item.Name} was created again and has the new ID {targetId}. Its single sign-on certificates and credentials are not in the backup and have to be configured again.");
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryServicePrincipalFailed", ex, $"Failed to restore the service principal {item.Name}");
            }
        }
    }

    private async Task RestoreDirectoryApplicationReferences(CancellationToken cancel)
    {
        await RestoreDirectoryReferenceFilesAsync(SourceItemType.DirectoryApplicationOwners, "owner of the application", id => $"{V1}/applications/{id}/owners", _ => false, cancel).ConfigureAwait(false);
        await RestoreDirectoryReferenceFilesAsync(SourceItemType.DirectoryServicePrincipalOwners, "owner of the service principal", id => $"{V1}/servicePrincipals/{id}/owners", _ => false, cancel).ConfigureAwait(false);

        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryApplicationFederatedCredentials, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                if (!_untouchedDirectoryIds.ContainsKey(item.Id) && item.Content is JsonArray credentials && credentials.Count > 0)
                {
                    var applicationId = MapDirectoryId(item.Id);
                    var path = $"{V1}/applications/{Uri.EscapeDataString(applicationId)}/federatedIdentityCredentials";
                    var present = (await DirectoryRestoreApi.ListAsync(path, cancel).ConfigureAwait(false))
                        .Select(x => DirectoryJson.GetString(x, "name"))
                        .Where(x => x != null)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var credential in credentials.OfType<JsonObject>())
                    {
                        var name = DirectoryString(credential["name"]);
                        if (name == null || present.Contains(name))
                            continue;

                        try
                        {
                            await SendDirectoryRequestAsync(HttpMethod.Post, path, PickDirectoryProperties(credential, ["audiences", "description", "issuer", "name", "subject"]), [applicationId], cancel).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryFederatedCredentialFailed", ex, $"Failed to restore the federated identity credential {name} of the application {applicationId}");
                        }
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryFederatedCredentialsFailed", ex, $"Failed to restore {item.Path}");
            }
        }
    }

    /// <summary>
    /// Restores the assignments to the application roles of the service principals: the
    /// users and groups assigned to an enterprise application, and the application
    /// permissions granted to other service principals.
    /// </summary>
    private async Task RestoreDirectoryAppRoleAssignments(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryServicePrincipalAppRoleAssignedTo, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                if (!_untouchedDirectoryIds.ContainsKey(item.Id) && item.Content is JsonArray assignments && assignments.Count > 0)
                {
                    var resourceId = MapDirectoryId(item.Id);
                    var path = $"{V1}/servicePrincipals/{Uri.EscapeDataString(resourceId)}/appRoleAssignedTo";

                    var present = new HashSet<(string, string)>();
                    if (!_createdDirectoryIds.ContainsKey(resourceId))
                        foreach (var existing in await DirectoryRestoreApi.ListAsync(path, cancel).ConfigureAwait(false))
                            present.Add(((DirectoryJson.GetString(existing, "principalId") ?? "").ToLowerInvariant(), (DirectoryJson.GetString(existing, "appRoleId") ?? "").ToLowerInvariant()));

                    foreach (var assignment in assignments.OfType<JsonObject>())
                    {
                        var principalId = DirectoryString(assignment["principalId"]) is { } backupPrincipalId ? MapDirectoryId(backupPrincipalId) : null;
                        var appRoleId = DirectoryString(assignment["appRoleId"]);
                        if (principalId == null || appRoleId == null || !present.Add((principalId.ToLowerInvariant(), appRoleId.ToLowerInvariant())))
                            continue;

                        try
                        {
                            var body = new JsonObject { ["principalId"] = principalId, ["resourceId"] = resourceId, ["appRoleId"] = appRoleId };
                            await SendDirectoryRequestAsync(HttpMethod.Post, path, body, [resourceId, principalId], cancel).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsAlreadyExists(ex))
                        {
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryAppRoleAssignmentFailed", ex, $"Failed to assign {principalId} to the role {appRoleId} of the service principal {resourceId}");
                        }
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryAppRoleAssignmentsFailed", ex, $"Failed to restore {item.Path}");
            }
        }
    }

    private async Task RestoreDirectoryPermissionGrants(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryPermissionGrant, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var grant = item.Content.AsObject();
                var path = $"{V1}/oauth2PermissionGrants";

                if (await DirectoryRestoreApi.TryGetAsync($"{path}/{Uri.EscapeDataString(item.Id)}", cancel).ConfigureAwait(false) != null)
                {
                    if (!_ignoreExisting)
                        await DirectoryRestoreApi.SendAsync(HttpMethod.Patch, $"{path}/{Uri.EscapeDataString(item.Id)}", PickDirectoryProperties(grant, ["scope"]), cancel).ConfigureAwait(false);
                }
                else
                {
                    var create = PickDirectoryProperties(grant, ["clientId", "consentType", "principalId", "resourceId", "scope"]);
                    try
                    {
                        var involved = new[] { DirectoryString(create["clientId"]), DirectoryString(create["resourceId"]), DirectoryString(create["principalId"]) }.Where(x => x != null).Select(x => x!);
                        await SendDirectoryRequestAsync(HttpMethod.Post, path, create, involved, cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsAlreadyExists(ex))
                    {
                        // A grant for the same client, resource and principal was made since the backup
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryPermissionGrantFailed", ex, $"Failed to restore the delegated permission grant {item.Id}");
            }
        }
    }

    private static readonly string[] ROLE_DEFINITION_PROPERTIES = ["description", "displayName", "isEnabled", "rolePermissions"];

    private async Task RestoreDirectoryRoleDefinitions(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryRoleDefinition, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var definition = item.Content.AsObject();

                // The built-in roles are the same in every tenant and cannot be changed
                if (!DirectoryBool(definition["isBuiltIn"]))
                {
                    var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/roleManagement/directory/roleDefinitions", null, item.Id,
                        _ => PickDirectoryProperties(definition, ROLE_DEFINITION_PROPERTIES),
                        () => PickDirectoryProperties(definition, ROLE_DEFINITION_PROPERTIES),
                        cancel).ConfigureAwait(false);

                    if (outcome == DirectoryRestoreOutcome.Created)
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryRoleDefinitionCreated", null, $"The custom role {item.Name} was created again and has the new ID {targetId}.");
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryRoleDefinitionFailed", ex, $"Failed to restore the role definition {item.Name}");
            }
        }
    }

    /// <summary>
    /// Maps the object ID in a directory scope, such as <c>/administrativeUnits/{id}</c>, to the target.
    /// </summary>
    private string MapDirectoryScope(string scope)
        => string.Join('/', scope.Split('/').Select(MapDirectoryId));

    /// <summary>
    /// Restores the role assignments, the eligible role assignments and the scoped role
    /// members of the administrative units, if the restore was asked to. They grant
    /// privileges, which may have been removed on purpose since the backup was made.
    /// </summary>
    private async Task RestoreDirectoryRoleAssignments(CancellationToken cancel)
    {
        var assignments = await ReadDirectoryItemsAsync(SourceItemType.DirectoryRoleAssignment, cancel).ConfigureAwait(false);
        var eligibilities = await ReadDirectoryItemsAsync(SourceItemType.DirectoryRoleEligibilitySchedule, cancel).ConfigureAwait(false);
        var scopedMembers = await ReadDirectoryItemsAsync(SourceItemType.DirectoryAdministrativeUnitScopedRoleMembers, cancel).ConfigureAwait(false);

        if (!_restoreRoleAssignments)
        {
            var count = assignments.Count + eligibilities.Count + scopedMembers.Sum(x => x.Content is JsonArray array ? array.Count : 0);
            if (count > 0)
                Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryRoleAssignmentsSkipped", null, $"{count} role assignments were not restored, as they grant privileges that may have been removed on purpose. Set --{OptionsHelper.OFFICE_DIRECTORY_RESTORE_ROLE_ASSIGNMENTS_OPTION} to restore them.");

            foreach (var item in assignments.Concat(eligibilities).Concat(scopedMembers))
                CompleteDirectoryItem(item.Path);
            return;
        }

        foreach (var item in assignments)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var path = $"{V1}/roleManagement/directory/roleAssignments";
                if (await DirectoryRestoreApi.TryGetAsync($"{path}/{Uri.EscapeDataString(item.Id)}", cancel).ConfigureAwait(false) == null)
                {
                    var body = BuildDirectoryRoleAssignment(item.Content.AsObject());
                    try
                    {
                        await SendDirectoryRequestAsync(HttpMethod.Post, path, body, [DirectoryString(body["principalId"]) ?? ""], cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsAlreadyExists(ex))
                    {
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryRoleAssignmentFailed", ex, $"Failed to restore the role assignment {item.Id}");
            }
        }

        foreach (var item in eligibilities)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var schedule = item.Content.AsObject();
                var expiration = schedule["scheduleInfo"]?["expiration"] as JsonObject;
                var expired = DateTimeOffset.TryParse(DirectoryString(expiration?["endDateTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end) && end <= DateTimeOffset.UtcNow;

                if (!expired && await DirectoryRestoreApi.TryGetAsync($"{V1}/roleManagement/directory/roleEligibilitySchedules/{Uri.EscapeDataString(item.Id)}", cancel).ConfigureAwait(false) == null)
                {
                    var body = BuildDirectoryRoleAssignment(schedule);
                    body["action"] = "adminAssign";
                    body["justification"] = "Restored from backup";
                    body["scheduleInfo"] = new JsonObject
                    {
                        ["startDateTime"] = DateTimeOffset.UtcNow.ToGraphTimeString(),
                        ["expiration"] = expiration == null ? new JsonObject { ["type"] = "noExpiration" } : CleanDirectoryValue(expiration)
                    };

                    try
                    {
                        await SendDirectoryRequestAsync(HttpMethod.Post, $"{V1}/roleManagement/directory/roleEligibilityScheduleRequests", body, [DirectoryString(body["principalId"]) ?? ""], cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsAlreadyExists(ex))
                    {
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryRoleEligibilityFailed", ex, $"Failed to restore the eligible role assignment {item.Id}");
            }
        }

        foreach (var item in scopedMembers)
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                if (item.Content is JsonArray members && members.Count > 0)
                {
                    var unitId = MapDirectoryId(item.Id);
                    var path = $"{V1}/directory/administrativeUnits/{Uri.EscapeDataString(unitId)}/scopedRoleMembers";

                    var present = new HashSet<(string, string)>();
                    if (!_createdDirectoryIds.ContainsKey(unitId))
                        foreach (var existing in await DirectoryRestoreApi.ListAsync(path, cancel).ConfigureAwait(false))
                            if (existing.TryGetProperty("roleMemberInfo", out var info))
                                present.Add(((DirectoryJson.GetString(existing, "roleId") ?? "").ToLowerInvariant(), (DirectoryJson.GetString(info, "id") ?? "").ToLowerInvariant()));

                    foreach (var member in members.OfType<JsonObject>())
                    {
                        var roleId = DirectoryString(member["roleId"]);
                        var memberId = DirectoryString(member["roleMemberInfo"]?["id"]) is { } backupMemberId ? MapDirectoryId(backupMemberId) : null;
                        if (roleId == null || memberId == null || !present.Add((roleId.ToLowerInvariant(), memberId.ToLowerInvariant())))
                            continue;

                        try
                        {
                            var body = new JsonObject { ["roleId"] = roleId, ["roleMemberInfo"] = new JsonObject { ["id"] = memberId } };
                            await SendDirectoryRequestAsync(HttpMethod.Post, path, body, [unitId, memberId], cancel).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsAlreadyExists(ex))
                        {
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryScopedRoleMemberFailed", ex, $"Failed to give {memberId} the role {roleId} in the administrative unit {unitId}");
                        }
                    }
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryScopedRoleMembersFailed", ex, $"Failed to restore {item.Path}");
            }
        }
    }

    /// <summary>
    /// Builds the principal, role and scope of a role assignment from the backup.
    /// </summary>
    private JsonObject BuildDirectoryRoleAssignment(JsonObject assignment)
    {
        var body = PickDirectoryProperties(assignment, ["principalId", "roleDefinitionId"]);
        body["directoryScopeId"] = MapDirectoryScope(DirectoryString(assignment["directoryScopeId"]) ?? "/");
        return body;
    }

    /// <summary>
    /// Builds the body that creates or updates an object whose properties are all its own,
    /// leaving out the ones the service sets.
    /// </summary>
    private JsonObject BuildDirectoryBody(JsonObject source, params string[] readOnlyProperties)
    {
        var body = (JsonObject)CleanDirectoryValue(source);
        body.Remove("id");
        body.Remove("createdDateTime");
        body.Remove("modifiedDateTime");
        foreach (var name in readOnlyProperties)
            body.Remove(name);
        return body;
    }

    private async Task RestoreDirectoryNamedLocations(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryNamedLocation, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var location = item.Content.AsObject();
                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/identity/conditionalAccess/namedLocations", $"{BETA_CONDITIONAL_ACCESS_DELETED_ITEMS}/namedLocations", item.Id,
                    _ => BuildDirectoryBody(location),
                    () => BuildDirectoryBody(location),
                    cancel).ConfigureAwait(false);

                if (outcome == DirectoryRestoreOutcome.Created)
                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryNamedLocationCreated", null, $"The named location {item.Name} was created again and has the new ID {targetId}.");

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryNamedLocationFailed", ex, $"Failed to restore the named location {item.Name}");
            }
        }
    }

    private async Task RestoreDirectoryAuthenticationStrengths(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryAuthenticationStrength, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var strength = item.Content.AsObject();

                // The built-in strengths are the same in every tenant and cannot be changed
                if (!string.Equals(DirectoryString(strength["policyType"]), "builtIn", StringComparison.OrdinalIgnoreCase))
                {
                    var path = $"{V1}/policies/authenticationStrengthPolicies";
                    var (outcome, targetId) = await RestoreDirectoryObjectAsync(path, null, item.Id,
                        _ => PickDirectoryProperties(strength, ["description", "displayName"]),
                        () => PickDirectoryProperties(strength, ["allowedCombinations", "description", "displayName"]),
                        cancel).ConfigureAwait(false);

                    // The combinations of an existing strength are changed with an action of their own
                    if (outcome == DirectoryRestoreOutcome.Existing && !_ignoreExisting && strength["allowedCombinations"] is JsonArray)
                        await DirectoryRestoreApi.SendAsync(HttpMethod.Post, $"{path}/{Uri.EscapeDataString(item.Id)}/updateAllowedCombinations", PickDirectoryProperties(strength, ["allowedCombinations"]), cancel).ConfigureAwait(false);

                    if (outcome == DirectoryRestoreOutcome.Created)
                        Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryAuthenticationStrengthCreated", null, $"The authentication strength {item.Name} was created again and has the new ID {targetId}.");
                }

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryAuthenticationStrengthFailed", ex, $"Failed to restore the authentication strength {item.Name}");
            }
        }
    }

    private async Task RestoreDirectoryAuthenticationContexts(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryAuthenticationContext, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                // An authentication context has a fixed ID (c1 to c99), and updating one that does not exist creates it
                var path = $"{V1}/identity/conditionalAccess/authenticationContextClassReferences/{Uri.EscapeDataString(item.Id)}";
                if (!_ignoreExisting || await DirectoryRestoreApi.TryGetAsync(path, cancel).ConfigureAwait(false) == null)
                    await DirectoryRestoreApi.SendAsync(HttpMethod.Patch, path, PickDirectoryProperties(item.Content.AsObject(), ["description", "displayName", "isAvailable"]), cancel).ConfigureAwait(false);

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryAuthenticationContextFailed", ex, $"Failed to restore the authentication context {item.Name}");
            }
        }
    }

    private const string CONDITIONAL_ACCESS_ENABLED = "enabled";
    private const string CONDITIONAL_ACCESS_REPORT_ONLY = "enabledForReportingButNotEnabled";

    /// <summary>
    /// Builds the body that creates or updates a Conditional Access policy.
    /// </summary>
    /// <param name="policy">The policy from the backup.</param>
    /// <param name="outcome">How the policy ended up in the target, or <see cref="DirectoryRestoreOutcome.Created"/> if it is about to be created.</param>
    /// <param name="reportOnly">Set if an enabled policy was changed to report-only.</param>
    /// <returns>The body.</returns>
    private JsonObject BuildDirectoryConditionalAccessPolicy(JsonObject policy, DirectoryRestoreOutcome outcome, out bool reportOnly)
    {
        reportOnly = false;
        var body = PickDirectoryProperties(policy, ["conditions", "displayName", "grantControls", "sessionControls", "state"]);

        // The strength is returned in full and referred to by its ID
        if (body["grantControls"] is JsonObject grantControls && DirectoryString(grantControls["authenticationStrength"]?["id"]) is { } strengthId)
            grantControls["authenticationStrength"] = new JsonObject { ["id"] = strengthId };

        if (!_keepConditionalAccessState)
        {
            // A policy that is in place keeps the state it has now: switching an enforced
            // policy to report-only would open the tenant up. A policy that comes back does
            // so in report-only mode: it may refer to accounts and locations that have
            // changed since, and enforcing it unseen can lock every user out.
            if (outcome == DirectoryRestoreOutcome.Existing)
                body.Remove("state");
            else if (DirectoryString(body["state"]) == CONDITIONAL_ACCESS_ENABLED)
            {
                body["state"] = CONDITIONAL_ACCESS_REPORT_ONLY;
                reportOnly = true;
            }
        }

        return body;
    }

    private async Task RestoreDirectoryConditionalAccessPolicies(CancellationToken cancel)
    {
        foreach (var item in await ReadDirectoryItemsAsync(SourceItemType.DirectoryConditionalAccessPolicy, cancel).ConfigureAwait(false))
        {
            if (cancel.IsCancellationRequested)
                break;

            try
            {
                var policy = item.Content.AsObject();
                var reportOnly = false;

                var (outcome, targetId) = await RestoreDirectoryObjectAsync($"{V1}/identity/conditionalAccess/policies", $"{BETA_CONDITIONAL_ACCESS_DELETED_ITEMS}/policies", item.Id,
                    current => BuildDirectoryConditionalAccessPolicy(policy, current, out reportOnly),
                    () => BuildDirectoryConditionalAccessPolicy(policy, DirectoryRestoreOutcome.Created, out reportOnly),
                    cancel).ConfigureAwait(false);

                if (outcome == DirectoryRestoreOutcome.Created)
                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryConditionalAccessPolicyCreated", null, $"The Conditional Access policy {item.Name} was created again and has the new ID {targetId}.");

                if (reportOnly)
                    Log.WriteWarningMessage(LOGTAG, "RestoreDirectoryConditionalAccessPolicyReportOnly", null, $"The Conditional Access policy {item.Name} was enabled in the backup and is restored in report-only mode. Review it and enable it, or set --{OptionsHelper.OFFICE_DIRECTORY_KEEP_CONDITIONAL_ACCESS_STATE_OPTION} to restore policies with their original state.");

                CompleteDirectoryItem(item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteErrorMessage(LOGTAG, "RestoreDirectoryConditionalAccessPolicyFailed", ex, $"Failed to restore the Conditional Access policy {item.Name}");
            }
        }
    }
}
