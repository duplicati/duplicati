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
using Duplicati.Library.Utility;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;


namespace Duplicati.WebserverCore.Services.Settings;

public class SettingsService(Connection connection, IJWTConfigProvider jwtConfigProvider) : ISettingsService
{
    /// <summary>
    /// Legacy guarded options that are no longer consts, but should be guarded anyway
    /// to protect older databases
    /// </summary>
    private static readonly string[] LEGACY_GUARDED_OPTIONS =
        ["server-passphrase-trayicon-hash", "server-passphrase-trayicon-salt"];

    /// <summary>
    /// Options that should not be returned to the client for security reasons
    /// </summary>
    private static readonly IReadOnlySet<string> GUARDED_OUTPUT =
        typeof(Server.Database.ServerSettings.CONST)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.GetCustomAttributes(typeof(GuardedOutputAttribute), false).Any())
        .Select(f => f.GetValue(null)?.ToString())
        .Concat(LEGACY_GUARDED_OPTIONS)
        .WhereNotNullOrWhiteSpace()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Options that should not be set by the client
    /// </summary>
    private static readonly IReadOnlySet<string> GUARDED_INPUT =
        typeof(Server.Database.ServerSettings.CONST)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.GetCustomAttributes(typeof(GuardedInputAttribute), false).Any())
        .Select(f => f.GetValue(null)?.ToString())
        .Concat(LEGACY_GUARDED_OPTIONS)
        .WhereNotNullOrWhiteSpace()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Options that are reported as boolean values, but are stored as strings
    /// </summary>
    private static readonly IReadOnlySet<string> BOOLEAN_MAPPED_OUTPUT =
        typeof(Server.Database.ServerSettings.CONST)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.GetCustomAttributes(typeof(BooleanOutputAttribute), false).Any())
        .Select(f => f.GetValue(null)?.ToString())
        .WhereNotNullOrWhiteSpace()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Abstractions.ServerSettings GetSettings()
        => new Abstractions.ServerSettings(connection.ApplicationSettings);

    public Dictionary<string, string?> GetSettingsMasked()
    {
        // Join server settings and global settings
        var dict =
            connection.GetSettings(Connection.SERVER_SETTINGS_ID)
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .Union(
                    connection.Settings
                    .Where(x => !string.IsNullOrWhiteSpace(x.Name) && x.Name.StartsWith("--", StringComparison.Ordinal))
                )
                .DistinctBy(x => x.Name)
                .ToDictionary(x => x.Name, x => x.Value);

        // Handle boolean mapped values
        var booleanMap = BOOLEAN_MAPPED_OUTPUT
            .Where(x => dict.ContainsKey(x))
            .ToDictionary(x => x, x => (!string.IsNullOrWhiteSpace(dict[x])).ToString());

        foreach (var key in GUARDED_OUTPUT)
            dict.Remove(key);

        // The global options that hold a secret are not returned to the client
        foreach (var key in dict.Keys.Where(IsGlobalOption).ToList())
            dict[key] = Connection.MaskPasswordOption(key, dict[key]);

        // Replace boolean mapped values, emit even if they are guarded
        foreach (var kvp in booleanMap)
            dict[kvp.Key] = kvp.Value;

        return dict;
    }

    /// <summary>
    /// Checks if a setting is a global option, which is applied to every backup
    /// </summary>
    /// <param name="key">The name of the setting</param>
    /// <returns><c>true</c> if the setting is a global option; otherwise <c>false</c></returns>
    private static bool IsGlobalOption(string key)
        => key.StartsWith("--", StringComparison.Ordinal);

    /// <summary>
    /// Checks if a value sent for a global option is the placeholder that was returned in
    /// place of the stored secret, which means that the client did not change the option.
    /// A placeholder for an option that is not stored cannot be restored, so it is rejected.
    /// </summary>
    /// <param name="key">The name of the global option</param>
    /// <param name="value">The value sent by the client</param>
    /// <param name="isStored">Whether the option has a stored value</param>
    /// <returns><c>true</c> if the stored value is to be kept; otherwise <c>false</c></returns>
    private static bool KeepsStoredSecret(string key, string? value, bool isStored)
    {
        if (!Connection.IsPasswordPlaceholder(value))
            return false;

        if (!isStored)
            throw new BadRequestException($"The stored value for {key} was not found, please enter it again");

        return true;
    }

    /// <summary>
    /// Sets the webserver password and resets the JWT configuration,
    /// so all tokens issued with the previous password stop working immediately
    /// </summary>
    /// <param name="password">The new password</param>
    private void SetWebserverPassword(string password)
    {
        connection.ApplicationSettings.SetWebserverPassword(password);
        jwtConfigProvider.Reset();
    }

    public void PatchSettingsMasked(Dictionary<string, object?>? values)
    {
        if (values == null)
            throw new BadRequestException("No values provided");

        var passphrase = values.GetValueOrDefault(Server.Database.ServerSettings.CONST.SERVER_PASSPHRASE)?.ToString();
        foreach (var key in GUARDED_INPUT.Concat(BOOLEAN_MAPPED_OUTPUT))
            values.Remove(key);

        if (values.TryGetValue(Server.Database.ServerSettings.CONST.REDUCED_REPORTING, out var reducedReportingValue))
            EnsureReducedReportingCanBeSet(reducedReportingValue?.ToString());

        var pauseScheduleKey = values.Keys.FirstOrDefault(x => string.Equals(x, Server.Database.ServerSettings.CONST.PAUSE_SCHEDULE, StringComparison.OrdinalIgnoreCase));
        if (pauseScheduleKey != null)
            EnsurePauseScheduleIsValid(values[pauseScheduleKey]?.ToString());

        // Split into server settings and global settings
        var serversettings = values.Where(x => !string.IsNullOrWhiteSpace(x.Key) && !x.Key.StartsWith("--", StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value?.ToString());

        var globalsettings = values.Where(x => !string.IsNullOrWhiteSpace(x.Key) && x.Key.StartsWith("--", StringComparison.Ordinal));

        // The global options are checked before anything is saved, so a change that is refused changes nothing
        Setting[]? updatedGlobalSettings = null;
        if (globalsettings.Any())
        {
            // Update based on inputs
            var previous = connection.Settings;
            var existing = connection.Settings.ToDictionary(x => x.Name, x => x);
            foreach (var g in globalsettings)
                if (g.Value == null)
                    existing.Remove(g.Key);
                else if (KeepsStoredSecret(g.Key, g.Value.ToString(), existing.ContainsKey(g.Key)))
                    continue;
                else
                {
                    if (existing.ContainsKey(g.Key))
                        existing[g.Key].Value = g.Value?.ToString();
                    else
                        existing[g.Key] = new Setting() { Name = g.Key, Value = g.Value?.ToString() };
                }

            updatedGlobalSettings = existing.Select(x => (Setting)x.Value).ToArray();
            RequireSecretsKeepTheirServer(previous, updatedGlobalSettings, globalsettings.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value?.ToString())));
        }

        if (!string.IsNullOrWhiteSpace(passphrase))
            SetWebserverPassword(passphrase);
        if (serversettings.Any())
            connection.ApplicationSettings.UpdateSettings(serversettings, false);
        if (updatedGlobalSettings != null)
            connection.Settings = updatedGlobalSettings;
    }

    /// <summary>
    /// Refuses a change to the global options that sends a stored secret to another server.
    /// A stored secret is kept when the placeholder is sent for it, and when it is not sent at all,
    /// so only a secret that is sent with a value was entered by the caller.
    /// </summary>
    /// <param name="previous">The global options before the change</param>
    /// <param name="updated">The global options after the change</param>
    /// <param name="sent">The global options that were sent</param>
    private void RequireSecretsKeepTheirServer(IEnumerable<Server.Serialization.Interface.ISetting> previous, IEnumerable<Server.Serialization.Interface.ISetting> updated, IEnumerable<KeyValuePair<string, string?>> sent)
    {
        var entered = Server.SecretDestinations.EnteredSecrets(sent.Select(x => new Setting() { Name = x.Key, Value = x.Value ?? "" }));
        try
        {
            // The list of backups does not have their settings
            var backups = connection.Backups
                .Select(x => x.ID == null ? null : connection.GetBackup(x.ID))
                .OfType<Server.Serialization.Interface.IBackup>()
                .Concat(connection.TemporaryBackups);
            Server.SecretDestinations.RequireSameForServerSettings(previous, updated, entered, backups);
        }
        catch (Library.Interface.UserInformationException ex)
        {
            throw new BadRequestException(ex.Message);
        }
    }

    public string? GetSettingMasked(string key)
    {
        if (BOOLEAN_MAPPED_OUTPUT.Contains(key))
        {
            var value = connection.GetSettings(Connection.SERVER_SETTINGS_ID)
                .FirstOrDefault(x => string.Equals(key, x.Name, StringComparison.OrdinalIgnoreCase))?.Value;
            return (!string.IsNullOrWhiteSpace(value)).ToString();
        }

        if (GUARDED_OUTPUT.Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)))
            throw new NotFoundException("Key not found");

        if (IsGlobalOption(key))
            return Connection.MaskPasswordOption(key, connection.Settings.FirstOrDefault(x => string.Equals(key, x.Name, StringComparison.OrdinalIgnoreCase))?.Value);

        return connection.GetSettings(Connection.SERVER_SETTINGS_ID).FirstOrDefault(x => string.Equals(key, x.Name, StringComparison.OrdinalIgnoreCase))?.Value;
    }

    public void PatchSettingMasked(string key, string value)
    {
        if (key == Server.Database.ServerSettings.CONST.SERVER_PASSPHRASE)
        {
            SetWebserverPassword(value);
            return;
        }

        if (GUARDED_INPUT.Contains(key) || BOOLEAN_MAPPED_OUTPUT.Contains(key))
            throw new BadRequestException($"Cannot update {key} setting");

        if (string.Equals(key, Server.Database.ServerSettings.CONST.REDUCED_REPORTING, StringComparison.OrdinalIgnoreCase))
            EnsureReducedReportingCanBeSet(value);

        if (string.Equals(key, Server.Database.ServerSettings.CONST.PAUSE_SCHEDULE, StringComparison.OrdinalIgnoreCase))
            EnsurePauseScheduleIsValid(value);

        if (key.StartsWith("--", StringComparison.Ordinal))
        {
            var previous = connection.Settings;
            var settings = connection.Settings.ToList();

            var prop = settings.FirstOrDefault(x => string.Equals(key, x.Name, StringComparison.OrdinalIgnoreCase));
            if (KeepsStoredSecret(key, value, prop != null))
                return;

            if (prop == null)
                settings.Add(prop = new Server.Database.Setting() { Name = key, Value = value });
            else
                prop.Value = value;

            RequireSecretsKeepTheirServer(previous, settings, [new KeyValuePair<string, string?>(key, value)]);

            connection.Settings = settings.ToArray();
        }
        else
        {
            var dict = new Dictionary<string, string?>
            {
                { key,  value }
            };
            connection.ApplicationSettings.UpdateSettings(dict, false);
        }
    }

    /// <summary>
    /// Rejects a pause schedule that cannot be read, so that it is not stored and then ignored
    /// </summary>
    /// <param name="value">The schedule</param>
    private static void EnsurePauseScheduleIsValid(string? value)
    {
        try
        {
            Server.LiveControls.ParsePauseSchedule(value);
        }
        catch (Exception ex) when (ex is FormatException || ex is OverflowException)
        {
            throw new BadRequestException($"The pause schedule is not valid: {ex.Message}");
        }
    }

    /// <summary>
    /// reduced reporting enforced by the console cannot be switched off locally. Switching it on
    /// locally is always allowed, and so is any change while the console does not enforce it.
    /// </summary>
    /// <param name="value">The value the operator setting is about to take</param>
    private void EnsureReducedReportingCanBeSet(string? value)
    {
        var enable = Library.Utility.Utility.ParseBool(value, false);
        if (!enable && connection.ApplicationSettings.ReducedReportingSetByConsole)
            throw new BadRequestException("reduced reporting is enforced by the console and cannot be disabled locally");
    }
}