// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using Duplicati.Library.Localization.Short;

namespace Duplicati.Proprietary.Office365;

internal static class Strings
{
    public static string ProviderDisplayName => LC.L("Microsoft 365 Provider");

    public static string ProviderDescription => LC.L(
        "Expose Microsoft 365 content through a virtual folder structure organized by content type and internal structure.");

    public static string PstProviderDisplayName => LC.L("Microsoft 365 mailbox to Outlook data file");

    public static string PstProviderDescription => LC.L(
        "Restores the mail, calendars, contacts and tasks from a Microsoft 365 backup into an Outlook data file (.pst), without needing a tenant to restore to. Other items are skipped.");

    public static string PstRestoreMissingPath(string key) => LC.L($"The path of the Outlook data file to write is missing. Use the format: {key}://path/to/file.pst");
    public static string PstRestoreFolderMissing(string folder) => LC.L($"The folder to write the Outlook data file to does not exist: {folder}");
    public static string PstRestoreTargetIsFolder(string path) => LC.L($"The Outlook data file path is an existing folder: {path}");
    public static string PstRestoreTargetExists(string path, string optionName) => LC.L($"The Outlook data file already exists: {path}. Use the option --{optionName} to replace it.");

    public static string WebModuleDisplayName => LC.L("Microsoft 365 Web Module");
    public static string WebModuleDescription => LC.L("Provides a web API for managing Microsoft 365 backups.");

    public static string MissingAccessToken => LC.L("An OAuth access token is required for this workspace backend.");
    public static string InvalidRestoreTargetType(string? type) => LC.L($"Invalid restore target type: {type}");

    public static string MetadataStorageNotEnabled(string optionname) => LC.L(
        $"Storing metadata content in the database must be enabled to use the Microsoft 365 source provider. Use the option: --{optionname}");

    public static string RestoreTargetMissingOverwriteOption(string originalOptionName, string alternateOptionName) => LC.L($"The Office365 restore target must have the --{originalOptionName} option set to true. Use the provider specific option --{alternateOptionName} to avoid overwriting existing items.");


    public static string MissingTenantId => LC.L("A tenant ID must be supplied to query the Microsoft 365 Management API.");

    public static string OfficeTenantOptionShort => LC.L("Azure AD tenant identifier.");

    public static string OfficeTenantOptionLong => LC.L("The tenant GUID used when calling the Microsoft 365 Management Activity APIs.");

    public static string OfficeClientOptionShort => LC.L("Azure application (client) ID.");

    public static string OfficeClientOptionLong => LC.L("Client identifier used for OAuth2 client credential flow against the Microsoft 365 Management API.");

    public static string OfficeSecretOptionShort => LC.L("Azure application client secret.");

    public static string OfficeSecretOptionLong => LC.L("Client secret used for OAuth2 client credential flow against the Microsoft 365 Management API.");

    public static string OfficeCertificatePathOptionShort => LC.L("Path to the PKCS12 certificate file.");
    public static string OfficeCertificatePathOptionLong => LC.L("Path to the PKCS12 certificate file used for OAuth2 client credential flow against the Microsoft 365 Management API.");

    public static string OfficeCertificatePasswordOptionShort => LC.L("Password for the certificate file.");
    public static string OfficeCertificatePasswordOptionLong => LC.L("Password for the PKCS12 certificate file used for OAuth2 client credential flow against the Microsoft 365 Management API.");

    public static string OfficeGraphBaseOptionShort => LC.L("Microsoft Graph base URL.");

    public static string OfficeGraphBaseOptionLong => LC.L("Base URL for Microsoft Graph if targeting a sovereign cloud.");

    public static string OfficeIgnoreExistingOptionShort => LC.L("Ignore existing items.");
    public static string OfficeIgnoreExistingOptionLong => LC.L("If set, existing items in the destination will not be overwritten.");

    public static string OfficeScopeOptionShort => LC.L("Microsoft Graph API scope.");
    public static string OfficeScopeOptionLong => LC.L("The scope to use when requesting an access token for the Microsoft Graph API.");

    public static string WebModuleOperationShort => LC.L("The operation to perform.");
    public static string WebModuleOperationLong => LC.L("The operation that the web module should perform.");

    public static string WebModuleURLShort => LC.L("The Microsoft 365 URL.");
    public static string WebModuleURLLong => LC.L("The Microsoft 365 URL to the destination.");

    public static string WebModulePathShort => LC.L("The path within the Microsoft 365 destination.");
    public static string WebModulePathLong => LC.L("The path within the Microsoft 365 destination to list.");

    public static string OfficeExcludeSystemLibrariesShort => LC.L("Exclude SharePoint system libraries.");
    public static string OfficeExcludeSystemLibrariesLong => LC.L("If set, document libraries that SharePoint marks as system libraries (such as the Web Part Gallery, Master Page Gallery, Style Library and Site Pages) are left out of site and group file backups. These hold SharePoint internals rather than user documents.");

    public static string OfficeIncludedRootTypesShort => LC.L("Included root types.");
    public static string OfficeIncludedRootTypesLong => LC.L("The root types to include in the backup (e.g. Users, Groups, Sites). The Directory root type holds the Microsoft Entra ID configuration and is not included by default, as reading it requires the Directory.Read.All, Policy.Read.All, Policy.Read.PermissionGrant and RoleManagement.Read.Directory application permissions.");

    public static string OfficeIncludedDirectoryTypesShort => LC.L("Included directory types.");
    public static string OfficeIncludedDirectoryTypesLong => LC.L("The parts of the Microsoft Entra ID directory to include in the backup when the Directory root type is included (e.g. Users, Groups, Roles, Applications, ConditionalAccess). Defaults to all.");

    public static string OfficeDirectoryKeepConditionalAccessStateShort => LC.L("Restore Conditional Access policies with their original state.");
    public static string OfficeDirectoryKeepConditionalAccessStateLong => LC.L("By default a Conditional Access policy that the restore has to create or bring back from the deleted items is left in report-only mode, as a policy that refers to accounts or locations that have since changed can lock every user out of the tenant. Set this option to restore such policies with the state they had in the backup. A policy that still exists keeps its current state unless this option is set.");

    public static string OfficeDirectoryRestoreRoleAssignmentsShort => LC.L("Restore directory role assignments.");
    public static string OfficeDirectoryRestoreRoleAssignmentsLong => LC.L("By default the restore does not create directory role assignments, eligible role assignments or administrative unit scoped role members, as doing so grants privileges that may have been removed on purpose since the backup was made. Set this option to restore them.");

    public static string DirectoryCollectionNotLicensed(string name, string message) => LC.L($"The directory collection \"{name}\" is not available with the licenses of the tenant and is left out of the backup: {message}");
    public static string DirectoryCollectionNotReadable(string name, string message) => LC.L($"The directory collection \"{name}\" could not be read and is left out of the backup: {message}");

    public static string OfficeIncludedUserTypesShort => LC.L("Included user types.");
    public static string OfficeIncludedUserTypesLong => LC.L("The user types to include in the backup (e.g. Mailbox, Calendar, Contacts).");

    public static string OfficeIncludedGroupTypesShort => LC.L("Included group types.");
    public static string OfficeIncludedGroupTypesLong => LC.L("The group types to include in the backup (e.g. Mailbox, Files, Teams). Group calendars are not supported with application permissions.");

    public static string OfficeIncludedUserClassificationsShort => LC.L("Included user classifications.");
    public static string OfficeIncludedUserClassificationsLong => LC.L("The user classifications to include in the backup: Licensed, Unlicensed, SharedMailboxWithStorage, SharedMailboxWithoutStorage. Defaults to all.");

    public static string OfficeIncludedGroupClassificationsShort => LC.L("Included group classifications.");
    public static string OfficeIncludedGroupClassificationsLong => LC.L("The group classifications to include in the backup: Unified (Microsoft 365 groups), NotUnified (security groups and distribution lists). Defaults to all.");

    public static string OfficeIncludedSiteClassificationsShort => LC.L("Included site classifications.");
    public static string OfficeDisableMailDeltaShort => LC.L("Do not track mailbox changes between backups.");
    public static string OfficeDisableMailDeltaLong => LC.L("By default mail folders are listed with the Microsoft Graph delta query, storing a delta token per folder with each backup, so that later backups list only the messages that were created, changed or removed since the previous backup and carry the rest forward from it. The first backup, the first backup after the local database is recreated, and the backup after one that was stopped still list every folder in full, and the file count shown while the backup runs is that of the previous backup. Set this option to list every folder in full on every backup instead.");
    public static string OfficeDisableDriveDeltaShort => LC.L("Do not track document library changes between backups.");
    public static string OfficeDisableDriveDeltaLong => LC.L("By default SharePoint and group document libraries are listed with the Microsoft Graph delta query, storing a delta token and a folder map per library with each backup, so that later backups list only the items that were created, changed, moved or removed since the previous backup and carry the rest forward from it, replacing the request per folder with a few requests per library. The first backup, the first backup after the local database is recreated, and the backup after one that was stopped still walk every library in full, and the file count shown while the backup runs is that of the previous backup. Set this option to walk every library in full on every backup instead.");
    public static string OfficeDriveDeltaMaxItemsShort => LC.L("Maximum number of changes to read from a library delta.");
    public static string OfficeDriveDeltaMaxItemsLong => LC.L("The delta changes of a document library are held in memory while the backup resolves their paths. If a library reports more changes than this, for instance after a migration, the changes are discarded and the library is walked in full instead.");

    public static string OfficeIncludedSiteClassificationsLong => LC.L("The site classifications to include in the backup: Group, PersonalLicensedUser, PersonalUnlicensedUser, Other. Defaults to all. Personal is accepted as a shorthand for both PersonalLicensedUser and PersonalUnlicensedUser.");

    public static string UnlicensedUserLookupFailed => LC.L("Failed to list the user accounts in the tenant. Personal sites belonging to a user without an assigned Microsoft 365 license cannot be identified and will consume a license seat. Reading this requires the User.Read.All application permission.");

    public static string UnlicensedUserLookupIncomplete(int listed) => LC.L($"The list of user accounts in the tenant is incomplete; only {listed} accounts without an assigned Microsoft 365 license could be read. Personal sites belonging to the remaining unlicensed users cannot be identified and will consume a license seat.");

    public static string LicenseWarning(SourceItems.Office365MetaType type, int approved) => LC.L($"Licensed Microsoft 365 feature seats exceeded for {type} ({approved}). Some items will not be backed up, and some folders may be empty.");

    public static string TestLicenseWarning => LC.L("No license for Microsoft 365 was found, so this job used the test license. The test license is for evaluation only and limits how many users, groups and sites are backed up.");

    public static string UserLicenseStateUnavailable(string userId) => LC.L($"The assigned licenses of the user account {userId} could not be read, so it cannot be determined whether the account consumes a license seat. The account is counted as consuming a seat.");
}
