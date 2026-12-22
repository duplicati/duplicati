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

using System.Collections.Concurrent;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.WebserverCore.Endpoints.V2;

/// <summary>
/// Sends a test message with a report module, for the endpoints that let the user check the report settings
/// </summary>
internal static class ReportTestMessage
{
    /// <summary>
    /// The outcome of sending a test message
    /// </summary>
    /// <param name="Error">The error message, or null if the message was sent</param>
    /// <param name="StatusCode">The status code, "OK" if the message was sent</param>
    /// <param name="Log">The messages the module logged while sending</param>
    internal sealed record Outcome(string? Error, string StatusCode, string[] Log)
    {
        /// <summary>
        /// True if the message was sent
        /// </summary>
        public bool Success => Error == null;
    }

    /// <summary>
    /// Sends a test message
    /// </summary>
    /// <param name="connection">The database connection</param>
    /// <param name="applicationSettings">The application settings</param>
    /// <param name="moduleKey">The key of the report module</param>
    /// <param name="optionPrefix">The prefix of the options of the module, such as "send-mail-"</param>
    /// <param name="requestOptions">The options from the request</param>
    /// <param name="backupId">The id of a stored backup, used to fill in masked passwords</param>
    /// <param name="includeGlobalOptions">If the module options in the global settings are used</param>
    /// <param name="check">Checks the options before sending, and returns the error message and status code if they cannot work</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The outcome</returns>
    internal static async Task<Outcome> SendAsync(
        Connection connection,
        IApplicationSettings applicationSettings,
        string moduleKey,
        string optionPrefix,
        Dictionary<string, string?>? requestOptions,
        string? backupId,
        bool? includeGlobalOptions,
        Func<Dictionary<string, string?>, (string Error, string StatusCode)?> check,
        CancellationToken cancelToken)
    {
        if (Library.DynamicLoader.GenericLoader.GetModule(moduleKey) is not ITestMessageModule module)
            return new Outcome("The report module is not available", "module-not-found", []);

        Dictionary<string, string?> options;
        try
        {
            options = BuildOptions(connection, optionPrefix, requestOptions, backupId, includeGlobalOptions);
        }
        catch (UserInformationException ex)
        {
            return new Outcome(ex.Message, ex.HelpID ?? "invalid-options", []);
        }

        if (check(options) is { } failure)
            return new Outcome(failure.Error, failure.StatusCode, []);

        // Only messages from the module, and not the protocol log, which is logged as
        // profiling and has the login details
        var log = new ConcurrentQueue<string>();
        var moduleTag = Log.LogTagFromType(module.GetType());
        using (Log.StartScope(
            entry => log.Enqueue(entry.Exception == null
                ? entry.FormattedMessage
                : $"{entry.FormattedMessage} => {entry.Exception.Message}"),
            entry => entry.Level >= LogMessageType.Information && entry.FilterTag.Contains(moduleTag, StringComparison.Ordinal)))
        {
            try
            {
                await SecretProviderHelper.ApplySecretProviderAsync([], [], options, applicationSettings.SecretProvider, cancelToken).ConfigureAwait(false);
                await module.SendTestMessageAsync(options, cancelToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
            {
                // The client went away, so there is no one to answer
                throw;
            }
            catch (Exception ex)
            {
                return new Outcome(GetMessage(ex), "send-failed", log.ToArray());
            }
        }

        return new Outcome(null, "OK", log.ToArray());
    }

    /// <summary>
    /// Builds the options for the module from the request and the stored settings
    /// </summary>
    /// <param name="connection">The database connection</param>
    /// <param name="optionPrefix">The prefix of the options of the module</param>
    /// <param name="requestOptions">The options from the request; others than the module options are ignored</param>
    /// <param name="backupId">The id of a stored backup, used to fill in masked passwords</param>
    /// <param name="includeGlobalOptions">If the module options in the global settings are used</param>
    /// <returns>The options, with names without leading dashes</returns>
    internal static Dictionary<string, string?> BuildOptions(Connection connection, string optionPrefix, Dictionary<string, string?>? requestOptions, string? backupId, bool? includeGlobalOptions)
    {
        var globalOptions = new Dictionary<string, string?>(Runner.GetCommonOptions(connection), StringComparer.OrdinalIgnoreCase);

        // The global options are kept for settings such as the secret provider,
        // but the module options only if the caller asks for them
        var options = new Dictionary<string, string?>(globalOptions, StringComparer.OrdinalIgnoreCase);
        if (includeGlobalOptions != true)
            foreach (var key in options.Keys.Where(x => IsModuleOption(x, optionPrefix)).ToList())
                options.Remove(key);

        var backupOptions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(backupId))
        {
            var backup = connection.GetBackup(backupId)
                ?? throw new UserInformationException("The backup was not found", "backup-not-found");
            foreach (var setting in backup.Settings ?? [])
                backupOptions[TrimDashes(setting.Name)] = setting.Value;
        }

        foreach (var (rawKey, value) in requestOptions ?? [])
        {
            var key = TrimDashes(rawKey);
            if (!IsModuleOption(key, optionPrefix))
                continue;

            if (Connection.IsPasswordPlaceholder(value))
            {
                // The client only has the masked value, so the stored one is used
                var stored = !string.IsNullOrWhiteSpace(backupId)
                    ? backupOptions.GetValueOrDefault(key)
                    : globalOptions.GetValueOrDefault(key);
                if (string.IsNullOrEmpty(stored) || Connection.IsPasswordPlaceholder(stored))
                    throw new UserInformationException($"The stored value for --{key} was not found, please enter it again", "password-not-found");
                options[key] = stored;
            }
            else
            {
                options[key] = value;
            }
        }

        return options;
    }

    private static bool IsModuleOption(string key, string optionPrefix)
        => key.StartsWith(optionPrefix, StringComparison.OrdinalIgnoreCase);

    private static string TrimDashes(string key)
        => key.StartsWith("--", StringComparison.Ordinal) ? key.Substring(2) : key;

    private static string GetMessage(Exception ex)
    {
        if (ex is AggregateException { InnerExceptions.Count: 1 } aggregate)
            ex = aggregate.InnerExceptions[0];

        var messages = new List<string>();
        for (var e = ex; e != null; e = e.InnerException)
            if (!messages.Contains(e.Message))
                messages.Add(e.Message);

        return string.Join(" => ", messages);
    }
}
