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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;

namespace Duplicati.Library.AutoUpdater;

/// <summary>
/// Utility class for loading the preload settings
/// </summary>
public static class PreloadSettingsLoader
{
    /// <summary>
    /// The environment variable to specify the preload settings file
    /// </summary>
    private const string PreloadSettingsEnvVar = "DUPLICATI_PRELOAD_SETTINGS";
    /// <summary>
    /// The environment variable to enable debug output for preload settings
    /// </summary>
    private const string PreloadSettingsDebugEnvVar = "DUPLICATI_PRELOAD_SETTINGS_DEBUG";
    /// <summary>
    /// The marker for any executable
    /// </summary>
    private const string AnyExecutableMarker = "*";

    /// <summary>
    /// Cached value for toggling debug code. A value such as 0 or false turns it off;
    /// any other value that is set turns it on.
    /// </summary>
    private static readonly bool PreloadDebug = IsDebugEnabled(Environment.GetEnvironmentVariable(PreloadSettingsDebugEnvVar));

    /// <summary>
    /// Reads the value of the debug environment variable
    /// </summary>
    /// <param name="value">The value of the environment variable</param>
    /// <returns><c>true</c> if the debug output is turned on</returns>
    internal static bool IsDebugEnabled(string? value)
        => Utility.Utility.ParseBool(value, () => !string.IsNullOrWhiteSpace(value));

    /// <summary>
    /// The file name for the preload settings
    /// </summary>
    private const string FILE_NAME = "preload.json";

    /// <summary>
    /// The path for preload settings specified with an environment variable
    /// </summary>
    private static readonly string PreloadSettingsFile = Environment.GetEnvironmentVariable(PreloadSettingsEnvVar) ?? "";

    /// <summary>
    /// Paths that are suited for portable installations
    /// </summary>
    private static readonly string[] PortablePreloadPaths = new string[] {
    
        // The path for preload settings with the install directory
        Path.Combine(
            Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "",
            FILE_NAME
        ),

        // The path for preload settings specified with an environment variable
        PreloadSettingsFile,
    }
    .Where(x => !string.IsNullOrEmpty(x))
    .Distinct()
    .ToArray();

    /// <summary>
    /// The preload paths to search for settings in.
    /// Each path is checked and applied to obtain the final settings.
    /// Later paths take precedence over earlier ones, so the env variable is most specific.
    /// These are statically loaded so the preload cannot change the settings after startup.
    /// </summary>
    private static readonly string[] PreloadPaths = new string[]
    {
        // User-context path for preload settings,
        // the same default path as where other data is stored.
        // This is the data folder, which is verified and locked down to the current user,
        // so a preload file placed here cannot be tampered with by an untrusted user.
        Path.Combine(DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly), FILE_NAME),
    }
    .Concat(PortablePreloadPaths)
    .Where(x => !string.IsNullOrEmpty(x))
    .Distinct()
    .ToArray();

    /// <summary>
    /// The shared locations that were searched for preload settings before 2.3.0.107.
    /// They are no longer read, because a user other than the one running Duplicati can write there.
    /// </summary>
    private static readonly string[] LegacyPreloadPaths = new string[]
    {
        // macOS reports CommonApplicationData as /usr/share
        OperatingSystem.IsMacOS()
            ? ""
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Duplicati", FILE_NAME),

        OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()
            ? Path.Combine("/usr/local/share", "Duplicati", FILE_NAME)
            : "",
    }
    .Where(x => Path.IsPathRooted(x))
    .Distinct()
    .ToArray();

    /// <summary>
    /// Gets the preload settings files that exist in a location that is no longer read
    /// </summary>
    /// <returns>The full paths of the files</returns>
    public static IReadOnlyList<string> GetIgnoredLegacyPreloadFiles()
        => FindIgnoredLegacyFiles(LegacyPreloadPaths, GetSearchPaths(DataFolderManager.PORTABLE_MODE, PreloadSettingsFile, PreloadPaths, PortablePreloadPaths).paths, File.Exists);

    /// <summary>
    /// Finds the legacy preload settings files that exist and are not searched
    /// </summary>
    /// <param name="legacyPaths">The legacy locations</param>
    /// <param name="searchedPaths">The paths that are searched</param>
    /// <param name="exists">Checks if a file exists</param>
    /// <returns>The legacy files that are not read</returns>
    internal static IReadOnlyList<string> FindIgnoredLegacyFiles(IEnumerable<string> legacyPaths, IEnumerable<string> searchedPaths, Func<string, bool> exists)
    {
        // The data folder can be the legacy folder, such as for a Windows service
        var searched = new HashSet<string>(
            searchedPaths.Where(Path.IsPathRooted).Select(Path.GetFullPath),
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        return legacyPaths
            .Where(Path.IsPathRooted)
            .Select(Path.GetFullPath)
            .Where(path => !searched.Contains(path) && exists(path))
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Configures the preload settings for the given executable
    /// </summary>
    /// <param name="arguments">The source commandline arguments</param>
    /// <param name="executable">The executable to match</param>
    public static void ConfigurePreloadSettings(ref string[] arguments, PackageHelper.NamedExecutable executable)
        => ConfigurePreloadSettings(ref arguments, executable, out _);

    /// <summary>
    /// Configures the preload settings for the given executable
    /// </summary>
    /// <param name="arguments">The source commandline arguments</param>
    /// <param name="executable">The executable to match</param>
    /// <param name="dbsettings">The database settings</param>
    public static void ConfigurePreloadSettings(ref string[] arguments, PackageHelper.NamedExecutable executable, out Dictionary<string, string?> dbsettings)
    {
        ConfigureApplicationName();

        var (env, args, db) = GetExecutableMergedSettings(executable, DataFolderManager.PORTABLE_MODE);

        dbsettings = db;
        ApplyEnvironmentVariables(env);
        ApplyPreloadArguments(ref arguments, args);
    }

    /// <summary>
    /// Applies the arguments from the preload settings. The options that choose the data folder,
    /// and whether an insecure one is accepted, are read from the process command line and
    /// environment before the arguments reach the program, so they are also applied as the
    /// environment variables they can be given as. Like the other preload settings, they do not
    /// overwrite a variable that is already set, and the command line still wins.
    /// </summary>
    /// <param name="arguments">The source commandline arguments</param>
    /// <param name="args">The arguments from the preload settings</param>
    internal static void ApplyPreloadArguments(ref string[] arguments, List<string> args)
    {
        arguments ??= [];
        // An option that is already given is not taken from the preload settings
        var given = new HashSet<string>(arguments.Select(GetArgumentName), StringComparer.OrdinalIgnoreCase);
        var applied = args.Where(x => !given.Contains(GetArgumentName(x))).ToList();

        ApplyCommandLineArguments(ref arguments, args);
        ApplyEnvironmentVariables(GetEarlyOptionVariables(applied));
    }

    /// <summary>
    /// Finds the options in the arguments that are read before the arguments reach the program
    /// </summary>
    /// <param name="args">The arguments</param>
    /// <returns>The environment variables for the options that are given, with their values</returns>
    internal static Dictionary<string, string> GetEarlyOptionVariables(IReadOnlyList<string> args)
    {
        var options = new (string Option, string Variable)[] {
            (DataFolderManager.PORTABLE_MODE_OPTION, DataFolderManager.GetOptionVariableName(DataFolderManager.PORTABLE_MODE_OPTION)),
            (DataFolderManager.SERVER_DATAFOLDER_OPTION, DataFolderManager.GetOptionVariableName(DataFolderManager.SERVER_DATAFOLDER_OPTION)),
            (Util.AllowInsecureDatafolderOption, Util.AllowInsecureDatafolderEnvVar),
        };

        var result = new Dictionary<string, string>();
        foreach (var (option, variable) in options)
        {
            var value = FindOptionValue(args, option);
            if (value != null)
                result[variable] = value;
        }
        return result;
    }

    /// <summary>
    /// Finds the value of an option in the arguments, read as the data folder options are read
    /// from the command line: the last one counts, and a flag without a value is true
    /// </summary>
    /// <param name="args">The arguments</param>
    /// <param name="option">The option, without the leading dashes</param>
    /// <returns>The value, or null if the option is not given</returns>
    private static string? FindOptionValue(IReadOnlyList<string> args, string option)
    {
        var opt = $"--{option}";
        for (var i = args.Count - 1; i >= 0; i--)
        {
            var token = args[i];
            if (token.StartsWith(opt + "=", StringComparison.OrdinalIgnoreCase))
                return token[(opt.Length + 1)..].Trim('"');
            if (string.Equals(token, opt, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : "true";
        }
        return null;
    }

    /// <summary>
    /// Gives the translated strings the name of the application, so a build with another name shows that name.
    /// Every executable calls <see cref="ConfigurePreloadSettings(ref string[], PackageHelper.NamedExecutable)"/> first, so this is the one place it is set.
    /// </summary>
    internal static void ConfigureApplicationName()
        => Localization.LocalizationService.AppName = AutoUpdateSettings.AppName;

    /// <summary>
    /// A path that is searched for preload settings
    /// </summary>
    /// <param name="Path">The full path to the preload settings file</param>
    /// <param name="Exists"><c>true</c> if the file exists and is read when an executable starts</param>
    public sealed record PreloadSettingsPath(string Path, bool Exists);

    /// <summary>
    /// Gets the paths that are searched for preload settings, in the order they are applied,
    /// so later paths take precedence over earlier ones
    /// </summary>
    /// <returns>The searched paths</returns>
    public static IReadOnlyList<PreloadSettingsPath> GetPreloadSettingsPaths()
        => DescribeSearchPaths(GetSearchPaths(DataFolderManager.PORTABLE_MODE, PreloadSettingsFile, PreloadPaths, PortablePreloadPaths).paths);

    /// <summary>
    /// Describes the given search paths, telling which of them are read
    /// </summary>
    /// <param name="paths">The paths to describe</param>
    /// <returns>The described paths</returns>
    internal static IReadOnlyList<PreloadSettingsPath> DescribeSearchPaths(IEnumerable<string> paths)
        => paths
            .Select(path => new PreloadSettingsPath(path, Path.IsPathRooted(path) && File.Exists(path)))
            .ToArray();

    /// <summary>
    /// Selects the paths to search for preload settings
    /// </summary>
    /// <param name="portableMode">The portable mode flag</param>
    /// <param name="preloadSettingsFile">The value of the preload settings environment variable</param>
    /// <param name="preloadPaths">The paths searched outside portable mode</param>
    /// <param name="portablePreloadPaths">The paths searched in portable mode</param>
    /// <returns>The paths to search, and <c>true</c> if the environment variable replaces all other paths</returns>
    internal static (string[] paths, bool isExplicitOverride) GetSearchPaths(bool portableMode, string preloadSettingsFile, string[] preloadPaths, string[] portablePreloadPaths)
    {
        var paths = preloadPaths;
        if (portableMode)
        {
            if (PreloadDebug)
                Console.WriteLine("Portable mode detected, using portable preload paths only");
            paths = portablePreloadPaths;
        }

        if (!string.IsNullOrWhiteSpace(preloadSettingsFile) && preloadSettingsFile.StartsWith("!"))
        {
            if (PreloadDebug)
                Console.WriteLine($"Preload settings file specified with environment variable and exclamation mark, ignoring others");
            return (new[] { preloadSettingsFile.Substring(1) }, true);
        }

        return (paths, false);
    }

    /// <summary>
    /// Gets the argument name from the given argument
    /// </summary>
    /// <param name="arg">The argument to get the name from</param>
    /// <returns>The argument name</returns>
    private static string GetArgumentName(string arg)
        => arg.Split('=', 2)[0];


    /// <summary>
    /// Gets the merged settings for the given executable
    /// </summary>
    /// <param name="executable">The executable to get settings for</param>
    /// <param name="portableMode">The portable mode flag</param>
    /// <returns>The merged settings</returns>
    private static (Dictionary<string, string> env, List<string> args, Dictionary<string, string?> db) GetExecutableMergedSettings(PackageHelper.NamedExecutable executable, bool portableMode)
    {
        // Collect settings in generic and specific dictionaries
        // The executable-specific settings take precedence over the generic ones,
        // but the loading order is used so that the most specific file is loaded last

        var env_generic = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var env_specific = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var args_generic = new List<string>();
        var args_specific = new List<string>();

        var db_generic = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var db_specific = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var exename = MapExecutableName(executable);

        void MergeDicts(Dictionary<string, string?> target, Dictionary<string, string?>? source)
        {
            if (source != null)
                foreach (var kvp in source)
                    target[kvp.Key] = kvp.Value;
        }

        var (paths, isExplicitOverride) = GetSearchPaths(portableMode, PreloadSettingsFile, PreloadPaths, PortablePreloadPaths);

        // Portable preload paths are user-controlled (install directory or env var),
        // so the security check is skipped for files in those locations.
        var portablePathSet = new HashSet<string>(PortablePreloadPaths, StringComparer.OrdinalIgnoreCase);

        foreach (var path in paths)
        {
            if (!Path.IsPathRooted(path))
            {
                if (PreloadDebug)
                    Console.WriteLine($"Preload settings path is not rooted, ignoring: {path}");
                continue;
            }

            if (!File.Exists(path))
            {
                if (PreloadDebug)
                    Console.WriteLine($"Preload settings file does not exist, ignoring: {path}");
                continue;
            }

            // Verify that preload files in shared locations have restricted permissions.
            // The security check is skipped for:
            //   - Portable mode (all paths are user-controlled)
            //   - The "!" prefix explicit env var override
            //   - Files located alongside the binaries (install directory) or specified via env var,
            //     since those are user-controlled locations even when not in portable mode.
            if (!portableMode && !isExplicitOverride && !portablePathSet.Contains(path))
                VerifyPreloadFileSecurity(path);

            var settings = LoadSettings(path);

            if (settings == null)
                continue;

            if (settings.db != null)
            {
                if (settings.db.TryGetValue(AnyExecutableMarker, out var entry))
                    MergeDicts(db_generic, entry);

                if (exename != AnyExecutableMarker && settings.db.TryGetValue(exename, out entry))
                    MergeDicts(db_specific, entry);
            }

            if (settings.env != null)
            {
                if (settings.env.TryGetValue(AnyExecutableMarker, out var entry))
                    MergeDicts(env_generic, entry);

                if (exename != AnyExecutableMarker && settings.env.TryGetValue(exename, out entry))
                    MergeDicts(env_specific, entry);
            }

            if (settings.args != null)
            {
                if (settings.args.TryGetValue(AnyExecutableMarker, out var entry))
                    args_generic.AddRange(entry ?? []);

                if (exename != AnyExecutableMarker && settings.args.TryGetValue(exename, out entry))
                    args_specific.AddRange(entry ?? []);
            }
        }

        // Merge specific settings into generic ones
        foreach (var kvp in db_specific)
            db_generic[kvp.Key] = kvp.Value;
        foreach (var kvp in env_specific)
            env_generic[kvp.Key] = kvp.Value;

        args_generic.AddRange(args_specific);

        // Remove duplicates from the arguments, keeping the last value for each name in last-occurrence order
        var args = DeduplicateArguments(args_generic);

        var env = env_generic.ToDictionary(x => x.Key, x => x.Value ?? "");
        return (env, args, db_generic);
    }

    /// <summary>
    /// Deduplicates arguments by name (case-insensitive), keeping the last occurrence of each argument
    /// in the order of those last occurrences.
    /// </summary>
    internal static List<string> DeduplicateArguments(IReadOnlyList<string> source)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var args = new List<string>(source.Count);
        for (var i = source.Count - 1; i >= 0; i--)
        {
            var value = source[i];
            if (seen.Add(GetArgumentName(value)))
                args.Add(value);
        }

        args.Reverse();
        return args;
    }

    /// <summary>
    /// Applies loaded environment variables, but does not overwrite existing ones.
    /// A variable that is set with another casing of the name counts as existing.
    /// </summary>
    /// <param name="env">The environment variables to apply</param>
    internal static void ApplyEnvironmentVariables(Dictionary<string, string> env)
    {
        // The names are case sensitive on Linux and macOS, but the variables with the application name
        // in them are read in either casing, with the upper case name first. A preload value in one
        // casing would then replace a value that is set in the environment with the other casing.
        var current = new HashSet<string>(Environment.GetEnvironmentVariables().Keys.OfType<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in env)
            if (current.Add(kvp.Key))
                Environment.SetEnvironmentVariable(kvp.Key, kvp.Value ?? "");
    }

    /// <summary>
    /// Applies loaded commandline arguments, but does not overwrite existing ones
    /// </summary>
    /// <param name="arguments">The source commandline arguments</param>
    /// <param name="args">The arguments to apply</param>
    private static void ApplyCommandLineArguments(ref string[] arguments, List<string> args)
    {
        arguments ??= [];
        var existing = new HashSet<string>(arguments.Select(GetArgumentName), StringComparer.OrdinalIgnoreCase);
        var result = arguments.ToList();

        foreach (var value in args)
            if (!existing.Contains(GetArgumentName(value)))
                result.Add(value);

        arguments = result.ToArray();
    }

    /// <summary>
    /// Loads the settings from the given path
    /// </summary>
    /// <param name="path">The path to load settings from</param>
    /// <returns>The loaded settings, or null if an error occurred</returns>
    private static PreloadSettingsRoot? LoadSettings(string path)
    {
        try
        {
            var result = JsonSerializer.Deserialize<PreloadSettingsRoot>(File.ReadAllText(path));
            if (PreloadDebug)
            {
                if (result == null)
                {
                    if (PreloadDebug)
                        Console.WriteLine($"Loaded empty preload settings from {path}");
                    return null;
                }

                var jsData = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
                var unmatched_keys = jsData.EnumerateObject().Select(x => x.Name).Except(["db", "env", "args"]);
                if (PreloadDebug)
                {
                    if (unmatched_keys.Any())
                        Console.WriteLine($"Unexpected key(s) in preload settings: {string.Join(", ", unmatched_keys)}");

                    Console.WriteLine($"Loaded preload settings from {path}");
                }

                var allowedSources = Enum.GetValues<PackageHelper.NamedExecutable>()
                    .Select(MapExecutableName)
                    .Append(AnyExecutableMarker)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var unmatched_db = result.db?.Keys.Where(x => !allowedSources.Contains(x)) ?? [];
                var unmatched_env = result.env?.Keys.Where(x => !allowedSources.Contains(x)) ?? [];
                var unmatched_args = result.args?.Keys.Where(x => !allowedSources.Contains(x)) ?? [];

                if (PreloadDebug)
                {
                    if (unmatched_db.Any())
                        Console.WriteLine($"Found unknown executable name(s) in db preload settings: {string.Join(", ", unmatched_db)}");
                    if (unmatched_env.Any())
                        Console.WriteLine($"Found unknown executable name(s) in env preload settings: {string.Join(", ", unmatched_env)}");
                    if (unmatched_args.Any())
                        Console.WriteLine($"Found unknown executable name(s) in args preload settings: {string.Join(", ", unmatched_args)}");
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            // Logging is usually not set up at this point
            if (PreloadDebug)
                Console.WriteLine($"Failed to load preload settings from {path}: {ex}");

            return null;
        }
    }

    /// <summary>
    /// Verifies that the parent directory of a preload settings file in a shared location
    /// has restricted permissions unless the user has
    /// opted in with <c>--allow-insecure-datafolder</c>.
    /// </summary>
    /// <param name="path">The path to the preload settings file.</param>
    private static void VerifyPreloadFileSecurity(string path)
    {
        try
        {
            // The parent directory is the trust boundary: if an attacker can write to the
            // directory, they can create or replace the file regardless of the file's own ACL.
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;

            if (SystemIO.IO_OS.DirectoryHasPermissionUserRWOnly(new PathString(dir), false, out var dirDetail))
                return;

            if (!Util.AllowInsecureDataFolder() && !OperatingSystem.IsWindows() && new DirectoryInfo(dir).LinkTarget != null)
                throw new UserInformationException(
                    $"The directory '{dir}' holding the preload settings file '{path}' is a symbolic link, which is not accepted, because the link can be changed to point to another directory. " +
                    $"Replace the link with the directory it points to, " +
                    $"or run with --{Util.AllowInsecureDatafolderOption} to bypass this check if you understand the risks.",
                    "InsecurePreloadFilePermissions");

            if (!Util.AllowInsecureDataFolder())
                throw new UserInformationException(
                    $"The directory '{dir}' holding the preload settings file '{path}' is not securely protected ({dirDetail}). " +
                    $"A preload file can inject environment variables, command-line arguments, and database settings into the application, " +
                    $"so allowing untrusted write access to this directory is a security risk. " +
                    $"Restrict the permissions on the directory to the current user, SYSTEM and Administrators only, " +
                    $"or run with --{Util.AllowInsecureDatafolderOption} to bypass this check if you understand the risks.",
                    "InsecurePreloadFilePermissions");

            if (PreloadDebug)
                Console.WriteLine($"Preload settings directory '{dir}' is not securely protected ({dirDetail}), but --allow-insecure-datafolder is set, continuing.");
        }
        catch (UserInformationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // If we cannot read the permissions, log a warning but do not block startup,
            // as the directory may be on a filesystem that does not support ACLs (e.g. FAT32).
            if (PreloadDebug)
                Console.WriteLine($"Failed to verify preload directory permissions for '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Maps the executable name to the preload settings key
    /// </summary>
    /// <param name="exe">The executable to map</param>
    /// <returns>The mapped name</returns>
    internal static string MapExecutableName(PackageHelper.NamedExecutable exe)
        => exe switch
        {
            PackageHelper.NamedExecutable.TrayIcon => "tray",
            PackageHelper.NamedExecutable.CommandLine => "cli",
            PackageHelper.NamedExecutable.AutoUpdater => "autoupdater",
            PackageHelper.NamedExecutable.Server => "server",
            PackageHelper.NamedExecutable.WindowsService => "winservice",
            PackageHelper.NamedExecutable.BackendTool => "backendtool",
            PackageHelper.NamedExecutable.RecoveryTool => "recoverytool",
            PackageHelper.NamedExecutable.BackendTester => "backendtester",
            PackageHelper.NamedExecutable.SharpAESCrypt => "aescrypt",
            PackageHelper.NamedExecutable.Snapshots => "snapshots",
            PackageHelper.NamedExecutable.ServerUtil => "serverutil",
            PackageHelper.NamedExecutable.Service => "service",
            PackageHelper.NamedExecutable.Agent => "agent",
            PackageHelper.NamedExecutable.SecretTool => "secrettool",
            PackageHelper.NamedExecutable.SourceTool => "sourcetool",
            PackageHelper.NamedExecutable.DatabaseTool => "databasetool",
            PackageHelper.NamedExecutable.ConfigureTool => "configuretool",
            PackageHelper.NamedExecutable.SyncTool => "synctool",
            PackageHelper.NamedExecutable.AutoTuneTool => "autotunetool",
            _ => AnyExecutableMarker,
        };

    /// <summary>
    /// JSON root object for preload settings
    /// </summary>
    /// <param name="db">The database settings</param>
    /// <param name="env">The environment variables</param>
    /// <param name="args">The executable settings</param>
    private sealed record PreloadSettingsRoot(
        Dictionary<string, Dictionary<string, string?>>? db,
        Dictionary<string, Dictionary<string, string?>>? env,
        Dictionary<string, List<string>>? args
    );

}
