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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Utility;

/// <summary>
/// The proxy that all HTTP connections of the process use, set with options when the process starts.
/// Without the options the proxy of the system is used, as before.
/// </summary>
public static class HttpProxySettings
{
    /// <summary>
    /// The option with the address of the proxy, or <see cref="NO_PROXY_VALUE"/>
    /// </summary>
    public const string HTTP_PROXY_OPTION = "http-proxy";
    /// <summary>
    /// The option with the hosts that are reached without the proxy
    /// </summary>
    public const string HTTP_PROXY_BYPASS_OPTION = "http-proxy-bypass";
    /// <summary>
    /// The option with the username for the proxy
    /// </summary>
    public const string HTTP_PROXY_USERNAME_OPTION = "http-proxy-username";
    /// <summary>
    /// The option with the password for the proxy
    /// </summary>
    public const string HTTP_PROXY_PASSWORD_OPTION = "http-proxy-password";
    /// <summary>
    /// The option that sends the credentials of the account the process runs as to the proxy
    /// </summary>
    public const string HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION = "http-proxy-use-default-credentials";

    /// <summary>
    /// The value of <see cref="HTTP_PROXY_OPTION"/> that connects directly, without the proxy of the system
    /// </summary>
    public const string NO_PROXY_VALUE = "none";

    /// <summary>
    /// The entry of <see cref="HTTP_PROXY_BYPASS_OPTION"/> that bypasses the proxy for local addresses
    /// </summary>
    public const string LOCAL_BYPASS_ENTRY = "<local>";

    /// <summary>
    /// The prefix of the environment variables that pass the options on to a process this one starts
    /// </summary>
    private const string ENVIRONMENT_PREFIX = "DUPLICATI_INHERITED_";

    /// <summary>
    /// The schemes a proxy address can have
    /// </summary>
    private static readonly string[] SupportedSchemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>
    /// The hosts of this computer, which are reached without the proxy
    /// </summary>
    private static readonly string[] LoopbackHosts = ["localhost", "127.*", "[::1]"];

    /// <summary>
    /// The names of all the options
    /// </summary>
    private static readonly string[] OptionNames = [HTTP_PROXY_OPTION, HTTP_PROXY_BYPASS_OPTION, HTTP_PROXY_USERNAME_OPTION, HTTP_PROXY_PASSWORD_OPTION, HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION];

    /// <summary>
    /// The options that were applied, which are passed on to processes this one starts
    /// </summary>
    private static Dictionary<string, string>? _applied;

    /// <summary>
    /// The options that set the proxy
    /// </summary>
    public static ICommandLineArgument[] CommandLineArguments =>
    [
        new CommandLineArgument(HTTP_PROXY_OPTION, CommandLineArgument.ArgumentType.String, Strings.HttpProxySettings.HttpProxyShort, Strings.HttpProxySettings.HttpProxyLong(NO_PROXY_VALUE)),
        new CommandLineArgument(HTTP_PROXY_BYPASS_OPTION, CommandLineArgument.ArgumentType.String, Strings.HttpProxySettings.HttpProxyBypassShort, Strings.HttpProxySettings.HttpProxyBypassLong(LOCAL_BYPASS_ENTRY)),
        new CommandLineArgument(HTTP_PROXY_USERNAME_OPTION, CommandLineArgument.ArgumentType.String, Strings.HttpProxySettings.HttpProxyUsernameShort, Strings.HttpProxySettings.HttpProxyUsernameLong),
        new CommandLineArgument(HTTP_PROXY_PASSWORD_OPTION, CommandLineArgument.ArgumentType.Password, Strings.HttpProxySettings.HttpProxyPasswordShort, Strings.HttpProxySettings.HttpProxyPasswordLong),
        new CommandLineArgument(HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.HttpProxySettings.HttpProxyUseDefaultCredentialsShort, Strings.HttpProxySettings.HttpProxyUseDefaultCredentialsLong, "false"),
    ];

    /// <summary>
    /// Makes the proxy that the options describe
    /// </summary>
    /// <param name="options">The options</param>
    /// <returns>The proxy, or null if the options do not set one and the proxy of the system is used</returns>
    /// <exception cref="UserInformationException">The options do not describe a proxy</exception>
    public static IWebProxy? CreateProxy(IReadOnlyDictionary<string, string?> options)
    {
        var address = options.GetValueOrDefault(HTTP_PROXY_OPTION)?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            if (OptionNames.Skip(1).Any(x => !string.IsNullOrWhiteSpace(options.GetValueOrDefault(x))))
                throw new UserInformationException(Strings.HttpProxySettings.ProxyOptionsWithoutAddress(HTTP_PROXY_OPTION), "HttpProxyWithoutAddress");
            return null;
        }

        // A proxy without an address connects directly
        if (string.Equals(address, NO_PROXY_VALUE, StringComparison.OrdinalIgnoreCase))
            return new WebProxy();

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || !SupportedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(uri.Host)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw new UserInformationException(Strings.HttpProxySettings.InvalidProxyAddress(address, HTTP_PROXY_USERNAME_OPTION, HTTP_PROXY_PASSWORD_OPTION), "InvalidHttpProxy");

        var proxy = new WebProxy(uri);

        var bypass = (options.GetValueOrDefault(HTTP_PROXY_BYPASS_OPTION) ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        proxy.BypassProxyOnLocal = bypass.Contains(LOCAL_BYPASS_ENTRY, StringComparer.OrdinalIgnoreCase);
        // This computer is always reached directly, as with the proxy of the system, so the
        // tray icon and the other clients of this server do not go through the proxy
        proxy.BypassList = bypass
            .Where(x => !string.Equals(x, LOCAL_BYPASS_ENTRY, StringComparison.OrdinalIgnoreCase))
            .Concat(LoopbackHosts)
            .Select(WildcardToRegex)
            .ToArray();

        var username = options.GetValueOrDefault(HTTP_PROXY_USERNAME_OPTION);
        var password = options.GetValueOrDefault(HTTP_PROXY_PASSWORD_OPTION);
        if (Utility.ParseBool(options.GetValueOrDefault(HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION), false))
        {
            if (!string.IsNullOrEmpty(username))
                throw new UserInformationException(Strings.HttpProxySettings.BothCredentials(HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION, HTTP_PROXY_USERNAME_OPTION), "HttpProxyBothCredentials");
            proxy.UseDefaultCredentials = true;
        }
        else if (!string.IsNullOrEmpty(username))
        {
            // A Windows account is written as DOMAIN\user
            var separator = username.IndexOf('\\');
            proxy.Credentials = separator > 0
                ? new NetworkCredential(username[(separator + 1)..], password ?? string.Empty, username[..separator])
                : new NetworkCredential(username, password ?? string.Empty);
        }
        else if (!string.IsNullOrEmpty(password))
            throw new UserInformationException(Strings.HttpProxySettings.PasswordWithoutUsername(HTTP_PROXY_PASSWORD_OPTION, HTTP_PROXY_USERNAME_OPTION), "HttpProxyPasswordWithoutUsername");

        return proxy;
    }

    /// <summary>
    /// Makes the proxy that the options describe the proxy of every HTTP connection of the process
    /// that does not set its own, and passes it on to the processes this one starts
    /// </summary>
    /// <param name="options">The options</param>
    /// <returns>True if the options set a proxy</returns>
    /// <exception cref="UserInformationException">The options do not describe a proxy</exception>
    public static bool Apply(IReadOnlyDictionary<string, string?> options)
    {
        var proxy = CreateProxy(options);
        if (proxy == null)
            return false;

        HttpClient.DefaultProxy = proxy;
        _applied = OptionNames
            .Where(x => !string.IsNullOrEmpty(options.GetValueOrDefault(x)))
            .ToDictionary(x => x, x => options[x]!);
        return true;
    }

    /// <summary>
    /// Passes the applied proxy to a process this one starts, which applies it with <see cref="ApplyFromEnvironment"/>
    /// </summary>
    /// <param name="environment">The environment of the process that is started</param>
    public static void CopyToEnvironment(IDictionary<string, string?> environment)
    {
        foreach (var (key, value) in _applied ?? [])
            environment[ToEnvironmentName(key)] = value;
    }

    /// <summary>
    /// Applies the proxy that the process that started this one passed on, and removes it from the
    /// environment so it does not reach the programs this process starts
    /// </summary>
    /// <returns>True if a proxy was passed on</returns>
    public static bool ApplyFromEnvironment()
    {
        var options = new Dictionary<string, string?>();
        foreach (var name in OptionNames)
        {
            var envname = ToEnvironmentName(name);
            var value = Environment.GetEnvironmentVariable(envname);
            if (value == null)
                continue;

            options[name] = value;
            Environment.SetEnvironmentVariable(envname, null);
        }

        return options.Count > 0 && Apply(options);
    }

    /// <summary>
    /// Forgets the applied options, so they are not passed on; for tests
    /// </summary>
    internal static void ResetApplied() => _applied = null;

    /// <summary>
    /// Returns the name of the environment variable that passes an option on
    /// </summary>
    /// <param name="option">The option</param>
    /// <returns>The name of the environment variable</returns>
    private static string ToEnvironmentName(string option)
        => ENVIRONMENT_PREFIX + option.Replace('-', '_').ToUpperInvariant();

    /// <summary>
    /// Turns a host pattern, where * matches anything, into the regular expression that
    /// <see cref="WebProxy.BypassList"/> takes. The proxy matches it against the scheme, the host and
    /// a port that is not the default, so a pattern for the host allows those around it.
    /// </summary>
    /// <param name="pattern">The pattern</param>
    /// <returns>The regular expression</returns>
    private static string WildcardToRegex(string pattern)
        => "^(?:[a-z][a-z0-9+.-]*://)?" + Regex.Escape(pattern).Replace(@"\*", ".*") + "(?::[0-9]+)?$";
}
