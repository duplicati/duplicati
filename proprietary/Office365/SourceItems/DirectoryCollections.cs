// Copyright (c) 2026 Duplicati Inc. All rights reserved.

namespace Duplicati.Proprietary.Office365.SourceItems;

/// <summary>
/// The parts of the Microsoft Entra ID directory that can be included in the backup.
/// </summary>
[Flags]
internal enum Office365DirectoryType
{
    /// <summary>The organization, its domains and its subscribed licenses.</summary>
    Organization = 1,
    /// <summary>Every user account, including guests and unlicensed accounts.</summary>
    Users = 2,
    /// <summary>Every group with its members and owners.</summary>
    Groups = 4,
    /// <summary>The administrative units with their members and scoped role members.</summary>
    AdministrativeUnits = 8,
    /// <summary>Role definitions, role assignments and the Privileged Identity Management schedules and policies.</summary>
    Roles = 16,
    /// <summary>App registrations, service principals, app role assignments and delegated permission grants.</summary>
    Applications = 32,
    /// <summary>Conditional Access policies, named locations, authentication strengths and authentication contexts.</summary>
    ConditionalAccess = 64,
    /// <summary>The tenant-wide policies, such as the authorization and authentication methods policies.</summary>
    Policies = 128,
    /// <summary>The device objects with their registered owners and users.</summary>
    Devices = 256
}

/// <summary>
/// A collection related to a directory object, stored as one file next to the object.
/// </summary>
/// <param name="FileName">The name of the file that holds the collection.</param>
/// <param name="Type">The item type of the file.</param>
/// <param name="UrlTemplate">The URL of the collection, relative to the API version root, with <c>{id}</c> for the object ID.</param>
internal sealed record DirectoryRelation(string FileName, SourceItemType Type, string UrlTemplate);

/// <summary>
/// A collection of directory objects, stored as one folder below the directory root.
/// </summary>
/// <param name="Category">The directory type the collection is included with.</param>
/// <param name="FolderName">The name of the folder that holds the collection.</param>
/// <param name="DisplayName">The name shown for the folder.</param>
/// <param name="ListUrl">The URL that lists the objects, relative to the API version root.</param>
/// <param name="ObjectType">The item type of the file that holds an object.</param>
/// <param name="ObjectFileName">The name of the object file inside a folder per object, or <c>null</c> to store each object as a file named by its ID.</param>
/// <param name="ObjectFolderType">The item type of the folder per object; only used with <paramref name="ObjectFileName"/>.</param>
/// <param name="Relations">The related collections stored next to each object; only used with <paramref name="ObjectFileName"/>.</param>
/// <param name="VolatileProperties">Properties that change without the object being changed, and are left out so that an unchanged object is stored as unchanged.</param>
internal sealed record DirectoryCollection(
    Office365DirectoryType Category,
    string FolderName,
    string DisplayName,
    string ListUrl,
    SourceItemType ObjectType,
    string? ObjectFileName,
    SourceItemType ObjectFolderType,
    IReadOnlyList<DirectoryRelation> Relations,
    IReadOnlyList<string> VolatileProperties);

/// <summary>
/// A tenant-wide policy, or a small collection of them, stored as one file in the policies folder.
/// </summary>
/// <param name="Name">The name of the policy, which is also the file name without the extension.</param>
/// <param name="Url">The URL of the policy, relative to the API version root.</param>
/// <param name="IsCollection">Whether the URL lists a collection rather than returning a single policy.</param>
internal sealed record DirectoryPolicyDefinition(string Name, string Url, bool IsCollection);

/// <summary>
/// The directory collections that are backed up.
/// </summary>
internal static class DirectoryCollections
{
    /// <summary>
    /// The properties read for the members of a collection of mixed directory objects. The
    /// names are for the reader of an exported file, and for finding an object that was
    /// created again outside of a restore; only the ID is used to restore a reference.
    /// </summary>
    private const string REFERENCE_SELECT = "$select=id,displayName,userPrincipalName";

    /// <summary>
    /// The user properties that are backed up. The default property set of a user leaves
    /// most of these out, so they are listed. Left out on purpose are the properties that
    /// cannot be read in a list request (those stored in SharePoint, such as aboutMe), those
    /// that need a permission of their own (signInActivity, customSecurityAttributes), those
    /// derived from the licenses (assignedPlans, provisionedPlans), and those that change
    /// without the account being changed (onPremisesLastSyncDateTime).
    /// </summary>
    private const string USER_SELECT =
        "accountEnabled,ageGroup,assignedLicenses,businessPhones,city,companyName,consentProvidedForMinor,country," +
        "createdDateTime,creationType,department,displayName,employeeHireDate,employeeId,employeeOrgData,employeeType," +
        "externalUserState,faxNumber,givenName,id,identities,imAddresses,jobTitle,legalAgeGroupClassification," +
        "licenseAssignmentStates,mail,mailNickname,mobilePhone,officeLocation,onPremisesDistinguishedName," +
        "onPremisesDomainName,onPremisesExtensionAttributes,onPremisesImmutableId,onPremisesSamAccountName," +
        "onPremisesSecurityIdentifier,onPremisesSyncEnabled,onPremisesUserPrincipalName,otherMails,passwordPolicies," +
        "postalCode,preferredDataLocation,preferredLanguage,proxyAddresses,securityIdentifier,showInAddressList,state," +
        "streetAddress,surname,usageLocation,userPrincipalName,userType";

    /// <summary>
    /// The group properties that are backed up. The assigned licenses are not part of the
    /// default property set, and the renewal and synchronization times are left out as they
    /// change without the group being changed.
    /// </summary>
    private const string GROUP_SELECT =
        "assignedLicenses,classification,createdDateTime,description,displayName,expirationDateTime,groupTypes,id," +
        "isAssignableToRole,mail,mailEnabled,mailNickname,membershipRule,membershipRuleProcessingState," +
        "onPremisesDomainName,onPremisesNetBiosName,onPremisesSamAccountName,onPremisesSecurityIdentifier," +
        "onPremisesSyncEnabled,preferredDataLocation,preferredLanguage,proxyAddresses,resourceBehaviorOptions," +
        "resourceProvisioningOptions,securityEnabled,securityIdentifier,theme,visibility";

    /// <summary>
    /// The filter the role management policy endpoints require, selecting the policies of the directory roles.
    /// </summary>
    private const string DIRECTORY_ROLE_SCOPE_FILTER = "$filter=scopeId eq '/' and scopeType eq 'DirectoryRole'";

    private static readonly IReadOnlyList<DirectoryRelation> NO_RELATIONS = [];
    private static readonly IReadOnlyList<string> NO_VOLATILE_PROPERTIES = [];

    /// <summary>
    /// Describes a collection whose objects are each stored as a file named by the object ID.
    /// </summary>
    private static DirectoryCollection Files(Office365DirectoryType category, string folderName, string displayName, string listUrl, SourceItemType objectType, IReadOnlyList<string> volatileProperties)
        => new(category, folderName, displayName, listUrl, objectType, null, objectType, NO_RELATIONS, volatileProperties);

    /// <summary>
    /// The collections, in the order they are enumerated.
    /// </summary>
    public static readonly IReadOnlyList<DirectoryCollection> All =
    [
        Files(Office365DirectoryType.Organization, "organization", "Organization", "/organization", SourceItemType.DirectoryOrganization,
            ["onPremisesLastSyncDateTime", "onPremisesLastPasswordSyncDateTime"]),
        Files(Office365DirectoryType.Organization, "domains", "Domains", "/domains", SourceItemType.DirectoryDomain, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Organization, "subscribedSkus", "Subscribed licenses", "/subscribedSkus", SourceItemType.DirectorySubscribedSku, NO_VOLATILE_PROPERTIES),

        // The manager is expanded into the user, which saves a request per user
        new(Office365DirectoryType.Users, "users", "Users",
            $"/users?$select={USER_SELECT}&$expand=manager($select=id)&$top=999",
            SourceItemType.DirectoryUserObject, "user.json", SourceItemType.DirectoryUser,
            NO_RELATIONS, NO_VOLATILE_PROPERTIES),

        new(Office365DirectoryType.Groups, "groups", "Groups",
            $"/groups?$select={GROUP_SELECT}&$top=999",
            SourceItemType.DirectoryGroupObject, "group.json", SourceItemType.DirectoryGroup,
            [
                new("members.json", SourceItemType.DirectoryGroupMembers, $"/groups/{{id}}/members?{REFERENCE_SELECT}&$top=999"),
                new("owners.json", SourceItemType.DirectoryGroupOwners, $"/groups/{{id}}/owners?{REFERENCE_SELECT}"),
            ],
            NO_VOLATILE_PROPERTIES),

        new(Office365DirectoryType.AdministrativeUnits, "administrativeUnits", "Administrative units",
            "/directory/administrativeUnits",
            SourceItemType.DirectoryAdministrativeUnitObject, "administrativeUnit.json", SourceItemType.DirectoryAdministrativeUnit,
            [
                new("members.json", SourceItemType.DirectoryAdministrativeUnitMembers, $"/directory/administrativeUnits/{{id}}/members?{REFERENCE_SELECT}"),
                new("scopedRoleMembers.json", SourceItemType.DirectoryAdministrativeUnitScopedRoleMembers, "/directory/administrativeUnits/{id}/scopedRoleMembers"),
            ],
            NO_VOLATILE_PROPERTIES),

        Files(Office365DirectoryType.Roles, "roleDefinitions", "Role definitions", "/roleManagement/directory/roleDefinitions", SourceItemType.DirectoryRoleDefinition, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Roles, "roleAssignments", "Role assignments", "/roleManagement/directory/roleAssignments", SourceItemType.DirectoryRoleAssignment, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Roles, "roleEligibilitySchedules", "Eligible role assignments", "/roleManagement/directory/roleEligibilitySchedules", SourceItemType.DirectoryRoleEligibilitySchedule, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Roles, "roleAssignmentSchedules", "Scheduled role assignments", "/roleManagement/directory/roleAssignmentSchedules", SourceItemType.DirectoryRoleAssignmentSchedule, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Roles, "roleManagementPolicies", "Role management policies", $"/policies/roleManagementPolicies?{DIRECTORY_ROLE_SCOPE_FILTER}&$expand=rules", SourceItemType.DirectoryRoleManagementPolicy, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Roles, "roleManagementPolicyAssignments", "Role management policy assignments", $"/policies/roleManagementPolicyAssignments?{DIRECTORY_ROLE_SCOPE_FILTER}", SourceItemType.DirectoryRoleManagementPolicyAssignment, NO_VOLATILE_PROPERTIES),

        new(Office365DirectoryType.Applications, "applications", "App registrations",
            "/applications?$top=999",
            SourceItemType.DirectoryApplicationObject, "application.json", SourceItemType.DirectoryApplication,
            [
                new("owners.json", SourceItemType.DirectoryApplicationOwners, $"/applications/{{id}}/owners?{REFERENCE_SELECT}"),
                new("federatedIdentityCredentials.json", SourceItemType.DirectoryApplicationFederatedCredentials, "/applications/{id}/federatedIdentityCredentials"),
            ],
            NO_VOLATILE_PROPERTIES),

        // The assignments to the roles of a service principal cover both the users and
        // groups assigned to an enterprise application and the application permissions
        // granted to other service principals, so the assignments are not read per principal
        new(Office365DirectoryType.Applications, "servicePrincipals", "Service principals",
            "/servicePrincipals?$top=999",
            SourceItemType.DirectoryServicePrincipalObject, "servicePrincipal.json", SourceItemType.DirectoryServicePrincipal,
            [
                new("owners.json", SourceItemType.DirectoryServicePrincipalOwners, $"/servicePrincipals/{{id}}/owners?{REFERENCE_SELECT}"),
                new("appRoleAssignedTo.json", SourceItemType.DirectoryServicePrincipalAppRoleAssignedTo, "/servicePrincipals/{id}/appRoleAssignedTo?$top=999"),
            ],
            NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.Applications, "oauth2PermissionGrants", "Delegated permission grants", "/oauth2PermissionGrants?$top=999", SourceItemType.DirectoryPermissionGrant, NO_VOLATILE_PROPERTIES),

        Files(Office365DirectoryType.ConditionalAccess, "namedLocations", "Named locations", "/identity/conditionalAccess/namedLocations", SourceItemType.DirectoryNamedLocation, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.ConditionalAccess, "authenticationStrengthPolicies", "Authentication strengths", "/policies/authenticationStrengthPolicies", SourceItemType.DirectoryAuthenticationStrength, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.ConditionalAccess, "authenticationContexts", "Authentication contexts", "/identity/conditionalAccess/authenticationContextClassReferences", SourceItemType.DirectoryAuthenticationContext, NO_VOLATILE_PROPERTIES),
        Files(Office365DirectoryType.ConditionalAccess, "conditionalAccessPolicies", "Conditional Access policies", "/identity/conditionalAccess/policies", SourceItemType.DirectoryConditionalAccessPolicy, NO_VOLATILE_PROPERTIES),

        new(Office365DirectoryType.Devices, "devices", "Devices",
            "/devices?$top=999",
            SourceItemType.DirectoryDeviceObject, "device.json", SourceItemType.DirectoryDevice,
            [
                new("registeredOwners.json", SourceItemType.DirectoryDeviceOwners, $"/devices/{{id}}/registeredOwners?{REFERENCE_SELECT}"),
                new("registeredUsers.json", SourceItemType.DirectoryDeviceUsers, $"/devices/{{id}}/registeredUsers?{REFERENCE_SELECT}"),
            ],
            // A device reports in constantly; storing the time of that would make every device change in every backup
            ["approximateLastSignInDateTime", "onPremisesLastSyncDateTime"]),
    ];

    /// <summary>
    /// The name of the folder that holds the tenant-wide policies.
    /// </summary>
    public const string POLICIES_FOLDER_NAME = "policies";

    /// <summary>
    /// The tenant-wide policies. They are stored for reference and are not restored.
    /// </summary>
    public static readonly IReadOnlyList<DirectoryPolicyDefinition> Policies =
    [
        new("authorizationPolicy", "/policies/authorizationPolicy", false),
        new("authenticationMethodsPolicy", "/policies/authenticationMethodsPolicy", false),
        new("authenticationFlowsPolicy", "/policies/authenticationFlowsPolicy", false),
        new("identitySecurityDefaultsEnforcementPolicy", "/policies/identitySecurityDefaultsEnforcementPolicy", false),
        new("adminConsentRequestPolicy", "/policies/adminConsentRequestPolicy", false),
        new("crossTenantAccessPolicy", "/policies/crossTenantAccessPolicy", false),
        new("crossTenantAccessPolicyDefault", "/policies/crossTenantAccessPolicy/default", false),
        new("crossTenantAccessPolicyPartners", "/policies/crossTenantAccessPolicy/partners", true),
        new("defaultAppManagementPolicy", "/policies/defaultAppManagementPolicy", false),
        new("appManagementPolicies", "/policies/appManagementPolicies", true),
        new("permissionGrantPolicies", "/policies/permissionGrantPolicies", true),
        new("tokenLifetimePolicies", "/policies/tokenLifetimePolicies", true),
        new("tokenIssuancePolicies", "/policies/tokenIssuancePolicies", true),
        new("claimsMappingPolicies", "/policies/claimsMappingPolicies", true),
        new("homeRealmDiscoveryPolicies", "/policies/homeRealmDiscoveryPolicies", true),
        new("activityBasedTimeoutPolicies", "/policies/activityBasedTimeoutPolicies", true),
        new("featureRolloutPolicies", "/policies/featureRolloutPolicies", true),
        new("groupSettings", "/groupSettings", true),
    ];
}
