// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
using System.Globalization;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Localization;
using Duplicati.Library.Snapshots;
using Duplicati.Library.Utility.Options;
using Duplicati.Library.RestAPI;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Produces system information.
/// </summary>
public class SystemInfoProvider(IApplicationSettings applicationSettings, Connection connection, IUpdateInstallService updateInstallService) : ISystemInfoProvider
{
    /// <summary>
    /// The API extension that signals backups can be enabled and disabled:
    /// the backup "Enabled" field and the "/backup/{id}/enable" and "/backup/{id}/disable" endpoints
    /// </summary>
    public const string BackupEnableDisableExtension = "v1:backup:enable-disable";

    /// <summary>
    /// The API extension that signals the next scheduled run of a backup can be skipped,
    /// with the "/backup/{id}/skip-next-run" endpoint
    /// </summary>
    public const string SkipNextRunExtension = "v1:backup:skip-next-run";

    /// <summary>
    /// The API extension that signals the server pauses in the time windows of the "pause-schedule" server setting
    /// </summary>
    public const string PauseScheduleExtension = "v1:server:pause-schedule";

    /// <summary>
    /// The API extension that signals the server pauses while the connection is metered, with the "pause-on-metered-connection" server setting
    /// </summary>
    public const string PauseOnMeteredConnectionExtension = "v1:server:pause-on-metered-connection";

    /// <summary>
    /// The API extension that signals Sync jobs can keep each run in a dated snapshot folder,
    /// with the "sync-snapshot-folders" and "sync-keep-snapshots" options
    /// </summary>
    public const string SyncSnapshotsExtension = "v1:backup:sync-snapshots";

    /// <summary>
    /// The API extension that signals Sync jobs can be restored: listing versions and folders
    /// and restoring through the same endpoints as a backup restore
    /// </summary>
    public const string SyncRestoreExtension = "v1:backup:sync-restore";

    /// <summary>
    /// The API extension that signals the server has the MCP endpoint, toggled with the
    /// "enable-mcp-server" server setting. It is reported whether the endpoint is on or off,
    /// so a client can offer the switch.
    /// </summary>
    public const string McpServerExtension = "v2:mcp:server";

    /// <summary>
    /// The API extension that signals the server can have a restricted login: the "restricted-login" endpoints,
    /// and the "accessLevel" and "restoreRoots" fields of "auth/status"
    /// </summary>
    public const string RestrictedLoginExtension = "v2:restricted-login";

    /// <summary>
    /// The API extension that signals a backup can be set to run after another backup:
    /// the backup "RunAfterBackupID" and "RunAfterCondition" fields
    /// </summary>
    public const string BackupRunAfterExtension = "v1:backup:run-after";

    /// <summary>
    /// The API extension that signals the server can shut down or restart the computer, or run the script from
    /// the "post-queue-processing-script" server setting, when the task queue has run empty: the "serverstate/queue-completion-action" endpoints and the "QueueCompletionAction" status field.
    /// The extension is reported on every server; the GET endpoint tells which actions the computer allows.
    /// </summary>
    public const string QueueCompletionActionExtension = "v1:serverstate:queue-completion-action";
    /// <summary>
    /// The API extension that signals a restore can be downloaded by the browser: the restore "download" field,
    /// the "restore:download:{id}" notification action and the "/restore-download/{id}" endpoint.
    /// It is not reported when the "webservice-disable-restore-download" option turns the feature off.
    /// </summary>
    public const string RestoreDownloadExtension = "v1:backup:restore-download";

    /// <summary>
    /// The API extension that signals files and folders below the selected paths can be left out with filters
    /// prefixed with plus or minus, in a restore and in a purge: the "filters" field of the restore, and the "Paths"
    /// field of "POST /api/v2/backup/purge-files", with which its "Filters" field has this meaning
    /// </summary>
    public const string SelectionFiltersExtension = "v1:backup:selection-filters";

    /// <summary>
    /// The API extension that signals the temporary backups, such as those made for a direct restore,
    /// can be listed with "GET /backups/temporary"
    /// </summary>
    public const string TemporaryBackupListExtension = "v1:backups:temporary";

    /// <summary>
    /// The API extension that signals the status reports the result of the last update check:
    /// the "UpdateCheckFinished" status field, when the check finished, and the "UpdateCheckError" status field,
    /// why the check could not be done, or null when it was done
    /// </summary>
    public const string UpdateCheckErrorExtension = "v1:serverstate:update-check-error";

    /// <summary>
    /// The API extension that signals the "auto-install-updates" server setting: when it is "true",
    /// an update found by the update check is installed without asking, once no task is running
    /// </summary>
    public const string AutoInstallUpdatesExtension = "v1:updates:auto-install";

    /// <summary>
    /// The API extension that signals the server can be restarted with <c>POST /serverstate/restart</c>;
    /// the system info says if it is possible on this installation ("RestartSupported")
    /// </summary>
    public const string ServerRestartExtension = "v1:serverstate:restart";
    
    /// <summary>
    /// The API extension that signals exported configuration files carry the global advanced options
    /// in the "GlobalSettings" field, and that the import takes "global_options" to ignore, merge or apply them
    /// </summary>
    public const string ExportGlobalSettingsExtension = "v1:backup:export-global-settings";

    /// <summary>
    /// The API extension that signals the import takes "keep_database_path", to keep using the local
    /// database named in the configuration file
    /// </summary>
    public const string ImportKeepDatabasePathExtension = "v1:backup:import-keep-database-path";

    /// <summary>
    /// The API extension for exporting a backup configuration as a file with a POST request,
    /// where the passphrase is in the request body and not in the address
    /// </summary>
    public const string ExportPostExtension = "v1:backup:export-post";

    /// <summary>
    /// The API extension that signals "GET /backup/{id}/files?all-versions=true" lists the sizes of a file in
    /// the order of the listed versions: "Sizes[i]" is the size in the version "Filesets[i]", and a version
    /// without the file has a size of -1. Before #8073 the sizes could come in another order. A server that
    /// gets this extension in a backport must also get the change of #8073, or it reports the extension with
    /// sizes in the wrong versions.
    /// </summary>
    public const string FileVersionsExtension = "v1:backup:file-versions";

    /// <summary>
    /// The API extension that signals "GET /backup/{id}/combined-log": the log of a backup together with
    /// the entries of the server log for that backup, the newest first, each with its source (#1152)
    /// </summary>
    public const string CombinedLogExtension = "v1:backup:combined-log";
    /// <summary>
    /// The API extension that signals stopping or aborting a task that waits in the queue, with
    /// "/task/{id}/stop" or "/task/{id}/abort", removes it from the queue
    /// </summary>
    public const string RemoveWaitingTaskExtension = "v1:task:remove-waiting";

    /// <summary>
    /// The API extension that signals "POST /task/{id}/move?position=N" moves a task that waits in the
    /// queue to another place, where 0 runs next (#3710)
    /// </summary>
    public const string MoveWaitingTaskExtension = "v1:task:move-waiting";

    /// <summary>
    /// The API extension that signals "POST /api/v2/backup/list-folder" with no path and "PageRoots: true"
    /// splits the root list into pages by "PageSize" and "Page", like the contents of a folder. Without
    /// "PageRoots", or with a "PageSize" of 0, all the roots come on one page as before
    /// </summary>
    public const string ListFolderRootPagingExtension = "v2:backup:list-folder-root-paging";

    /// <summary>
    /// The API extension that signals the "console-control-level" server setting: how much a connected console
    /// may do, as "Full", "NoProxy", "NoBackups" or "ReportingOnly". The "disable-console-control" setting is
    /// kept in step with it, and is "True" for every level but "Full".
    /// </summary>
    public const string ConsoleControlLevelExtension = "v1:serversettings:console-control-level";

    /// <summary>
    /// The API extensions that are available
    /// </summary>
    public static readonly string[] SupportedAPIExtensions = [
        "v2:backup:list-filesets",
        "v2:backup:list-folder",
        "v2:backup:list-versions",
        "v2:backup:search",
        "v2:destination:test",
        "v1:websocket",
        "v1:gettask:taskstarted",
        "v1:gettask:taskfinished",
        "v1:websocket:authenticate",
        "v1:subscribe:legacystatus",
        "v1:subscribe:backuplist",
        "v1:subscribe:serversettings",
        "v1:subscribe:progress",
        "v1:subscribe:taskqueue",
        "v1:subscribe:taskcompleted",
        "v1:subscribe:notifications",
        "v2:system:temp-disk-space",
        "v1:subscribe:remotecontrol",
        "v1:ipc:controller",
        "v2:filesystem:test-filter",
        "v2:destination:list",
        "v1:backup:restorecontrolfiles",
        "v1:backup:sync-mode",
        "v2:backup:list-broken-files",
        "v2:backup:purge-broken-files",
        "v2:backup:purge-files",
        "v2:backup:delete-versions",
        "v2:backup:set-version-label",
        "v1:backup:restore-options",
        SelectionFiltersExtension,
        "v2:systemstatus",
        "v2:backup:restore-test",
        "v2:backup:disk-image-browse",
        BackupEnableDisableExtension,
        ExportGlobalSettingsExtension,
        ImportKeepDatabasePathExtension,
        ExportPostExtension,
        FileVersionsExtension,
        CombinedLogExtension,
        ListFolderRootPagingExtension,
        BackupRunAfterExtension,
        QueueCompletionActionExtension,
        SkipNextRunExtension,
        PauseScheduleExtension,
        PauseOnMeteredConnectionExtension,
        RemoveWaitingTaskExtension,
        MoveWaitingTaskExtension,
        CopyToTempDestination.ApiExtension,
        PrimaryDestinationSwap.ApiExtension,
        RemoteDestinationDelete.ApiExtension,
        RestoreDownloadExtension,
        UpdateCheckErrorExtension,
        AutoInstallUpdatesExtension,
        ServerRestartExtension,
        SyncSnapshotsExtension,
        SyncRestoreExtension,
        McpServerExtension,
        RestrictedLoginExtension,
        ConsoleControlLevelExtension,
        "v2:backup:purge-files:suppress-compact",
        TemporaryBackupListExtension,
        Endpoints.V2.TestEmail.ApiExtension,
        Endpoints.V2.TestTelegram.ApiExtension,

        // "v1:subscribe:scheduler",
    ];

    /// <summary>
    /// The API scopes that are available
    /// </summary>
    private static readonly string[] APIScopes = ["*"];

    /// <summary>
    /// System information that does not change during runtime.
    /// </summary>
    private sealed record StaticSystemInformation
    {
        /// <summary>
        /// Gets or sets the API version.
        /// </summary>
        public required int APIVersion { get; init; }

        /// <summary>
        /// Gets or sets the password placeholder.
        /// </summary>
        public required string PasswordPlaceholder { get; init; }

        /// <summary>
        /// Gets or sets the server version.
        /// </summary>
        public required string? ServerVersion { get; init; }

        /// <summary>
        /// Gets or sets the server version name.
        /// </summary>
        public required string ServerVersionName { get; init; }

        /// <summary>
        /// Gets or sets the server version type.
        /// </summary>
        public required string? ServerVersionType { get; init; }

        /// <summary>
        /// The default URL to present for remote control registration
        /// </summary>
        public required string RemoteControlRegistrationUrl { get; init; }

        /// <summary>
        /// The default URL to present for remote control dashboard
        /// </summary>
        public required string RemoteControlDashboardUrl { get; init; }

        /// <summary>
        /// Gets or sets the default update channel.
        /// </summary>
        public required string DefaultUpdateChannel { get; init; }

        /// <summary>
        /// Gets or sets the default usage report level.
        /// </summary>
        public required string DefaultUsageReportLevel { get; init; }

        /// <summary>
        /// Gets or sets the OS type.
        /// </summary>
        public required string OSType { get; init; }

        /// <summary>
        /// Gets or sets the OS version.
        /// </summary>
        public required string? OSVersion { get; init; }

        /// <summary>
        /// Gets or sets the directory separator.
        /// </summary>
        public required char DirectorySeparator { get; init; }

        /// <summary>
        /// Gets or sets the path separator.
        /// </summary>
        public required char PathSeparator { get; init; }

        /// <summary>
        /// Gets or sets a value indicating whether the filesystem is case sensitive.
        /// </summary>
        public required bool CaseSensitiveFilesystem { get; init; }

        /// <summary>
        /// Gets or sets the machine name.
        /// </summary>
        public required string MachineName { get; init; }

        /// <summary>
        /// Gets or sets the package type ID.
        /// </summary>
        public required string PackageTypeId { get; init; }

        /// <summary>
        /// Gets or sets the name of the entry assembly.
        /// </summary>
        public required string EntryAssembly { get; init; }

        /// <summary>
        /// Gets or sets the installation folder.
        /// </summary>
        public required string InstallationFolder { get; init; }

        /// <summary>
        /// Gets or sets the user name.
        /// </summary>
        public required string UserName { get; init; }

        /// <summary>
        /// Gets or sets the new line character.
        /// </summary>
        public required string NewLine { get; init; }

        /// <summary>
        /// Gets or sets the CLR version.
        /// </summary>
        public required string CLRVersion { get; init; }

        /// <summary>
        /// Gets or sets the options.
        /// </summary>
        public required Library.Interface.ICommandLineArgument[] Options { get; init; }

        /// <summary>
        /// Gets or sets the server-only options.
        /// </summary>
        public required Library.Interface.ICommandLineArgument[] ServerOnlyOptions { get; init; }

        /// <summary>
        /// Gets or sets the compression modules.
        /// </summary>
        public required IDynamicModule[] CompressionModules { get; init; }

        /// <summary>
        /// Gets or sets the encryption modules.
        /// </summary>
        public required IDynamicModule[] EncryptionModules { get; init; }

        /// <summary>
        /// Gets or sets the backend modules.
        /// </summary>
        public required IDynamicModule[] BackendModules { get; init; }

        /// <summary>
        /// Gets or sets the generic modules.
        /// </summary>
        public required IDynamicModule[] GenericModules { get; init; }

        /// <summary>
        /// Gets or sets the source provider modules.
        /// </summary>
        public required IDynamicModule[] SourceProviderModules { get; init; }

        /// <summary>
        /// Gets or sets the restore destination provider modules.
        /// </summary>
        public required IDynamicModule[] RestoreDestinationProviderModules { get; init; }

        /// <summary>
        /// Gets or sets the web modules.
        /// </summary>
        public required IDynamicModule[] WebModules { get; init; }

        /// <summary>
        /// Gets or sets the connection modules.
        /// </summary>
        public required IDynamicModule[] ConnectionModules { get; init; }

        /// <summary>
        /// Gets or sets the server modules.
        /// </summary>
        public required object[] ServerModules { get; init; }

        /// <summary>
        /// Gets or sets the secret provider modules.
        /// </summary>
        public required IDynamicModule[] SecretProviderModules { get; init; }

        /// <summary>
        /// Gets or sets a value indicating whether alternate update URLs are being used.
        /// </summary>
        public required bool UsingAlternateUpdateURLs { get; init; }

        /// <summary>
        /// Gets or sets the log levels.
        /// </summary>
        public required string[] LogLevels { get; init; }

        /// <summary>
        /// Gets or sets the special folders.
        /// </summary>
        public required SystemInfoDto.SpecialFolderDto[] SpecialFolders { get; init; }

        /// <summary>
        /// Gets or sets the supported locales.
        /// </summary>
        public required SystemInfoDto.LocaleDto[] SupportedLocales { get; init; }

        /// <summary>
        /// The timezones available on the system
        /// </summary>
        public required IEnumerable<SystemInfoDto.TimeZoneDto> TimeZones { get; init; }

        /// <summary>
        /// The power mode providers supported
        /// </summary>
        public required string[] PowerModeProviders { get; init; }
    }

    /// <summary>
    /// Creates a new instance of the <see cref="StaticSystemInformation"/> class.
    /// </summary>
    /// <returns>The new instance.</returns>
    private static StaticSystemInformation CreateStaticSystemInformation()
        => new StaticSystemInformation
        {
            APIVersion = 1,
            PasswordPlaceholder = Connection.PASSWORD_PLACEHOLDER,
            ServerVersion = UpdaterManager.SelfVersion.Version,
            ServerVersionName = License.VersionNumbers.VERSION_NAME,
            ServerVersionType = UpdaterManager.SelfVersion.ReleaseType,
            RemoteControlRegistrationUrl = Library.RemoteControl.RegisterForRemote.DefaultRegisterationUrl,
            RemoteControlDashboardUrl = Library.RemoteControl.RegisterForRemote.DefaultDashboardUrl,
            DefaultUpdateChannel = AutoUpdateSettings.DefaultUpdateChannel.ToString(),
            DefaultUsageReportLevel = Library.UsageReporter.Reporter.DefaultReportLevel,
            OSType = UpdaterManager.OperatingSystemName,
            OSVersion = Library.Utility.OSInfoHelper.PlatformString,
            DirectorySeparator = Path.DirectorySeparatorChar,
            PathSeparator = Path.PathSeparator,
            CaseSensitiveFilesystem = Library.Utility.Utility.IsFSCaseSensitive,
            MachineName = Environment.MachineName,
            PackageTypeId = UpdaterManager.PackageTypeId,
            EntryAssembly = Library.Utility.Utility.getEntryAssembly().GetName().Name ?? string.Empty,
            InstallationFolder = UpdaterManager.INSTALLATIONDIR,
            UserName = OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().Name : Environment.UserName,
            NewLine = Environment.NewLine,
            CLRVersion = Environment.Version.ToString(),
            Options = Server.Serializable.ServerSettings.Options,
            ServerOnlyOptions = DuplicatiWebserver.ServerOnlyOptions,
            CompressionModules = Server.Serializable.ServerSettings.CompressionModules,
            EncryptionModules = Server.Serializable.ServerSettings.EncryptionModules,
            BackendModules = Server.Serializable.ServerSettings.BackendModules,
            GenericModules = Server.Serializable.ServerSettings.GenericModules,
            SourceProviderModules = Server.Serializable.ServerSettings.SourceProviderModules,
            RestoreDestinationProviderModules = Server.Serializable.ServerSettings.RestoreDestinationProviderModules,
            WebModules = Server.Serializable.ServerSettings.WebModules,
            ConnectionModules = Server.Serializable.ServerSettings.ConnectionModules,
            ServerModules = Server.Serializable.ServerSettings.ServerModules,
            SecretProviderModules = Server.Serializable.ServerSettings.SecretProviderModules,
            UsingAlternateUpdateURLs = AutoUpdateSettings.UsesAlternateURLs,
            LogLevels = Enum.GetNames(typeof(Library.Logging.LogMessageType)),
            PowerModeProviders = OperatingSystem.IsWindows()
                ? [string.Empty, PowerModeProvider.None.ToString(), PowerModeProvider.Net.ToString(), PowerModeProvider.Native.ToString()]
                : [string.Empty, PowerModeProvider.None.ToString()],
            SpecialFolders = SpecialFolders.Nodes.Select(n => new Dto.SystemInfoDto.SpecialFolderDto { ID = n.id, Path = n.resolvedpath }).ToArray(),
            SupportedLocales = Library.Localization.LocalizationService.SupportedCultures
                .Select(x => new Dto.SystemInfoDto.LocaleDto
                {
                    Code = x,
                    EnglishName = new CultureInfo(x).EnglishName,
                    DisplayName = new CultureInfo(x).NativeName
                }).ToArray(),
            TimeZones = Library.Utility.TimeZoneHelper.GetTimeZones()
                .Select(x => new Dto.SystemInfoDto.TimeZoneDto
                {
                    ID = x.Id,
                    DisplayName = x.DisplayName,
                    CurrentUTCOffset = x.CurrentUtcOffset.ToString()
                }),
        };

    /// <summary>
    /// The lock guarding the _systemInfoBases cache.
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Cached static system information, the key is the language code.
    /// </summary>
    private Dictionary<string, StaticSystemInformation> _systemInfoBases = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public SystemInfoDto GetSystemInfo(CultureInfo? browserlanguage)
    {
        browserlanguage ??= CultureInfo.InvariantCulture;
        var currentLanguage = LocalizationService.CurrentUI?.Culture.Name;
        if (string.IsNullOrWhiteSpace(currentLanguage))
            currentLanguage = CultureInfo.CurrentUICulture.Name;

        StaticSystemInformation? systeminfo;

        lock (_lock)
        {
            if (!_systemInfoBases.TryGetValue(currentLanguage, out systeminfo))
            {
                systeminfo = CreateStaticSystemInformation();
                _systemInfoBases[currentLanguage] = systeminfo;
            }
        }

        var disabledAPIExtensions = connection.ApplicationSettings.DisabledAPIExtensions;

        // Return the system information, patch in dynamic values
        return new SystemInfoDto()
        {
            APIVersion = systeminfo.APIVersion,
            PasswordPlaceholder = systeminfo.PasswordPlaceholder,
            ServerVersion = systeminfo.ServerVersion,
            ServerVersionName = systeminfo.ServerVersionName,
            ServerVersionType = systeminfo.ServerVersionType,
            RemoteControlRegistrationUrl = systeminfo.RemoteControlRegistrationUrl,
            RemoteControlDashboardUrl = systeminfo.RemoteControlDashboardUrl,
            StartedBy = applicationSettings.Origin,
            DefaultUpdateChannel = systeminfo.DefaultUpdateChannel,
            DefaultUsageReportLevel = systeminfo.DefaultUsageReportLevel,
            ServerTime = DateTime.Now,
            ServerTimeZone = connection.ApplicationSettings.Timezone.Id,
            OSType = systeminfo.OSType,
            OSVersion = systeminfo.OSVersion,
            DirectorySeparator = systeminfo.DirectorySeparator,
            PathSeparator = systeminfo.PathSeparator,
            CaseSensitiveFilesystem = systeminfo.CaseSensitiveFilesystem,
            MachineName = systeminfo.MachineName,
            PackageTypeId = systeminfo.PackageTypeId,
            EntryAssembly = systeminfo.EntryAssembly,
            InstallationFolder = systeminfo.InstallationFolder,
            DataFolder = applicationSettings.DataFolder,
            UpdateInstallSupported = updateInstallService.Support.Supported,
            UpdateInstallUnsupportedReason = updateInstallService.Support.Reason,
            RestartSupported = updateInstallService.RestartSupport.Supported,
            RestartUnsupportedReason = updateInstallService.RestartSupport.Reason,
            UserName = systeminfo.UserName,
            NewLine = systeminfo.NewLine,
            CLRVersion = systeminfo.CLRVersion,
            Options = systeminfo.Options,
            ServerOnlyOptions = systeminfo.ServerOnlyOptions,
            CompressionModules = systeminfo.CompressionModules,
            EncryptionModules = systeminfo.EncryptionModules,
            BackendModules = systeminfo.BackendModules,
            GenericModules = systeminfo.GenericModules,
            WebModules = systeminfo.WebModules,
            ConnectionModules = systeminfo.ConnectionModules,
            ServerModules = systeminfo.ServerModules,
            SecretProviderModules = systeminfo.SecretProviderModules,
            ActiveSecretProvider = DescribeSecretProvider(applicationSettings.SecretProvider, true),
            DefaultSecretProvider = DescribeSecretProvider(applicationSettings.DefaultSecretProvider, false),
            SourceProviderModules = systeminfo.SourceProviderModules,
            RestoreDestinationProviderModules = systeminfo.RestoreDestinationProviderModules,
            UsingAlternateUpdateURLs = systeminfo.UsingAlternateUpdateURLs,
            LogLevels = systeminfo.LogLevels,
            SpecialFolders = systeminfo.SpecialFolders,
            APIExtensions = SupportedAPIExtensions
                .Concat(Proprietary.LoaderHelper.Configuration.LicensedAPIExtensions)
                .Where(ext => !disabledAPIExtensions.Contains(ext))
                .Where(ext => ext != RestoreDownloadExtension || !connection.ApplicationSettings.DisableRestoreDownload).ToArray(),
            APIScopes = APIScopes,
            BrowserLocale = new SystemInfoDto.LocaleDto()
            {
                Code = browserlanguage.Name,
                EnglishName = browserlanguage.EnglishName,
                DisplayName = browserlanguage.NativeName
            },
            SupportedLocales = systeminfo.SupportedLocales,
            BrowserLocaleSupported = LocalizationService.IsCultureSupported(browserlanguage),
            TimeZones = systeminfo.TimeZones,
            DefaultOAuthURL = AuthIdOptionsHelper.DUPLICATI_OAUTH_SERVICE,
            DefaultOAuthURLv2 = AuthIdOptionsHelper.DUPLICATI_OAUTH_SERVICE_NEW,
            AllowedOAuthServers = Duplicati.Library.Utility.OAuthServerAllowList.AllowedServers,
            PowerModeProviders = systeminfo.PowerModeProviders,
            LocalLicenseStatus = SystemInfoDto.LicenseStatusDto.Map(Proprietary.LicenseChecker.LicenseHelper.GetLocalLicenseData()),
            RemoteLicenseStatus = SystemInfoDto.LicenseStatusDto.Map(Proprietary.LicenseChecker.LicenseHelper.GetRemoteLicenseData()),
            DatabaseFieldsEncrypted = connection.ApplicationSettings.EncryptedFields,
            PreloadSettingsPaths = PreloadSettingsLoader.GetPreloadSettingsPaths()
                .Select(x => new SystemInfoDto.PreloadSettingsPathDto { Path = x.Path, Exists = x.Exists })
                .ToArray()
        };
    }

    /// <summary>
    /// Describes a secret provider without exposing its configuration.
    /// </summary>
    /// <param name="provider">The provider in use, or null if none is configured.</param>
    /// <param name="resolvesOptions">True if the provider resolves option secrets, so caching level and pattern apply.</param>
    /// <returns>The description, or null if no provider is configured.</returns>
    private static SystemInfoDto.SecretProviderDto? DescribeSecretProvider(Library.Interface.ISecretProvider? provider, bool resolvesOptions)
    {
        if (provider == null)
            return null;

        string? cachingLevel = null;
        string? pattern = null;
        if (resolvesOptions)
        {
            var settings = Library.Main.SecretProviderHelper.GetProviderSettings(provider);
            cachingLevel = settings.CachingLevel.ToString();
            pattern = settings.Pattern;
        }

        return new SystemInfoDto.SecretProviderDto
        {
            Key = provider.Key,
            DisplayName = provider.DisplayName,
            IsSetSupported = provider.IsSetSupported,
            CachingLevel = cachingLevel,
            Pattern = pattern
        };
    }
}
