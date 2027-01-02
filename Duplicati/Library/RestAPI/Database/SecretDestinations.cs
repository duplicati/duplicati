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


#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;

namespace Duplicati.Server;

/// <summary>
/// Keeps a stored secret with the server it was saved for. The API returns a stored secret as a
/// placeholder, and keeps the stored value when the placeholder is sent back or the option is left
/// out. Someone who only sees the placeholder could otherwise change the option that says where the
/// secret is sent, and have the stored value sent to a server of their own.
/// </summary>
/// <remarks>
/// The options of a backup are the options of the server with the settings of the backup on top,
/// so the secret and the option that says where it is sent can be in different places. The check
/// is therefore made on the options a backup ends up with, before and after a change.
/// </remarks>
public static class SecretDestinations
{
    /// <summary>
    /// Secrets, and how to tell where they are sent from the options they are used with
    /// </summary>
    /// <param name="Secrets">The names of the options that hold the secrets, without the leading dashes</param>
    /// <param name="Destination">Gets a text that only changes when the secrets are sent somewhere else, from a method that gives the value of an option</param>
    private sealed record SecretGroup(IReadOnlySet<string> Secrets, Func<Func<string, string>, string> Destination);

    /// <summary>
    /// The secrets that are sent to a server chosen by an option
    /// </summary>
    private static readonly SecretGroup[] Groups =
    [
        // Without a server, the mail is delivered to the mail server of the recipient
        new(Names("send-mail-password"), o => o("send-mail-url").Length > 0 ? "url=" + o("send-mail-url") : "to=" + o("send-mail-to")),
        new(Names("send-http-headers"), o => string.Join("\n", o("send-http-url"), o("send-http-form-urls"), o("send-http-json-urls"))),
        // The server is a part of the user name
        new(Names("send-xmpp-password"), o => o("send-xmpp-username")),
        // The server of a destination can also be chosen by the URL, which is checked where the URL is unmasked
        new(Connection.BackendPasswordFieldNames, o => string.Join("\n", QuerystringMasking.DestinationOptionNames.Order(StringComparer.Ordinal).Select(x => x + "=" + o(x)))),
    ];

    /// <summary>
    /// Makes a set of option names
    /// </summary>
    private static IReadOnlySet<string> Names(params string[] names)
        => new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Puts settings on top of each other, as the options of the server and the settings of a backup are
    /// </summary>
    /// <param name="layers">The settings, where a later one replaces an earlier one with the same name</param>
    /// <returns>The options by name, without the leading dashes. An option without a value is left out.</returns>
    public static Dictionary<string, string> Merge(params IEnumerable<ISetting?>?[] layers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in layers)
            foreach (var setting in layer ?? [])
            {
                if (setting == null || string.IsNullOrWhiteSpace(setting.Name))
                    continue;

                var name = setting.Name.TrimStart('-');
                if (string.IsNullOrEmpty(setting.Value))
                    result.Remove(name);
                else
                    result[name] = setting.Value;
            }

        return result;
    }

    /// <summary>
    /// Gets the names of the secrets among some settings that hold a value that was entered, not the placeholder
    /// </summary>
    /// <param name="settings">The settings as they were sent</param>
    /// <returns>The names, without the leading dashes</returns>
    public static HashSet<string> EnteredSecrets(IEnumerable<ISetting?>? settings)
        => (settings ?? [])
            .Where(x => x != null && !string.IsNullOrEmpty(x.Value) && !Connection.IsPasswordPlaceholder(x.Value))
            .Select(x => x!.Name.TrimStart('-')) // Checked above
            .Where(Connection.PasswordFieldNames.Contains)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Refuses a change that sends a stored secret to another server
    /// </summary>
    /// <param name="before">The options before the change, see <see cref="Merge"/></param>
    /// <param name="after">The options after the change, with the stored secrets in place of the placeholders</param>
    /// <param name="isEntered">Whether the secret with a name was entered with the change, by someone who then knows it</param>
    /// <exception cref="UserInformationException">A secret that was not entered again is sent to another server after the change</exception>
    public static void RequireSameDestinations(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after, Func<string, bool> isEntered)
    {
        foreach (var group in Groups)
        {
            if (string.Equals(group.Destination(x => before.GetValueOrDefault(x) ?? ""), group.Destination(x => after.GetValueOrDefault(x) ?? ""), StringComparison.Ordinal))
                continue;

            var secret = group.Secrets.Select(x => x.TrimStart('-')).FirstOrDefault(x => after.ContainsKey(x) && !isEntered(x));
            if (secret != null)
                throw new UserInformationException(
                    $"The server that --{secret} is sent to was changed, and a stored value is only used with the server it was saved for. Enter --{secret} again to use it with the new server.",
                    "ServerChangedWithStoredSecret");
        }
    }

    /// <summary>
    /// Refuses a change to a backup that sends a stored secret to another server
    /// </summary>
    /// <param name="serverSettings">The options of the server, which every backup gets</param>
    /// <param name="previous">The settings of the backup before the change</param>
    /// <param name="updated">The settings of the backup after the change, with the stored secrets in place of the placeholders</param>
    /// <param name="entered">The secrets that were entered with the change, see <see cref="EnteredSecrets"/></param>
    /// <exception cref="UserInformationException">A secret that was not entered again is sent to another server after the change</exception>
    public static void RequireSameForUpdatedBackup(IEnumerable<ISetting> serverSettings, IEnumerable<ISetting>? previous, IEnumerable<ISetting>? updated, IReadOnlySet<string> entered)
        => RequireSameDestinations(Merge(serverSettings, previous), Merge(serverSettings, updated), entered.Contains);

    /// <summary>
    /// Refuses a new backup that sends a secret stored in the options of the server to another server.
    /// The secrets in the settings of the backup itself came with the backup.
    /// </summary>
    /// <param name="serverSettings">The options of the server, which every backup gets</param>
    /// <param name="settings">The settings of the new backup</param>
    /// <exception cref="UserInformationException">A secret of the server is sent to another server by the backup</exception>
    public static void RequireSameForNewBackup(IEnumerable<ISetting> serverSettings, IEnumerable<ISetting>? settings)
    {
        var own = Merge(settings);
        RequireSameDestinations(Merge(serverSettings), Merge(serverSettings, settings), own.ContainsKey);
    }

    /// <summary>
    /// Refuses a change to the options of the server that sends a stored secret to another server,
    /// for the options alone and for each backup that gets them
    /// </summary>
    /// <param name="previous">The options of the server before the change</param>
    /// <param name="updated">The options of the server after the change, with the stored secrets kept</param>
    /// <param name="entered">The secrets that were entered with the change, without the leading dashes</param>
    /// <param name="backups">The backups on the server</param>
    /// <exception cref="UserInformationException">A secret that was not entered again is sent to another server after the change</exception>
    public static void RequireSameForServerSettings(IEnumerable<ISetting> previous, IEnumerable<ISetting> updated, IReadOnlySet<string> entered, IEnumerable<IBackup> backups)
    {
        RequireSameDestinations(Merge(previous), Merge(updated), entered.Contains);

        foreach (var backup in backups)
        {
            // A secret of the backup itself is used in place of the one that was entered for the server
            var own = Merge(backup.Settings);
            RequireSameDestinations(Merge(previous, backup.Settings), Merge(updated, backup.Settings), x => entered.Contains(x) && !own.ContainsKey(x));
        }
    }
}
