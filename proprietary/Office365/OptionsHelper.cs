using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using Duplicati.Proprietary.Office365.SourceItems;

namespace Duplicati.Proprietary.Office365;

internal static class OptionsHelper
{
    internal const string ModuleKey = "office365";
    internal const string PstModuleKey = "office365-pst";
    internal const string OFFICE_TENANT_OPTION = "office365-tenant-id";
    internal const string OFFICE_CLIENT_OPTION = "office365-client-id";
    internal const string OFFICE_SECRET_OPTION = "office365-client-secret";
    internal const string OFFICE_CERTIFICATE_PATH_OPTION = "office365-certificate-path";
    internal const string OFFICE_CERTIFICATE_PASSWORD_OPTION = "office365-certificate-password";
    internal const string OFFICE_GRAPH_BASE_OPTION = "office365-graph-base-url";
    internal const string OFFICE_SCOPE_OPTION = "office365-scope";
    internal const string OFFICE_SCOPE_OPTION_DEFAULT = "https://graph.microsoft.com/.default";
    internal const string OFFICE_IGNORE_EXISTING_OPTION = "office365-ignore-existing";
    internal const string OFFICE_INCLUDED_ROOT_TYPES_OPTION = "office365-included-root-types";
    internal const string OFFICE_INCLUDED_USER_TYPES_OPTION = "office365-included-user-types";
    internal const string OFFICE_INCLUDED_GROUP_TYPES_OPTION = "office365-included-group-types";
    internal const string OFFICE_INCLUDED_DIRECTORY_TYPES_OPTION = "office365-included-directory-types";
    internal const string OFFICE_DIRECTORY_KEEP_CONDITIONAL_ACCESS_STATE_OPTION = "office365-directory-keep-conditional-access-state";
    internal const string OFFICE_DIRECTORY_RESTORE_ROLE_ASSIGNMENTS_OPTION = "office365-directory-restore-role-assignments";
    internal const string OFFICE_INCLUDED_USER_CLASSIFICATIONS_OPTION = "office365-included-user-classifications";
    internal const string OFFICE_INCLUDED_GROUP_CLASSIFICATIONS_OPTION = "office365-included-group-classifications";
    internal const string OFFICE_INCLUDED_SITE_CLASSIFICATIONS_OPTION = "office365-included-site-classifications";
    internal const string OFFICE_EXCLUDE_SYSTEM_LIBRARIES_OPTION = "office365-exclude-system-libraries";
    internal const string OFFICE_DISABLE_MAIL_DELTA_OPTION = "office365-disable-mail-delta";
    internal const string OFFICE_DISABLE_DRIVE_DELTA_OPTION = "office365-disable-drive-delta";
    internal const string OFFICE_DRIVE_DELTA_MAX_ITEMS_OPTION = "office365-drive-delta-max-items";

    /// <summary>
    /// The default number of delta changes a document library may report before the backup
    /// gives up on the incremental walk and lists the library in full.
    /// </summary>
    internal const int DEFAULT_DRIVE_DELTA_MAX_ITEMS = 100000;

    /// <summary>
    /// Marks the provider as being used to enumerate items for display rather than to back them
    /// up. In this mode the item metadata includes the classification, which the user interface
    /// needs to pick an icon, and which a backup has no use for. Deliberately not part of
    /// <see cref="SupportedCommands"/>: it is set by the server for its listing endpoints and is
    /// not meant to be configured by the user.
    /// </summary>
    internal const string ENUMERATION_MODE_OPTION = "enumeration-mode";

    /// <summary>
    /// User types that are excluded by default.
    /// To Do and OneNote are opt-in as they are not commonly backed up. Note that the
    /// OneNote API stopped accepting application tokens on March 31st 2025, and the To Do
    /// API rejects application tokens with a bad request; both are reported once per run
    /// and skipped when the API refuses the token.
    /// </summary>
    private static readonly Office365UserType[] DEFAULT_EXCLUDED_USER_TYPES =
    [
        Office365UserType.Tasks,
        Office365UserType.Notes
    ];

    /// <summary>
    /// Group types that are excluded by default.
    /// Group calendars are not supported: the Graph API only allows access to
    /// group calendar events with delegated permissions, and this provider
    /// only uses application permissions. Group OneNote is supported with
    /// application permissions, but is opt-in as it is not commonly backed up.
    /// </summary>
    private static readonly Office365GroupType[] DEFAULT_EXCLUDED_GROUP_TYPES =
    [
        Office365GroupType.Calendar,
        Office365GroupType.Notes
    ];

    /// <summary>
    /// Root types that are excluded by default.
    /// The directory is opt-in: reading it requires application permissions that a
    /// backup of the content roots does not need, so it is not added to existing backups.
    /// </summary>
    private static readonly Office365MetaType[] DEFAULT_EXCLUDED_ROOT_TYPES =
    [
        Office365MetaType.Directory
    ];

    /// <summary>
    /// The default included root types.
    /// </summary>
    private static readonly Office365MetaType[] DEFAULT_INCLUDED_ROOT_TYPES =
        Enum.GetValues<Office365MetaType>()
            .Except(DEFAULT_EXCLUDED_ROOT_TYPES)
            .ToArray();

    /// <summary>
    /// The default included directory types, which is all of them. They only apply when
    /// the directory root type is included.
    /// </summary>
    private static readonly Office365DirectoryType[] DEFAULT_INCLUDED_DIRECTORY_TYPES =
        Enum.GetValues<Office365DirectoryType>()
            .ToArray();

    /// <summary>
    /// The default included group types.
    /// </summary>
    private static readonly Office365GroupType[] DEFAULT_INCLUDED_GROUP_TYPES =
        Enum.GetValues<Office365GroupType>()
            .Except(DEFAULT_EXCLUDED_GROUP_TYPES)
            .ToArray();

    /// <summary>
    /// The default included user types.
    /// </summary>
    private static readonly Office365UserType[] DEFAULT_INCLUDED_USER_TYPES =
        Enum.GetValues<Office365UserType>()
            .Except(DEFAULT_EXCLUDED_USER_TYPES)
            .ToArray();

    /// <summary>
    /// All user classifications, i.e. the default include filter (everything included).
    /// </summary>
    internal static readonly Office365UserClassification ALL_USER_CLASSIFICATIONS =
        Enum.GetValues<Office365UserClassification>().Aggregate((Office365UserClassification)0, (acc, v) => acc | v);

    /// <summary>
    /// All group classifications, i.e. the default include filter (everything included).
    /// </summary>
    internal static readonly Office365GroupClassification ALL_GROUP_CLASSIFICATIONS =
        Enum.GetValues<Office365GroupClassification>().Aggregate((Office365GroupClassification)0, (acc, v) => acc | v);

    /// <summary>
    /// All site classifications, i.e. the default include filter (everything included).
    /// </summary>
    internal static readonly Office365SiteClassification ALL_SITE_CLASSIFICATIONS =
        Enum.GetValues<Office365SiteClassification>().Aggregate((Office365SiteClassification)0, (acc, v) => acc | v);

    /// <summary>
    /// The names of the individual site classifications, i.e. every name except the aliases that
    /// combine several of them. Used as the advertised default so that it lists each
    /// classification exactly once. The aliases remain valid input, and therefore remain part of
    /// the valid values, so that a stored configuration that uses one keeps validating.
    /// </summary>
    private static readonly string[] INDIVIDUAL_SITE_CLASSIFICATION_NAMES =
        Enum.GetValues<Office365SiteClassification>()
            .Where(v => System.Numerics.BitOperations.PopCount((uint)v) == 1)
            .Select(v => v.ToString())
            .ToArray();

    internal const string DEFAULT_GRAPH_BASE_URL = "https://graph.microsoft.com";

    internal sealed record ParsedOptions(
        string TenantId,
        AuthOptionsHelper.AuthOptions AuthOptions,
        string GraphBaseUrl,
        string? CertificatePath,
        string? CertificatePassword,
        string Scope,
        Office365MetaType[] IncludedRootTypes,
        Office365UserType[] IncludedUserTypes,
        Office365GroupType[] IncludedGroupTypes,
        Office365DirectoryType[] IncludedDirectoryTypes,
        Office365UserClassification IncludedUserClassifications,
        Office365GroupClassification IncludedGroupClassifications,
        Office365SiteClassification IncludedSiteClassifications,
        bool EnumerationMode,
        bool ExcludeSystemLibraries,
        string MachineId,
        bool MailDelta,
        bool DriveDelta,
        int DriveDeltaMaxItems
    );

    internal static ParsedOptions ParseAndValidateOptions(string url, Dictionary<string, string?> options)
    {
        var uri = new Library.Utility.RelaxedUri(url);
        var _authOptions = AuthOptionsHelper.ParseWithAlias(options, uri.Username, uri.Password, OFFICE_CLIENT_OPTION, OFFICE_SECRET_OPTION)
            .RequireCredentials();
        var _tenantId = options.GetValueOrDefault(OFFICE_TENANT_OPTION)!;
        if (string.IsNullOrWhiteSpace(_tenantId))
            throw new UserInformationException(Strings.MissingTenantId, "MissingTenantId");

        var _graphBaseUrl = options.GetValueOrDefault(OFFICE_GRAPH_BASE_OPTION) ?? DEFAULT_GRAPH_BASE_URL;
        if (string.IsNullOrWhiteSpace(_graphBaseUrl))
            _graphBaseUrl = DEFAULT_GRAPH_BASE_URL;

        var _certificatePath = options.GetValueOrDefault(OFFICE_CERTIFICATE_PATH_OPTION);
        var _certificatePassword = options.GetValueOrDefault(OFFICE_CERTIFICATE_PASSWORD_OPTION);

        var _scope = options.GetValueOrDefault(OFFICE_SCOPE_OPTION);
        if (string.IsNullOrWhiteSpace(_scope))
            _scope = OFFICE_SCOPE_OPTION_DEFAULT;

        var includedRootTypes = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_ROOT_TYPES_OPTION, (Office365MetaType)DEFAULT_INCLUDED_ROOT_TYPES.Aggregate(0, (acc, type) => acc | (int)type));
        var includedUserTypes = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_USER_TYPES_OPTION, (Office365UserType)DEFAULT_INCLUDED_USER_TYPES.Aggregate(0, (acc, type) => acc | (int)type));
        var includedGroupTypes = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_GROUP_TYPES_OPTION, (Office365GroupType)DEFAULT_INCLUDED_GROUP_TYPES.Aggregate(0, (acc, type) => acc | (int)type));
        var includedDirectoryTypes = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_DIRECTORY_TYPES_OPTION, (Office365DirectoryType)DEFAULT_INCLUDED_DIRECTORY_TYPES.Aggregate(0, (acc, type) => acc | (int)type));

        // Classification include filters default to all classifications included.
        var includedUserClassifications = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_USER_CLASSIFICATIONS_OPTION, ALL_USER_CLASSIFICATIONS);
        var includedGroupClassifications = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_GROUP_CLASSIFICATIONS_OPTION, ALL_GROUP_CLASSIFICATIONS);
        var includedSiteClassifications = Library.Utility.Utility.ParseFlagsOption(options, OFFICE_INCLUDED_SITE_CLASSIFICATIONS_OPTION, ALL_SITE_CLASSIFICATIONS);

        var enumerationMode = Library.Utility.Utility.ParseBoolOption(options, ENUMERATION_MODE_OPTION);
        var excludeSystemLibraries = Library.Utility.Utility.ParseBoolOption(options, OFFICE_EXCLUDE_SYSTEM_LIBRARIES_OPTION);
        var mailDelta = !Library.Utility.Utility.ParseBoolOption(options, OFFICE_DISABLE_MAIL_DELTA_OPTION);
        var driveDelta = !Library.Utility.Utility.ParseBoolOption(options, OFFICE_DISABLE_DRIVE_DELTA_OPTION);
        var driveDeltaMaxItems = Library.Utility.Utility.ParseIntOption(options, OFFICE_DRIVE_DELTA_MAX_ITEMS_OPTION, DEFAULT_DRIVE_DELTA_MAX_ITEMS);
        if (driveDeltaMaxItems <= 0)
            throw new UserInformationException($"The option --{OFFICE_DRIVE_DELTA_MAX_ITEMS_OPTION} must be a positive number", "InvalidDriveDeltaMaxItems");

        // Honor the global "machine-id" option, falling back to the AutoUpdater machine id
        var machineId = options.GetValueOrDefault("machine-id");
        if (string.IsNullOrWhiteSpace(machineId))
            machineId = Library.AutoUpdater.DataFolderManager.GetMachineID();

        return new ParsedOptions(
            TenantId: _tenantId,
            AuthOptions: _authOptions,
            GraphBaseUrl: _graphBaseUrl,
            CertificatePath: _certificatePath,
            CertificatePassword: _certificatePassword,
            Scope: _scope,
            IncludedRootTypes: Enum.GetValues<Office365MetaType>().Where(n => includedRootTypes.HasFlag(n)).ToArray(),
            IncludedUserTypes: Enum.GetValues<Office365UserType>().Where(n => includedUserTypes.HasFlag(n)).ToArray(),
            IncludedGroupTypes: Enum.GetValues<Office365GroupType>().Where(n => includedGroupTypes.HasFlag(n)).ToArray(),
            IncludedDirectoryTypes: Enum.GetValues<Office365DirectoryType>().Where(n => includedDirectoryTypes.HasFlag(n)).ToArray(),
            IncludedUserClassifications: includedUserClassifications,
            IncludedGroupClassifications: includedGroupClassifications,
            IncludedSiteClassifications: includedSiteClassifications,
            EnumerationMode: enumerationMode,
            ExcludeSystemLibraries: excludeSystemLibraries,
            MachineId: machineId,
            MailDelta: mailDelta,
            DriveDelta: driveDelta,
            DriveDeltaMaxItems: driveDeltaMaxItems
        );
    }

    internal static IList<ICommandLineArgument> SupportedCommands =>
    [
        new CommandLineArgument(OFFICE_TENANT_OPTION, CommandLineArgument.ArgumentType.String, Strings.OfficeTenantOptionShort, Strings.OfficeTenantOptionLong),
        new CommandLineArgument(OFFICE_CLIENT_OPTION, CommandLineArgument.ArgumentType.String, Strings.OfficeClientOptionShort, Strings.OfficeClientOptionLong, null, [AuthOptionsHelper.AuthUsernameOption], null),
        new CommandLineArgument(OFFICE_SECRET_OPTION, CommandLineArgument.ArgumentType.Password, Strings.OfficeSecretOptionShort, Strings.OfficeSecretOptionLong, null, [AuthOptionsHelper.AuthPasswordOption], null),
        new CommandLineArgument(OFFICE_CERTIFICATE_PATH_OPTION, CommandLineArgument.ArgumentType.Path, Strings.OfficeCertificatePathOptionShort, Strings.OfficeCertificatePathOptionLong),
        new CommandLineArgument(OFFICE_CERTIFICATE_PASSWORD_OPTION, CommandLineArgument.ArgumentType.Password, Strings.OfficeCertificatePasswordOptionShort, Strings.OfficeCertificatePasswordOptionLong),
        new CommandLineArgument(OFFICE_GRAPH_BASE_OPTION, CommandLineArgument.ArgumentType.String, Strings.OfficeGraphBaseOptionShort, Strings.OfficeGraphBaseOptionLong, DEFAULT_GRAPH_BASE_URL),
        new CommandLineArgument(OFFICE_SCOPE_OPTION, CommandLineArgument.ArgumentType.String, Strings.OfficeScopeOptionShort, Strings.OfficeScopeOptionLong, OFFICE_SCOPE_OPTION_DEFAULT),
        new CommandLineArgument(OFFICE_INCLUDED_ROOT_TYPES_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedRootTypesShort, Strings.OfficeIncludedRootTypesLong, string.Join(",", DEFAULT_INCLUDED_ROOT_TYPES.Select(n => n.ToString()).ToArray()), null, Enum.GetNames<Office365MetaType>()),
        new CommandLineArgument(OFFICE_INCLUDED_USER_TYPES_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedUserTypesShort, Strings.OfficeIncludedUserTypesLong, string.Join(",", DEFAULT_INCLUDED_USER_TYPES.Select(n => n.ToString()).ToArray()), null, Enum.GetNames<Office365UserType>()),
        new CommandLineArgument(OFFICE_INCLUDED_GROUP_TYPES_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedGroupTypesShort, Strings.OfficeIncludedGroupTypesLong, string.Join(",", DEFAULT_INCLUDED_GROUP_TYPES.Select(n => n.ToString()).ToArray()), null, Enum.GetNames<Office365GroupType>()),
        new CommandLineArgument(OFFICE_INCLUDED_DIRECTORY_TYPES_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedDirectoryTypesShort, Strings.OfficeIncludedDirectoryTypesLong, string.Join(",", DEFAULT_INCLUDED_DIRECTORY_TYPES.Select(n => n.ToString()).ToArray()), null, Enum.GetNames<Office365DirectoryType>()),
        new CommandLineArgument(OFFICE_INCLUDED_USER_CLASSIFICATIONS_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedUserClassificationsShort, Strings.OfficeIncludedUserClassificationsLong, string.Join(",", Enum.GetNames<Office365UserClassification>()), null, Enum.GetNames<Office365UserClassification>()),
        new CommandLineArgument(OFFICE_INCLUDED_GROUP_CLASSIFICATIONS_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedGroupClassificationsShort, Strings.OfficeIncludedGroupClassificationsLong, string.Join(",", Enum.GetNames<Office365GroupClassification>()), null, Enum.GetNames<Office365GroupClassification>()),
        new CommandLineArgument(OFFICE_INCLUDED_SITE_CLASSIFICATIONS_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.OfficeIncludedSiteClassificationsShort, Strings.OfficeIncludedSiteClassificationsLong, string.Join(",", INDIVIDUAL_SITE_CLASSIFICATION_NAMES), null, Enum.GetNames<Office365SiteClassification>()),
        new CommandLineArgument(OFFICE_EXCLUDE_SYSTEM_LIBRARIES_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.OfficeExcludeSystemLibrariesShort, Strings.OfficeExcludeSystemLibrariesLong, "false"),
        new CommandLineArgument(OFFICE_DISABLE_MAIL_DELTA_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.OfficeDisableMailDeltaShort, Strings.OfficeDisableMailDeltaLong, "false"),
        new CommandLineArgument(OFFICE_DISABLE_DRIVE_DELTA_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.OfficeDisableDriveDeltaShort, Strings.OfficeDisableDriveDeltaLong, "false"),
        new CommandLineArgument(OFFICE_DRIVE_DELTA_MAX_ITEMS_OPTION, CommandLineArgument.ArgumentType.Integer, Strings.OfficeDriveDeltaMaxItemsShort, Strings.OfficeDriveDeltaMaxItemsLong, DEFAULT_DRIVE_DELTA_MAX_ITEMS.ToString())
    ];
}