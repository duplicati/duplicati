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
using Duplicati.Library.Utility.Options;

namespace Duplicati.Library.Utility;

/// <summary>
/// The OAuth servers that an AuthID may be sent to. The list is fixed when the process starts,
/// from the built-in servers and a start option, so it cannot be widened by a stored backup,
/// an imported configuration or a call to the API. Only the built-in servers are allowed
/// until <see cref="Restrict"/> is called, so a program that does not read the option
/// does not accept other servers.
/// </summary>
public static class OAuthServerAllowList
{
    /// <summary>
    /// The option with the additional OAuth servers that are allowed
    /// </summary>
    public const string OAUTH_ALLOWED_SERVERS_OPTION = "oauth-allowed-servers";

    /// <summary>
    /// The environment variable that passes the list on to a process this one starts
    /// </summary>
    private const string ENVIRONMENT_NAME = "DUPLICATI_INHERITED_OAUTH_ALLOWED_SERVERS";

    /// <summary>
    /// The characters that separate the servers in the option
    /// </summary>
    private static readonly char[] Separators = [',', ';', ' '];

    /// <summary>
    /// The servers that the tests answer as, which are allowed with any list
    /// </summary>
    private static string? _testServers;

    /// <summary>
    /// The allowed servers as scheme, host and port
    /// </summary>
    private static IReadOnlyList<string> _allowed = CreateList(null);

    /// <summary>
    /// The option that sets the additional OAuth servers
    /// </summary>
    public static ICommandLineArgument[] CommandLineArguments =>
    [
        new CommandLineArgument(OAUTH_ALLOWED_SERVERS_OPTION, CommandLineArgument.ArgumentType.String, Strings.OAuthServerAllowList.AllowedServersShort, Strings.OAuthServerAllowList.AllowedServersLong(AuthIdOptionsHelper.OAuthUrlOption))
    ];

    /// <summary>
    /// The allowed servers as scheme, host and port
    /// </summary>
    public static IReadOnlyList<string> AllowedServers => _allowed;

    /// <summary>
    /// Limits the OAuth servers to the built-in ones and the ones given
    /// </summary>
    /// <param name="additionalServers">The urls of the additional servers, separated with commas, or null for none</param>
    /// <exception cref="UserInformationException">An entry is not an http or https url</exception>
    public static void Restrict(string? additionalServers)
        => _allowed = CreateList(additionalServers);

    /// <summary>
    /// Limits the OAuth servers to the built-in ones and the ones in the option, and removes the option.
    /// This is for a program that gets its options from the person who runs it.
    /// </summary>
    /// <param name="options">The options the program was started with</param>
    /// <exception cref="UserInformationException">An entry is not an http or https url</exception>
    public static void RestrictFromOptions(IDictionary<string, string?> options)
    {
        options.TryGetValue(OAUTH_ALLOWED_SERVERS_OPTION, out var additionalServers);
        options.Remove(OAUTH_ALLOWED_SERVERS_OPTION);
        Restrict(additionalServers);
    }

    /// <summary>
    /// Makes the list of the built-in servers and the ones given
    /// </summary>
    /// <param name="additionalServers">The urls of the additional servers, separated with commas, or null for none</param>
    /// <returns>The servers as scheme, host and port</returns>
    /// <exception cref="UserInformationException">An entry is not an http or https url</exception>
    private static IReadOnlyList<string> CreateList(string? additionalServers)
    {
        var allowed = new List<string>();
        foreach (var url in AuthIdOptionsHelper.BuiltInServiceUrls)
            if (GetServerKey(url) is { } key && !allowed.Contains(key))
                allowed.Add(key);

        foreach (var entry in $"{additionalServers},{_testServers}".Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var key = GetServerKey(entry)
                ?? throw new UserInformationException(Strings.OAuthServerAllowList.InvalidServer(entry, OAUTH_ALLOWED_SERVERS_OPTION), "InvalidOAuthAllowedServer");
            if (!allowed.Contains(key))
                allowed.Add(key);
        }

        return allowed;
    }

    /// <summary>
    /// Reduces a url to the scheme, host and port, which is what identifies a server
    /// </summary>
    /// <param name="url">The url</param>
    /// <returns>The scheme, host and port, or null if it is not an absolute http or https url</returns>
    public static string? GetServerKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !System.Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme != System.Uri.UriSchemeHttps && uri.Scheme != System.Uri.UriSchemeHttp)
            return null;
        if (string.IsNullOrEmpty(uri.Host))
            return null;

        // An address keeps its form, so an IPv6 address stays in brackets, as a browser writes it
        var host = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : uri.Host;
        return $"{uri.Scheme}://{host.ToLowerInvariant()}:{uri.Port}";
    }

    /// <summary>
    /// Checks if an AuthID may be sent to the server
    /// </summary>
    /// <param name="url">The url of the OAuth server; an empty url means the built-in server</param>
    /// <returns>True if the server is allowed</returns>
    public static bool IsAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return true;

        return GetServerKey(url) is { } key && _allowed.Contains(key);
    }

    /// <summary>
    /// Throws if an AuthID may not be sent to the server
    /// </summary>
    /// <param name="url">The url of the OAuth server</param>
    /// <exception cref="UserInformationException">The server is not allowed</exception>
    public static void RequireAllowed(string? url)
    {
        if (!IsAllowed(url))
            throw new UserInformationException(GetNotAllowedMessage(url!), "OAuthServerNotAllowed");
    }

    /// <summary>
    /// The message that explains that a server is not allowed, and how to allow it
    /// </summary>
    /// <param name="url">The url of the OAuth server</param>
    /// <returns>The message</returns>
    public static string GetNotAllowedMessage(string url)
        => Strings.OAuthServerAllowList.ServerNotAllowed(url, OAUTH_ALLOWED_SERVERS_OPTION);

    /// <summary>
    /// Checks if a name is the option that sets the OAuth server, with or without leading dashes
    /// </summary>
    /// <param name="name">The name of the option</param>
    /// <returns>True if the option sets the OAuth server</returns>
    public static bool IsOAuthUrlOption(string? name)
        => string.Equals(name?.TrimStart('-'), AuthIdOptionsHelper.OAuthUrlOption, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds an OAuth server that is not allowed in the query of a destination or source url
    /// </summary>
    /// <param name="url">The destination or source url</param>
    /// <returns>The OAuth server that is not allowed, or null</returns>
    public static string? FindDisallowedInUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        // Not every url has a query, and one without cannot name a server
        var ix = url.IndexOf('?');
        if (ix < 0)
            return null;

        var query = UrlEncoding.ParseQueryString(url[(ix + 1)..], true);
        foreach (var key in query.AllKeys)
            if (IsOAuthUrlOption(key) && query.GetValues(key) is { } values)
                foreach (var value in values)
                    if (!IsAllowed(value))
                        return value;

        return null;
    }

    /// <summary>
    /// Throws if the query of a destination or source url names an OAuth server that is not allowed
    /// </summary>
    /// <param name="url">The destination or source url</param>
    /// <exception cref="UserInformationException">The server is not allowed</exception>
    public static void RequireAllowedInUrl(string? url)
        => RequireAllowed(FindDisallowedInUrl(url));

    /// <summary>
    /// Finds an OAuth server that is not allowed in a set of options
    /// </summary>
    /// <param name="options">The names and values of the options</param>
    /// <returns>The OAuth server that is not allowed, or null</returns>
    public static string? FindDisallowedInOptions(IEnumerable<KeyValuePair<string, string?>> options)
        => options
            .Where(x => IsOAuthUrlOption(x.Key) && !IsAllowed(x.Value))
            .Select(x => x.Value)
            .FirstOrDefault();

    /// <summary>
    /// Passes the list on to a process this one starts, which applies it with <see cref="ApplyFromEnvironment"/>
    /// </summary>
    /// <param name="environment">The environment of the process that is started</param>
    public static void CopyToEnvironment(IDictionary<string, string?> environment)
        // The list always holds the built-in servers, so the value is never empty
        => environment[ENVIRONMENT_NAME] = string.Join(",", _allowed);

    /// <summary>
    /// Limits the OAuth servers to the built-in ones and the ones that the process that started this one
    /// passed on, and removes the list from the environment so it does not reach the programs this process starts.
    /// Without a list, only the built-in servers are allowed.
    /// </summary>
    /// <exception cref="UserInformationException">The list that was passed on has an entry that is not an http or https url</exception>
    public static void ApplyFromEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(ENVIRONMENT_NAME);
        if (value != null)
            Environment.SetEnvironmentVariable(ENVIRONMENT_NAME, null);

        Restrict(value);
    }

    /// <summary>
    /// Allows only the built-in servers again; for tests
    /// </summary>
    internal static void ResetRestriction() => _allowed = CreateList(null);

    /// <summary>
    /// Allows servers that stay allowed when the list is set again; for tests.
    /// The tests run the programs in their own process, and each of them sets the list when it starts,
    /// which would otherwise refuse the servers that later tests answer as.
    /// </summary>
    /// <param name="servers">The urls of the servers, separated with commas, or null for none</param>
    internal static void AllowForTests(string? servers)
    {
        _testServers = servers;
        _allowed = CreateList(null);
    }
}
