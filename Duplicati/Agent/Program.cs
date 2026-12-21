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

using System.CommandLine;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Encryption;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Library.RemoteControl;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using Microsoft.Extensions.DependencyInjection;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Agent;

public static class Program
{
    /// <summary>
    /// The log tag for messages from this class
    /// </summary>
    private static readonly string LogTag = Log.LogTagFromType(typeof(Program));

    /// <summary>
    /// The cancellation token that signals the agent is shutting down.
    /// Used by the remote-control callbacks to stop waiting for the local webserver.
    /// </summary>
    private static CancellationToken s_shutdownToken;

    /// <summary>
    /// Serializes settings file changes made by rekeying and pending settings cleanup.
    /// </summary>
    private static readonly Lock SettingsFileLock = new();

    /// <summary>
    /// Commandline arguments for the agent
    /// </summary>
    /// <param name="AgentRegistrationUrl">The server URL to connect to</param>
    /// <param name="AgentSettingsFile">The file to use for the agent settings</param>
    /// <param name="AgentSettingsFilePassphrase">The passphrase for the agent settings file</param>
    /// <param name="WebserviceInterface">The interface to listen on for the webserver</param>
    /// <param name="WebservicePort">The port to listen on for the webserver</param>
    /// <param name="WebservicePassword">The password for the webserver, random if none supplied</param>
    /// <param name="SettingsEncryptionKey">The encryption key for the database settings</param>
    /// <param name="WindowsEventLog">The Windows event log to write to</param>
    /// <param name="DisableDbEncryption">Disable database encryption</param>
    /// <param name="DisableDefaultSecretProvider">Disable default secret provider (deprecated, use <paramref name="DisableSecretProvider"/>)</param>
    /// <param name="DisableSecretProvider">The secret providers to disable</param>
    /// <param name="WebserviceResetJwtConfig">Reset the JWT configuration</param>
    /// <param name="WebserviceAllowedHostnames">The allowed hostnames for the webserver</param>
    /// <param name="WebserviceApiOnly">Only allow API access to the webserver</param>
    /// <param name="WebserviceDisableSigninTokens">Disable signin tokens for the webserver</param>
    /// <param name="PingPongKeepalive">Enable ping-pong keepalive</param>
    /// <param name="DisablePreSharedKey">Disable the pre-shared key</param>
    /// <param name="KeepWebservicePassword">Keep the webserver password</param>
    /// <param name="SecretProvider">The secret provider to use</param>
    /// <param name="SecretProviderCache">The secret provider cache level</param>
    /// <param name="SecretProviderPattern">The secret provider pattern</param>
    /// <param name="AllowInsecureDatafolder">Allow the data folder to be in a shared location without restricted permissions</param>
    /// <param name="OAuthAllowedServers">The additional OAuth servers an AuthID may be sent to, separated with commas; null or empty allows only the built-in servers</param>
    /// <param name="ReducedReporting">Switch reduced reporting on or off for this machine; null leaves the stored setting unchanged</param>
    /// <param name="LogSyslog">Where to send the log with syslog, such as udp://host:514 or local; null or empty does not use syslog</param>
    /// <param name="LogSyslogLevel">The log level of the messages sent to syslog</param>
    /// <param name="LogSyslogFacility">The syslog facility; null uses daemon</param>
    internal sealed record CommandLineArguments(
        string AgentRegistrationUrl,
        FileInfo AgentSettingsFile,
        string? AgentSettingsFilePassphrase,
        bool AgentRegisterOnly,
        string WebserviceInterface,
        string WebservicePort,
        string WebservicePassword,
        string? SettingsEncryptionKey,
        string WindowsEventLog,
        bool DisableDbEncryption,
        bool DisableDefaultSecretProvider,
        SecretProviderHelper.DisableSecretProviderMode DisableSecretProvider,
        bool WebserviceResetJwtConfig,
        string WebserviceAllowedHostnames,
        bool WebserviceApiOnly,
        bool WebserviceDisableSigninTokens,
        bool PingPongKeepalive,
        bool DisablePreSharedKey,
        bool KeepWebservicePassword,
        string? SecretProvider,
        SecretProviderHelper.CachingLevel SecretProviderCache,
        string SecretProviderPattern,
        bool AllowInsecureDatafolder,
        bool? ReducedReporting,
        string? OAuthAllowedServers,
        string? LogSyslog = null,
        LogMessageType LogSyslogLevel = LogMessageType.Information,
        string? LogSyslogFacility = null
    );

    private static string GetDefaultRegistrationUrl()
    {
        // Also support the standard Server URL environment variable for the registration URL
        // so the same preload or ENV works regardless of if the agent or server is being run
        var servervar = Environment.GetEnvironmentVariable("DUPLICATI__REGISTER_REMOTE_CONTROL");
        if (!string.IsNullOrEmpty(servervar))
            return servervar;

        return RegisterForRemote.DefaultRegisterationUrl;
    }

    [STAThread]
    public static Task<int> MainAsync(string[] args)
        => MainAsync(args, CancellationToken.None);

    public static Task<int> MainAsync(string[] args, CancellationToken cancellationToken)
    {
        Library.AutoUpdater.PreloadSettingsLoader.ConfigurePreloadSettings(ref args, Library.AutoUpdater.PackageHelper.NamedExecutable.Agent);

        var runAgentRegistrationUrlOption = new Option<string>("--agent-registration-url") { Description = "The server URL to connect to", DefaultValueFactory = _ => GetDefaultRegistrationUrl() };
        var runAgentSettingsFileOption = new Option<FileInfo>("--agent-settings-file") { Description = "The file to use for the agent settings", DefaultValueFactory = _ => new FileInfo(Settings.DefaultSettingsFile) };
        var runAgentSettingsFilePassphraseOption = new Option<string?>("--agent-settings-file-passphrase") { Description = "The passphrase for the agent settings file", DefaultValueFactory = _ => null };
        var runAgentRegisterOnlyOption = new Option<bool>("--agent-register-only") { Description = "Only register the agent, then exit", DefaultValueFactory = _ => false };
        var runWebserviceInterfaceOption = new Option<string>("--webservice-interface") { Description = "The interface to listen on for the webserver", DefaultValueFactory = _ => "loopback" };
        var runWebservicePortOption = new Option<string>("--webservice-port") { Description = "The port to listen on for the webserver", DefaultValueFactory = _ => "8210" };
        var runWebservicePasswordOption = new Option<string?>("--webservice-password") { Description = "The password for the webserver, not set, or set to \"random\", a random value is used.", DefaultValueFactory = _ => null };
        var runSettingsEncryptionKeyOption = new Option<string?>("--settings-encryption-key") { Description = "The encryption key for the database settings", DefaultValueFactory = _ => null };
        var runWindowsEventlogOption = new Option<string>("--windows-eventlog") { Description = "The Windows event log to use as source.", DefaultValueFactory = _ => "" };
        var runLogSyslogOption = new Option<string?>($"--{Server.Program.SYSLOG_OPTION}") { Description = "Send the log to syslog: udp://host:port or tcp://host:port for a syslog server (port 514 if left out), or local for the syslog of this machine", DefaultValueFactory = _ => null };
        var runLogSyslogLevelOption = new Option<LogMessageType>($"--{Server.Program.SYSLOG_LEVEL_OPTION}") { Description = "The log level of the messages sent to syslog", DefaultValueFactory = _ => LogMessageType.Information };
        var runLogSyslogFacilityOption = new Option<string?>($"--{Server.Program.SYSLOG_FACILITY_OPTION}") { Description = "The syslog facility, such as daemon, user or local0", DefaultValueFactory = _ => null };
        var runDisableDbEncryptionOption = new Option<bool>("--disable-db-encryption") { Description = "Disable database encryption", DefaultValueFactory = _ => false };
        var runDisableDefaultSecretProviderOption = new Option<bool>($"--{SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION}") { Description = $"Disable the default secret provider. Deprecated, use --{SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION}={Enum.GetName(SecretProviderHelper.DisableSecretProviderMode.Default)} instead", DefaultValueFactory = _ => false };
        var runDisableSecretProviderOption = new Option<SecretProviderHelper.DisableSecretProviderMode>($"--{SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION}") { Description = "The secret providers to disable: none, all, default (the default secret provider) or regular (the configured secret provider)", DefaultValueFactory = _ => SecretProviderHelper.DisableSecretProviderMode.None };
        var runWebserviceResetJwtConfigOption = new Option<bool>("--webservice-reset-jwt-config") { Description = "Reset the JWT configuration", DefaultValueFactory = _ => true };
        var runWebserviceAllowedHostnamesOption = new Option<string>("--webservice-allowed-hostnames") { Description = "The allowed hostnames for the webserver", DefaultValueFactory = _ => "127.0.0.1" };
        var runWebserviceApiOnlyOption = new Option<bool>("--webservice-api-only") { Description = "Only allow API access to the webserver", DefaultValueFactory = _ => true };
        var runWebserviceDisableSigninTokensOption = new Option<bool>("--webservice-disable-signin-tokens") { Description = "Disable signin tokens for the webserver", DefaultValueFactory = _ => true };
        var runPingPongKeepaliveOption = new Option<bool>("--ping-pong-keepalive") { Description = "Enable ping-pong keepalive", DefaultValueFactory = _ => false };
        var runDisablePreSharedKeyOption = new Option<bool>("--disable-pre-shared-key") { Description = "Disable the pre-shared key that prevents outside access to the webserver", DefaultValueFactory = _ => false };
        var runKeepWebservicePasswordOption = new Option<bool>("--keep-webservice-password") { Description = "Disables the random password assigned to the webserver on startup if no password is provided", DefaultValueFactory = _ => false };
        var runSecretProviderOption = new Option<string?>("--secret-provider") { Description = "The secret provider to use", DefaultValueFactory = _ => null };
        var runSecretProviderCacheOption = new Option<SecretProviderHelper.CachingLevel>("--secret-provider-cache") { Description = "The secret provider cache level", DefaultValueFactory = _ => SecretProviderHelper.CachingLevel.None };
        var runSecretProviderPatternOption = new Option<string>("--secret-provider-pattern") { Description = "The secret provider pattern", DefaultValueFactory = _ => SecretProviderHelper.DEFAULT_PATTERN };
        var runPortableModeOption = new Option<bool>($"--{DataFolderManager.PORTABLE_MODE_OPTION}") { Description = "Use portable mode for locating the database and storing configuration", DefaultValueFactory = _ => DataFolderManager.PORTABLE_MODE };
        var runServerDatafolderOption = new Option<DirectoryInfo?>($"--{DataFolderManager.SERVER_DATAFOLDER_OPTION}") { Description = "The datafolder to use for locating the database and storing configuration", DefaultValueFactory = _ => new DirectoryInfo(DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly)) };
        var runReducedReportingOption = new Option<bool?>("--reduced-reporting") { Description = "Switch reduced reporting on or off for this machine, so every report leaving it carries log message ids only. A value enforced by the console cannot be switched off. Not given: the stored setting is kept.", DefaultValueFactory = _ => null };
        var runOAuthAllowedServersOption = new Option<string?>($"--{Library.Utility.OAuthServerAllowList.OAUTH_ALLOWED_SERVERS_OPTION}") { Description = "The urls of additional OAuth servers that an AuthID may be sent to, separated with commas. Only the built-in OAuth servers are used if this is not set.", DefaultValueFactory = _ => null };
        var runAllowInsecureDatafolderOption = new Option<bool>($"--{DataFolderManager.ALLOW_INSECURE_DATAFOLDER_OPTION}") { Description = "Allow the data folder to be in a shared location (e.g. C:\\ProgramData) without restricted permissions", DefaultValueFactory = _ => false };

        var runcmd = new Command("run", "Runs the agent")
        {
            runAgentRegistrationUrlOption,
            runAgentSettingsFileOption,
            runAgentSettingsFilePassphraseOption,
            runAgentRegisterOnlyOption,
            runWebserviceInterfaceOption,
            runWebservicePortOption,
            runWebservicePasswordOption,
            runSettingsEncryptionKeyOption,
            runWindowsEventlogOption,
            runLogSyslogOption,
            runLogSyslogLevelOption,
            runLogSyslogFacilityOption,
            runDisableDbEncryptionOption,
            runDisableDefaultSecretProviderOption,
            runDisableSecretProviderOption,
            runWebserviceResetJwtConfigOption,
            runWebserviceAllowedHostnamesOption,
            runWebserviceApiOnlyOption,
            runWebserviceDisableSigninTokensOption,
            runPingPongKeepaliveOption,
            runDisablePreSharedKeyOption,
            runKeepWebservicePasswordOption,
            runSecretProviderOption,
            runSecretProviderCacheOption,
            runSecretProviderPatternOption,
            runPortableModeOption,
            runServerDatafolderOption,
            runAllowInsecureDatafolderOption,
            runReducedReportingOption,
            runOAuthAllowedServersOption,
        };
        runcmd.SetAction((parseResult, cancellationToken) => RunAgentAsync(new CommandLineArguments(
            AgentRegistrationUrl: parseResult.GetValue(runAgentRegistrationUrlOption)!,
            AgentSettingsFile: parseResult.GetValue(runAgentSettingsFileOption)!,
            AgentSettingsFilePassphrase: parseResult.GetValue(runAgentSettingsFilePassphraseOption),
            AgentRegisterOnly: parseResult.GetValue(runAgentRegisterOnlyOption),
            WebserviceInterface: parseResult.GetValue(runWebserviceInterfaceOption)!,
            WebservicePort: parseResult.GetValue(runWebservicePortOption)!,
            WebservicePassword: parseResult.GetValue(runWebservicePasswordOption)!,
            SettingsEncryptionKey: parseResult.GetValue(runSettingsEncryptionKeyOption),
            WindowsEventLog: parseResult.GetValue(runWindowsEventlogOption)!,
            DisableDbEncryption: parseResult.GetValue(runDisableDbEncryptionOption),
            DisableDefaultSecretProvider: parseResult.GetValue(runDisableDefaultSecretProviderOption),
            DisableSecretProvider: parseResult.GetValue(runDisableSecretProviderOption),
            WebserviceResetJwtConfig: parseResult.GetValue(runWebserviceResetJwtConfigOption),
            WebserviceAllowedHostnames: parseResult.GetValue(runWebserviceAllowedHostnamesOption)!,
            WebserviceApiOnly: parseResult.GetValue(runWebserviceApiOnlyOption),
            WebserviceDisableSigninTokens: parseResult.GetValue(runWebserviceDisableSigninTokensOption),
            PingPongKeepalive: parseResult.GetValue(runPingPongKeepaliveOption),
            DisablePreSharedKey: parseResult.GetValue(runDisablePreSharedKeyOption),
            KeepWebservicePassword: parseResult.GetValue(runKeepWebservicePasswordOption),
            SecretProvider: parseResult.GetValue(runSecretProviderOption),
            SecretProviderCache: parseResult.GetValue(runSecretProviderCacheOption),
            SecretProviderPattern: parseResult.GetValue(runSecretProviderPatternOption)!,
            AllowInsecureDatafolder: parseResult.GetValue(runAllowInsecureDatafolderOption),
            ReducedReporting: parseResult.GetValue(runReducedReportingOption),
            OAuthAllowedServers: parseResult.GetValue(runOAuthAllowedServersOption),
            LogSyslog: parseResult.GetValue(runLogSyslogOption),
            LogSyslogLevel: parseResult.GetValue(runLogSyslogLevelOption),
            LogSyslogFacility: parseResult.GetValue(runLogSyslogFacilityOption)
        ), cancellationToken));

        var clearAgentSettingsFileOption = new Option<FileInfo>("--agent-settings-file") { Description = "The file to use for the agent settings", DefaultValueFactory = _ => new FileInfo(Settings.DefaultSettingsFile) };

        var clearCommand = new Command("clear", "Clears the agent settings")
        {
            clearAgentSettingsFileOption,
        };
        clearCommand.SetAction((parseResult, cancellationToken) => ClearAgentSettingsAsync(parseResult.GetValue(clearAgentSettingsFileOption)!));

        var registerAgentRegistrationUrlArgument = new Argument<string>("agent-registration-url") { Description = "The server URL to connect to", DefaultValueFactory = _ => RegisterForRemote.DefaultRegisterationUrl, Arity = ArgumentArity.ZeroOrOne };
        var registerAgentSettingsFileOption = new Option<FileInfo>("--agent-settings-file") { Description = "The file to use for the agent settings", DefaultValueFactory = _ => new FileInfo(Settings.DefaultSettingsFile) };
        var registerAgentSettingsFilePassphraseOption = new Option<string?>("--agent-settings-file-passphrase") { Description = "The passphrase for the agent settings file", DefaultValueFactory = _ => null };
        var registerSecretProviderOption = new Option<string?>("--secret-provider") { Description = "The secret provider to use", DefaultValueFactory = _ => null };
        var registerSecretProviderPatternOption = new Option<string>("--secret-provider-pattern") { Description = "The secret provider pattern", DefaultValueFactory = _ => SecretProviderHelper.DEFAULT_PATTERN };

        var registerCommand = new Command("register", "Registers the agent and exits")
        {
            registerAgentRegistrationUrlArgument,
            registerAgentSettingsFileOption,
            registerAgentSettingsFilePassphraseOption,
            registerSecretProviderOption,
            registerSecretProviderPatternOption,
        };
        registerCommand.SetAction((parseResult, cancellationToken) => RegisterAgentAsync(
            parseResult.GetValue(registerAgentRegistrationUrlArgument)!,
            parseResult.GetValue(registerAgentSettingsFileOption)!,
            parseResult.GetValue(registerAgentSettingsFilePassphraseOption),
            parseResult.GetValue(registerSecretProviderOption),
            parseResult.GetValue(registerSecretProviderPatternOption)!,
            cancellationToken));

        var rootcmd = new RootCommand("Duplicati Agent")
        {
            runcmd,
            clearCommand,
            registerCommand
        };
        rootcmd.UseAdditionalHelpAliases();

        return InvokeWithExceptionHandlingAsync(rootcmd, args, cancellationToken);
    }

    private static async Task<int> InvokeWithExceptionHandlingAsync(RootCommand rootcmd, string[] args, CancellationToken cancellationToken)
    {
        try
        {
            return await rootcmd.Parse(args).InvokeAsync(new InvocationConfiguration
            {
                EnableDefaultExceptionHandler = false
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            if (ex is UserInformationException userInformationException)
            {
                Console.WriteLine("ErrorID: {0}", userInformationException.HelpID);
                Console.WriteLine("Message: {0}", userInformationException.Message);
                return 2;
            }
            else
            {
                Console.WriteLine("Exception: " + ex);
                return 1;
            }
        }
    }

    /// <summary>
    /// Clears any local agent settings
    /// </summary>
    /// <param name="agentSettingsFile">The file to clear</param>
    /// <returns>The exit code</returns>
    private static Task<int> ClearAgentSettingsAsync(FileInfo agentSettingsFile)
    {
        if (File.Exists(agentSettingsFile.FullName))
            File.Delete(agentSettingsFile.FullName);
        return Task.FromResult(0);
    }

    /// <summary>
    /// Registers the agent with the remote server
    /// </summary>
    /// <param name="agentRegistrationUrl">The URL to register the agent with</param>
    /// <param name="agentSettingsFile">The file to save the settings to</param>
    /// <param name="agentSettingsFilePassphrase">The passphrase for the settings file</param>
    /// <param name="secretProvider">The secret provider to use</param>
    /// <param name="secretProviderPattern">The secret provider pattern</param>
    /// <param name="cancellationToken">Signals that registration should stop</param>
    /// <returns></returns>
    private static Task<int> RegisterAgentAsync(string agentRegistrationUrl, FileInfo agentSettingsFile, string? agentSettingsFilePassphrase, string? secretProvider, string secretProviderPattern, CancellationToken cancellationToken)
        => RunAgentAsync(new CommandLineArguments(
            AgentRegistrationUrl: string.IsNullOrWhiteSpace(agentRegistrationUrl)
                ? GetDefaultRegistrationUrl()
                : agentRegistrationUrl,
            AgentSettingsFile: agentSettingsFile,
            AgentSettingsFilePassphrase: agentSettingsFilePassphrase,
            AgentRegisterOnly: true,
            WebserviceInterface: "loopback",
            WebservicePort: "8210",
            WebservicePassword: null!,
            SettingsEncryptionKey: null,
            WindowsEventLog: "",
            DisableDbEncryption: false,
            DisableDefaultSecretProvider: false,
            DisableSecretProvider: SecretProviderHelper.DisableSecretProviderMode.None,
            WebserviceResetJwtConfig: false,
            WebserviceAllowedHostnames: "",
            WebserviceApiOnly: true,
            WebserviceDisableSigninTokens: true,
            PingPongKeepalive: false,
            DisablePreSharedKey: false,
            KeepWebservicePassword: false,
            SecretProvider: secretProvider,
            SecretProviderCache: SecretProviderHelper.CachingLevel.None,
            SecretProviderPattern: secretProviderPattern,
            AllowInsecureDatafolder: false,
            ReducedReporting: null,
            OAuthAllowedServers: null
        ), cancellationToken);

    /// <summary>
    /// Runs the agent
    /// </summary>
    /// <param name="agentConfig">The configuration from the commandline</param>
    /// <param name="cancellationToken">External cancellation token used to request graceful shutdown</param>
    /// <returns>The exit code</returns>
    private static async Task<int> RunAgentAsync(CommandLineArguments agentConfig, CancellationToken cancellationToken)
    {
        // Read the environment variable for the encryption key
        if (string.IsNullOrWhiteSpace(agentConfig.SettingsEncryptionKey))
            agentConfig = agentConfig with { SettingsEncryptionKey = Environment.GetEnvironmentVariable(EncryptedFieldHelper.ENVIROMENT_VARIABLE_NAME) };

        // Prepare the application settings for the server
        var applicationSettings = new ApplicationSettings();

        // Apply the secret provider, if present
        if (!string.IsNullOrWhiteSpace(agentConfig.SecretProvider))
        {
            // We can set any string properties on the agent configuration
            var agentProps = agentConfig.GetType().GetProperties()
                .Where(x => x.CanRead && x.CanWrite)
                .Where(x => !x.Name.StartsWith(nameof(CommandLineArguments.SecretProvider)))
                .Where(x => x.PropertyType == typeof(string) || Nullable.GetUnderlyingType(x.PropertyType) == typeof(string))
                .ToDictionary(x => x.Name, x => x);

            // Grab potential options from the agent configuration
            var options = agentProps.Select(x => (x.Key, Value: x.Value.GetValue(agentConfig)?.ToString()))
                .Where(x => x.Value != null)
                .ToDictionary(x => x.Key, x => x.Value);

            // Patch with the secret provider options
            options["secret-provider"] = agentConfig.SecretProvider;
            options["secret-provider-cache"] = agentConfig.SecretProviderCache.ToString();
            options["secret-provider-pattern"] = agentConfig.SecretProviderPattern;
            options[SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION] = agentConfig.DisableSecretProvider.ToString();

            applicationSettings.SecretProvider = await SecretProviderHelper.ApplySecretProviderAsync([], [], options, null, CancellationToken.None);

            // Apply the secret provider to the agent configuration
            foreach (var prop in agentProps)
                if (options.TryGetValue(prop.Key, out string? value))
                    prop.Value.SetValue(agentConfig, value);
        }

        if (agentConfig.KeepWebservicePassword)
        {
            // Check for conflicting options, require no password
            if (!string.IsNullOrWhiteSpace(agentConfig.WebservicePassword))
                throw new UserInformationException("Cannot use --keep-webservice-password with a provided password", "KeepWebservicePasswordWithPassword");
        }
        else
        {
            // Prevent access to the webserver interface from anything but the agent
            if (string.Equals("random", agentConfig.WebservicePassword, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(agentConfig.WebservicePassword))
                agentConfig = agentConfig with { WebservicePassword = System.Security.Cryptography.RandomNumberGenerator.GetHexString(128) };
        }

        // Set the pre-shared key for the agent
        if (!agentConfig.DisablePreSharedKey)
            WebserverCore.Middlewares.PreSharedKeyFilter.PreSharedKey = RandomNumberGenerator.GetHexString(128);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        s_shutdownToken = cts.Token;

        var target = new ControllerMultiLogTarget(new ConsoleLogDestination(), LogMessageType.Information, null, null);
        using (Log.StartScope(target))
        {
            if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(agentConfig.WindowsEventLog))
            {
                if (!WindowsEventLogSource.SourceExists(agentConfig.WindowsEventLog))
                {
                    Console.WriteLine($"The Windows event log {agentConfig.WindowsEventLog} does not exist, creating it");
                    try { WindowsEventLogSource.CreateEventSource(agentConfig.WindowsEventLog); }
                    catch (Exception ex) { Console.WriteLine($"Failed to create the Windows event log {agentConfig.WindowsEventLog}: {ex.Message}"); }
                }

                if (WindowsEventLogSource.SourceExists(agentConfig.WindowsEventLog))
                    target.AddTarget(new WindowsEventLogSource(agentConfig.WindowsEventLog), LogMessageType.Information, null);
            }

            AddSyslogTarget(target, agentConfig);

            Log.WriteMessage(LogMessageType.Information, LogTag, "AgentStarting", "Starting agent");

            // Without a passphrase, the settings file is encrypted with a key kept in the default secret provider
            if (string.IsNullOrWhiteSpace(agentConfig.AgentSettingsFilePassphrase))
            {
                var defaultProvider = await SecretProviderHelper.GetDefaultSecretProviderAsync(new Dictionary<string, string?>
                {
                    [SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION] = agentConfig.DisableSecretProvider.ToString(),
                    [SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION] = agentConfig.DisableDefaultSecretProvider.ToString(),
                    ["secret-provider"] = agentConfig.SecretProvider
                }, cts.Token);

                var defaultKey = await Settings.GetOrCreateDefaultKeyAsync(defaultProvider, agentConfig.AgentSettingsFile.FullName, cts.Token);
                if (defaultKey != null)
                    agentConfig = agentConfig with { AgentSettingsFilePassphrase = defaultKey };
                else if (!Settings.IsEncrypted(agentConfig.AgentSettingsFile.FullName))
                    Log.WriteMessage(LogMessageType.Warning, LogTag, "AgentSettingsNotEncrypted", null, "The agent settings file is not encrypted, as no passphrase is given and no secret provider can store a key for it. Use --agent-settings-file-passphrase to encrypt it.");
            }

            var settings = await RegisterAsync(agentConfig.AgentRegistrationUrl, agentConfig.AgentSettingsFile.FullName, agentConfig.AgentSettingsFilePassphrase, cts.Token);

            if (agentConfig.AgentRegisterOnly)
            {
                Log.WriteMessage(LogMessageType.Information, LogTag, "ClientRegistered", "Client registered, exiting");
                return 0;
            }

            var shutdownToken = cts.Token;
            var pendingSettingsTask = ApplyPendingSettingsAsync(
                settings,
                agentConfig.AgentSettingsFilePassphrase,
                OnControlWithStatusAsync,
                shutdownToken);

            var shutdownTask = WaitForShutdownAsync(
                Task.Run(() => StartLocalServerAsync(agentConfig, applicationSettings, settings, cts.Token)),
                KeepRemoteConnection.StartAsync(
                    settings.ServerUrl,
                    settings.JWT,
                    settings.CertificateUrl,
                    settings.ServerCertificates,
                    refreshSettingsBy: null,
                    forceConnect: true,
                    cts.Token,
                    OnConnectAsync,
                    m => ReKeyAsync(applicationSettings, m, agentConfig),
                    CreateControlHandler(pendingSettingsTask, settings, agentConfig.AgentSettingsFilePassphrase, OnControlWithStatusAsync, shutdownToken),
                    OnMessageAsync
                ),
                cts
            );

            try
            {
                await pendingSettingsTask;
            }
            catch (OperationCanceledException)
            {
            }

            await shutdownTask;
            return 0;
        }
    }

    internal static async Task WaitForShutdownAsync(Task localServer, Task remoteConnection, CancellationTokenSource cts)
    {
        await Task.WhenAny(localServer, remoteConnection);
        cts.Cancel();
        // The hosted server may still be closing the database after the connection stops.
        await Task.WhenAll(localServer, remoteConnection);
    }

    private static async Task<Duplicati.WebserverCore.DuplicatiWebserver?> WaitForServerAsync()
    {
        var cancellationToken = s_shutdownToken;
        while (!cancellationToken.IsCancellationRequested)
        {
            var server = Server.Program.DuplicatiWebserver;
            if (server != null
                && Server.Program.ServerStartedEvent.WaitOne(0, false)
                && !server.TerminationTask.IsCompleted)
            {
                return server;
            }

            try
            {
                await Task.Delay(500, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return null;
    }

    private static async Task<Dictionary<string, string?>> OnConnectAsync(Dictionary<string, string?> metadata)
    {
        var server = await WaitForServerAsync();
        if (server == null)
        {
            Log.WriteMessage(LogMessageType.Warning, LogTag, "RemoteControlNoServer", null, "Local webserver not available, returning empty response to OnConnect");
            return new Dictionary<string, string?>();
        }

        return await server.Provider.GetRequiredService<IRemoteControllerHandler>().OnConnectAsync(metadata);
    }

    internal static Func<KeepRemoteConnection.ControlMessage, Task> CreateControlHandler(
        Task<bool> pendingSettingsTask,
        Settings settings,
        string? settingsPassphrase,
        Func<KeepRemoteConnection.ControlMessage, CancellationToken, Task<bool>> dispatch,
        CancellationToken cancellationToken)
    {
        var needsCleanup = settings.PendingSettings != null;
        return async message =>
        {
            // A late registration update would overwrite newer settings from the console.
            bool applied;
            try
            {
                applied = await pendingSettingsTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            if (applied || !Volatile.Read(ref needsCleanup) ||
                !string.Equals(message.ControlRequestMessage.Command, ControlRequestMessage.UpdateSettingsCommand, StringComparison.OrdinalIgnoreCase))
            {
                await dispatch(message, cancellationToken).ConfigureAwait(false);
                return;
            }

            // A successful console update supersedes a rejected claim, including its backup configurations.
            if (await DispatchSettingsAsync(message, dispatch, cancellationToken).ConfigureAwait(false)
                && TryClearPendingSettings(settings, settingsPassphrase))
                Volatile.Write(ref needsCleanup, false);
        };
    }

    private static async Task<bool> DispatchSettingsAsync(
        KeepRemoteConnection.ControlMessage message,
        Func<KeepRemoteConnection.ControlMessage, CancellationToken, Task<bool>> dispatch,
        CancellationToken cancellationToken)
    {
        var success = false;
        var tracked = new KeepRemoteConnection.ControlMessage(
            message.ControlRequestMessage,
            response =>
            {
                success = response.Success;
                return message.Respond(response);
            },
            message.RequestDisconnect);

        return await dispatch(tracked, cancellationToken).ConfigureAwait(false) && success;
    }

    private static bool TryClearPendingSettings(Settings settings, string? settingsPassphrase)
    {
        try
        {
            lock (SettingsFileLock)
            {
                var latest = Settings.Load(settings.Filename, settingsPassphrase);
                if (latest.PendingSettings == settings.PendingSettings)
                    latest.WithPendingSettings(null).Save();
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.WriteMessage(LogMessageType.Warning, LogTag, "PendingRegistrationSettingsClearFailed", ex, "Failed to clear pending registration settings after applying settings");
            return false;
        }
    }

    private static async Task<bool> OnControlWithStatusAsync(KeepRemoteConnection.ControlMessage message, CancellationToken cancellationToken)
    {
        var server = await WaitForServerAsync();
        if (cancellationToken.IsCancellationRequested)
            return false;

        if (server == null)
        {
            Log.WriteMessage(LogMessageType.Warning, LogTag, "RemoteControlNoServer", null, "Local webserver not available, dropping control message");
            return false;
        }

        await server.Provider.GetRequiredService<IRemoteControllerHandler>().OnControlAsync(message);
        return true;
    }

    /// <summary>
    /// Applies any registration settings that were persisted during registration once the local server is ready,
    /// and clears them from the settings file only after the handler succeeds.
    /// </summary>
    internal static async Task<bool> ApplyPendingSettingsAsync(
        Settings settings,
        string? settingsPassphrase,
        Func<KeepRemoteConnection.ControlMessage, CancellationToken, Task<bool>> applyControlAsync,
        CancellationToken cancellationToken)
    {
        var pending = settings.GetPendingSettings();
        if (pending == null || pending.Count == 0)
            return false;

        try
        {
            var message = KeepRemoteConnection.ControlMessage.CreateSettingsControlMessage(pending);
            if (!await DispatchSettingsAsync(message, applyControlAsync, cancellationToken).ConfigureAwait(false))
            {
                if (!cancellationToken.IsCancellationRequested)
                    Log.WriteMessage(LogMessageType.Warning, LogTag, "PendingRegistrationSettingsRejected", null, "Pending registration settings were not applied; keeping them for retry");
                return false;
            }

            return TryClearPendingSettings(settings, settingsPassphrase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.WriteMessage(LogMessageType.Warning, LogTag, "PendingRegistrationSettingsFailed", ex, "Failed to apply pending registration settings; they will be retried on next start");
            return false;
        }
    }

    private static async Task OnMessageAsync(KeepRemoteConnection.CommandMessage message)
    {
        var server = await WaitForServerAsync();
        if (server == null)
        {
            Log.WriteMessage(LogMessageType.Warning, LogTag, "RemoteControlNoServer", null, "Local webserver not available, dropping command message");
            return;
        }

        await server.Provider.GetRequiredService<IRemoteControllerHandler>().OnMessageAsync(message);
    }

    private static Task ReKeyAsync(IApplicationSettings applicationSettings, ClaimedClientData keydata, CommandLineArguments agentConfig)
    {
        // ReKey is handled here because we store the config outside of the database
        Log.WriteMessage(LogMessageType.Verbose, LogTag, "ReKey", "Rekeying the settings");
        lock (SettingsFileLock)
        {
            var settings = Settings.Load(agentConfig.AgentSettingsFile.FullName, agentConfig.AgentSettingsFilePassphrase);
            if (!string.IsNullOrWhiteSpace(keydata.JWT) && settings.JWT != keydata.JWT)
                settings = settings with { JWT = keydata.JWT };
            if (keydata.ServerCertificates != null && keydata.ServerCertificates.Any())
                settings = settings with { ServerCertificates = keydata.ServerCertificates };

            // Only allow re-keying if the settings encryption key is not set
            if (!applicationSettings.SettingsEncryptionKeyProvidedExternally)
            {
                if (!string.IsNullOrWhiteSpace(keydata.LocalEncryptionKey) && settings.SettingsEncryptionKey != keydata.LocalEncryptionKey)
                {
                    // Log.WriteMessage(LogMessageType.Verbose, LogTag, "ReKey", "Changing the local settings encryption key");
                    // TODO: Implement changing the database encryption key
                    // FIXMEGlobal.Provider.GetRequiredService<Connection>().ChangeDbKey(keydata.LocalEncryptionKey);
                    // settings = settings with { SettingsEncryptionKey = keydata.LocalEncryptionKey };
                }
            }
            settings.Save();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends the log to syslog if the options ask for it. The server that the agent runs logs through
    /// the same target, so it is not given the syslog options as well.
    /// </summary>
    /// <param name="target">The log target of the agent</param>
    /// <param name="agentConfig">The agent options</param>
    internal static void AddSyslogTarget(ControllerMultiLogTarget target, CommandLineArguments agentConfig)
    {
        if (string.IsNullOrWhiteSpace(agentConfig.LogSyslog))
            return;

        try
        {
            target.AddTarget(SyslogLogDestination.Create(agentConfig.LogSyslog, agentConfig.LogSyslogFacility), agentConfig.LogSyslogLevel, null);
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"The log is not sent to syslog: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs the server, restarting on crashes
    /// </summary>
    /// <param name="applicationSettings">The application settings for the server</param>
    /// <param name="args">The commandline arguments passed to the server</param>
    /// <param name="cancellationToken">The cancellation token to use for the process</param>
    /// <param name="runServer">The method that runs the server; defaults to <see cref="Server.Program.Main(IApplicationSettings, string[])"/></param>
    /// <returns>An awaitable task</returns>
    internal static async Task RunServerAsync(IApplicationSettings applicationSettings, string[] args, CancellationToken cancellationToken, Func<IApplicationSettings, string[], int>? runServer = null)
    {
        runServer ??= Server.Program.Main;

        using var exitRegistration = cancellationToken.Register(applicationSettings.SignalApplicationExit);

        var lastRestart = DateTime.Now;
        // Once the server has signalled the exit event, it cannot be reset,
        // so a restarted server would exit right away; stop instead
        while (!cancellationToken.IsCancellationRequested && !applicationSettings.ApplicationExit.IsCancellationRequested)
        {
            try
            {
                lastRestart = DateTime.Now;
                runServer(applicationSettings, args);
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    var nextRestart = lastRestart.AddSeconds(30);
                    var waitTime = nextRestart - DateTime.Now;
                    if (waitTime.TotalSeconds < 0)
                        waitTime = TimeSpan.FromSeconds(0);
                    Log.WriteMessage(LogMessageType.Error, LogTag, "ServerCrash", ex, "Server crashed, restarting in {0} seconds", waitTime.TotalSeconds);
                    if (waitTime.TotalSeconds > 0)
                    {
                        try { await Task.Delay(waitTime, cancellationToken); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Registers the machine with the remote server
    /// </summary>
    /// <param name="registrationUrl">The URL to register the machine with</param>
    /// <param name="settingsFile">The file to save the settings to</param>
    /// <param name="settingsPasshrase">The passphrase for the settings file</param>
    /// <param name="cancellationToken">The cancellation token to use for the process</param>
    /// <returns>The settings for the machine</returns>
    private static async Task<Settings> RegisterAsync(string registrationUrl, string settingsFile, string? settingsPasshrase, CancellationToken cancellationToken)
    {
        var settings = Settings.Load(settingsFile, settingsPasshrase);
        if (string.IsNullOrWhiteSpace(settings.JWT))
        {
            Log.WriteMessage(LogMessageType.Information, LogTag, "ClientNoJWT", "No JWT found in settings, starting in registration mode");
            using (var registration = new RegisterForRemote(registrationUrl, null, null, cancellationToken))
            {
                var registerClientData = await registration.RegisterAsync();
                if (registerClientData.RegistrationData != null)
                {
                    // The claim link is all that is needed to claim the machine, so it is only written to the console.
                    // The log can end up where others can read it, such as the Windows event log or syslog.
                    var agentExecutable = PackageHelper.GetExecutableName(PackageHelper.NamedExecutable.Agent);
                    Log.WriteMessage(LogMessageType.Information, LogTag, "ClientRegistered", $"Machine registered and waiting to be claimed. The claim link is only written to the console. To claim the machine, run \"{agentExecutable} register\" in a terminal and open the link it shows, then restart the agent. Alternatively, start the agent with a pre-authorized registration link from the console, using --agent-registration-url.");
                    Console.WriteLine($"Claim the machine by visiting: {registerClientData.RegistrationData.ClaimLink}");

                    try
                    {
                        Library.Utility.UrlUtility.OpenURL(registerClientData.RegistrationData.ClaimLink);
                    }
                    catch (Exception ex)
                    {
                        Log.WriteMessage(LogMessageType.Warning, LogTag, "ClientClaimLink", ex, "Failed to open the claim link in system browser");
                    }
                }
                var claimedClientData = await registration.ClaimAsync();

                Log.WriteMessage(LogMessageType.Information, LogTag, "ClientClaimed", "Machine claimed, saving JWT");

                // Persist any registration settings alongside the claimed credentials so they are applied
                // once the local webserver is actually running (and so register-only mode exits immediately).
                settings = PersistClaimedRegistration(settings, claimedClientData);
            }
        }
        else if (settings.Key != null && !settings.Key.IsBlacklisted && !Settings.IsEncrypted(settingsFile))
        {
            // A file written before there was a key is encrypted the first time it is read with one
            Log.WriteMessage(LogMessageType.Information, LogTag, "AgentSettingsEncrypted", "Encrypting the agent settings file");
            settings.Save();
        }

        return settings;
    }

    internal static Settings PersistClaimedRegistration(Settings settings, ClaimedClientData claimedClientData)
    {
        var updated = settings with
        {
            JWT = claimedClientData.JWT,
            ServerUrl = claimedClientData.ServerUrl,
            SettingsEncryptionKey = claimedClientData.LocalEncryptionKey,
            ServerCertificates = claimedClientData.ServerCertificates,
            CertificateUrl = claimedClientData.CertificateUrl
        };
        updated = updated.WithPendingSettings(claimedClientData.Settings);
        updated.Save();
        return updated;
    }

    /// <summary>
    /// Starts the local webserver in locked down mode, restarting on crashes
    /// </summary>
    /// <param name="agentConfig">The agent configuration</param>
    /// <param name="applicationSettings">The application settings for the server</param>
    /// <param name="settings">The settings for the agent</param>
    /// <param name="cancellationToken">The cancellation token that stops the server</param>
    /// <returns>An awaitable task</returns>
    private static async Task StartLocalServerAsync(CommandLineArguments agentConfig, IApplicationSettings applicationSettings, Settings settings, CancellationToken cancellationToken)
    {
        // TODO: Look into pipes for Kestrel to prevent network access

        string? settingsEncryptionKey = null;

        // Prefer the local key for the settings encryption
        if (!string.IsNullOrWhiteSpace(agentConfig.SettingsEncryptionKey))
            settingsEncryptionKey = agentConfig.SettingsEncryptionKey;
        // Otherwise use server provided key
        else if (!string.IsNullOrWhiteSpace(settings.SettingsEncryptionKey))
            settingsEncryptionKey = settings.SettingsEncryptionKey;

        var args = BuildServerArguments(agentConfig, settingsEncryptionKey);

        // Set the global origin
        applicationSettings.Origin = "Agent";

        // Start the server
        await RunServerAsync(applicationSettings, args, cancellationToken);
    }

    /// <summary>
    /// Builds the commandline arguments for the hosted webserver
    /// </summary>
    /// <param name="agentConfig">The agent configuration</param>
    /// <param name="settingsEncryptionKey">The settings encryption key to pass on, if any</param>
    /// <returns>The arguments for the webserver</returns>
    internal static string[] BuildServerArguments(CommandLineArguments agentConfig, string? settingsEncryptionKey)
    {
        // Helper method to support empty arguments
        static string EncodeOption(string option, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";

            return $"{option}={value}";
        }

        // Disable extensions for websocket, until it is supported by the relay
        var disabledExtensions = SystemInfoProvider.SupportedAPIExtensions
            .Where(x => x.Contains(":websocket") || x.Contains(":subscribe:"));

        // Lock down the instance, reset tokens and password,
        // and forward relevant settings from agent to the webserver
        return new[] {
            EncodeOption("--webservice-interface", agentConfig.WebserviceInterface),
            EncodeOption("--webservice-password", agentConfig.WebservicePassword),
            EncodeOption("--webservice-port", agentConfig.WebservicePort),
            EncodeOption("--webservice-reset-jwt-config", agentConfig.WebserviceResetJwtConfig.ToString()),
            EncodeOption("--webservice-allowed-hostnames", agentConfig.WebserviceAllowedHostnames),
            EncodeOption("--webservice-api-only", agentConfig.WebserviceApiOnly.ToString()),
            EncodeOption("--webservice-disable-signin-tokens", agentConfig.WebserviceDisableSigninTokens.ToString()),
            EncodeOption("--disable-db-encryption", agentConfig.DisableDbEncryption.ToString()),
            EncodeOption($"--{SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION}", agentConfig.DisableDefaultSecretProvider.ToString()),
            EncodeOption($"--{SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION}", agentConfig.DisableSecretProvider.ToString()),
            EncodeOption("--ping-pong-keepalive", agentConfig.PingPongKeepalive.ToString()),
            EncodeOption("--settings-encryption-key", settingsEncryptionKey),
            EncodeOption("--webservice-disable-api-extensions", string.Join(",", disabledExtensions)),
            EncodeOption($"--{DataFolderManager.ALLOW_INSECURE_DATAFOLDER_OPTION}", agentConfig.AllowInsecureDatafolder.ToString()),
            EncodeOption("--reduced-reporting", agentConfig.ReducedReporting?.ToString()),
            EncodeOption($"--{Library.Utility.OAuthServerAllowList.OAUTH_ALLOWED_SERVERS_OPTION}", agentConfig.OAuthAllowedServers)
            }
            .WhereNotNullOrWhiteSpace()
            .ToArray();
    }
}

