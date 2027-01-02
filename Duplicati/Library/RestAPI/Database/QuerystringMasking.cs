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
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Server.Database;


namespace Duplicati.Server;

/// <summary>
/// Helper class to mask and unmask sensitive query parameters in backup configs.
/// </summary>
/// <remarks>
/// Only the values of the masked parameters are changed. The rest of the URL is kept as it is written,
/// as a parse and rebuild would change parts that a backend may read differently, such as an encoded
/// separator in the path, a repeated parameter or a parameter without a value.
/// </remarks>
public static class QuerystringMasking
{
    /// <summary>
    /// Masks the values in the given URL for any properties listed in protectedProperties.
    /// </summary>
    /// <param name="urlstring">The URL to mask.</param>
    /// <param name="protectedProperties">The set of property names to mask (case-insensitive).</param>
    /// <returns>>The URL with sensitive properties masked.</returns>
    public static string Mask(string urlstring, IReadOnlySet<string> protectedProperties)
    {
        if (string.IsNullOrEmpty(urlstring))
            return urlstring;

        // A password in the user info of the URL (user:password@host) is masked too
        if (TryGetUserInfoPassword(urlstring, out var userInfo) && userInfo.Groups["password"].Length > 0)
            urlstring = userInfo.Groups["before"].Value + Connection.PASSWORD_PLACEHOLDER + urlstring.Substring(userInfo.Length);

        if (!TrySplitQuery(urlstring, out var beforeQuery, out var parameters))
            return urlstring;

        var modified = false;
        for (var i = 0; i < parameters.Length; i++)
        {
            var key = GetKey(parameters[i]);
            if (key.Length > 0 && protectedProperties.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                parameters[i] = GetEncodedKey(parameters[i]) + "=" + Connection.PASSWORD_PLACEHOLDER;
                modified = true;
            }
        }

        if (!modified) return urlstring;

        return beforeQuery + string.Join("&", parameters);
    }

    /// <summary>
    /// Removes the properties listed in protectedProperties and the password in the user info from the given URL,
    /// keeping the rest of the URL as it is written.
    /// </summary>
    /// <param name="urlstring">The URL to remove the properties from.</param>
    /// <param name="protectedProperties">The set of property names to remove (case-insensitive).</param>
    /// <returns>The URL without the sensitive properties.</returns>
    public static string Remove(string urlstring, IReadOnlySet<string> protectedProperties)
    {
        if (string.IsNullOrEmpty(urlstring))
            return urlstring;

        // user:password@host becomes user@host
        if (TryGetUserInfoPassword(urlstring, out var userInfo))
            urlstring = userInfo.Groups["before"].Value[..^1] + urlstring.Substring(userInfo.Length);

        if (!TrySplitQuery(urlstring, out var beforeQuery, out var parameters))
            return urlstring;

        var kept = parameters
            .Where(x => !protectedProperties.Contains(GetKey(x), StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (kept.Count == parameters.Length)
            return urlstring;

        return kept.Count == 0
            ? beforeQuery[..^1]
            : beforeQuery + string.Join("&", kept);
    }

    /// <summary>
    /// The options that hold one or more URLs of a server to report to, by name without the leading dashes,
    /// with the characters that separate the URLs. Such a URL can hold a user name and a password, which
    /// makes a part of the value a secret while the option as a whole is not one.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, char[]> UrlListOptions = new Dictionary<string, char[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["send-mail-url"] = [';'],
        ["send-http-url"] = [';'],
        ["send-http-form-urls"] = [';'],
        ["send-http-json-urls"] = [';'],
        ["http-report-status-url"] = [';', ','],
    };

    /// <summary>
    /// Removes the secrets from the value of an option that holds URLs, such as the address a report is sent to.
    /// The value of any other option is returned as it is.
    /// </summary>
    /// <param name="name">The name of the option, with or without the leading dashes</param>
    /// <param name="value">The value of the option</param>
    /// <param name="protectedProperties">The names of the query parameters that hold a secret</param>
    /// <returns>The value without the password in the user info and without the protected query parameters of each URL</returns>
    public static string? RemoveFromUrlOption(string? name, string? value, IReadOnlySet<string> protectedProperties)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value) || !UrlListOptions.TryGetValue(name.TrimStart('-'), out var separators))
            return value;

        IEnumerable<string> parts = [value];
        foreach (var separator in separators)
            parts = parts.SelectMany(x => InterleaveSeparator(x.Split(separator), separator.ToString())).ToList();

        return string.Concat(parts.Select(x => separators.Any(s => x == s.ToString()) ? x : RemoveFromBareUrl(x, protectedProperties)));
    }

    /// <summary>
    /// Puts the separator back between the parts of a text that was split, so the text can be joined as it was
    /// </summary>
    private static IEnumerable<string> InterleaveSeparator(string[] parts, string separator)
    {
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
                yield return separator;
            yield return parts[i];
        }
    }

    /// <summary>
    /// Removes the secrets from a URL that can be written without a scheme, as the address of a mail server can
    /// </summary>
    private static string RemoveFromBareUrl(string url, IReadOnlySet<string> protectedProperties)
    {
        var trimmed = url.Trim();
        if (trimmed.Length == 0)
            return url;

        if (trimmed.Contains("://", StringComparison.Ordinal))
            return Remove(trimmed, protectedProperties);

        // The scheme is only added to read the URL
        const string scheme = "none://";
        var cleaned = Remove(scheme + trimmed, protectedProperties);
        return cleaned.StartsWith(scheme, StringComparison.Ordinal) ? cleaned[scheme.Length..] : cleaned;
    }

    /// <summary>
    /// Unmasks sensitive properties in the <paramref name="newUrl"/> by copying values from the <paramref name="previousUrl"/>
    /// </summary>
    /// <param name="newUrl">The new URL which may contain masked properties.</param>
    /// <param name="previousUrl">The previous URL to copy unmasked values from.</param>
    /// <returns>The unmasked URL.</returns>
    public static string Unmask(string newUrl, string? previousUrl)
        => Unmask(newUrl, string.IsNullOrEmpty(previousUrl) ? null : [previousUrl]);

    /// <summary>
    /// Unmasks sensitive properties in the <paramref name="newUrl"/> by copying values from the <paramref name="previousUrls"/>
    /// using the list as a priority list to find the value.
    /// </summary>
    /// <param name="newUrl">The new URL which may contain masked properties.</param>
    /// <param name="previousUrls">The list of previous URLs to copy unmasked values from, used as a priority list.</param>
    /// <returns>The unmasked URL.</returns>
    /// <remarks>
    /// A value is only copied from a previous URL that has the same destination as the new URL, see
    /// <see cref="IsSameDestination"/>. Otherwise a caller could change the server in a masked URL
    /// and have the stored credentials sent to that server.
    /// </remarks>
    /// <exception cref="UserInformationException">The new URL has masked values, and none of the previous URLs has the same destination.</exception>
    public static string Unmask(string newUrl, IReadOnlyList<string?>? previousUrls)
    {
        if (string.IsNullOrEmpty(newUrl))
            throw new ArgumentException("newUrl is null or empty");

        var url = newUrl;

        // The previous URLs are only compared with the new URL when it has a masked value,
        // so a URL where the user has typed all the values can have any destination
        IReadOnlyList<string>? sameDestinationUrls = null;
        IReadOnlyList<string> GetSameDestinationUrls()
            => sameDestinationUrls ??= GetUrlsWithSameDestination(newUrl, previousUrls);

        // A masked password in the user info of the URL is restored from the previous URLs
        if (TryGetUserInfoPassword(url, out var userInfo) && Connection.IsPasswordPlaceholder(userInfo.Groups["password"].Value))
        {
            var password = GetPreviousPassword(GetSameDestinationUrls())
                ?? throw new InvalidOperationException("Missing previous value for the password in the URL.");
            url = userInfo.Groups["before"].Value + password + url.Substring(userInfo.Length);
        }

        if (!TrySplitQuery(url, out var beforeQuery, out var parameters))
            return url;

        // The keys with a masked value get their entries from the previous URLs
        var maskedKeys = parameters
            .Where(x => Connection.IsPasswordPlaceholder(GetEncodedValue(x)))
            .Select(GetKey)
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (maskedKeys.Count == 0)
            return url;

        var result = new List<string>(parameters.Length);
        var previousByKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seenByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            var key = GetKey(parameter);
            if (!maskedKeys.Contains(key))
            {
                result.Add(parameter);
                continue;
            }

            if (!previousByKey.TryGetValue(key, out var previous))
                previousByKey[key] = previous = GetPreviousParameters(key, GetEncodedKey(parameter), GetSameDestinationUrls());

            var index = seenByKey.GetValueOrDefault(key);
            seenByKey[key] = index + 1;

            // When the key has as many entries as before, each entry is the one at the same place before, so
            // a masked entry gets the previous entry there and the other parameters keep their place between them.
            // An entry that is not masked was changed by the user and is kept.
            if (previous.Count == CountEntries(parameters, key))
                result.Add(Connection.IsPasswordPlaceholder(GetEncodedValue(parameter)) ? previous[index] : parameter);
            // Otherwise an entry was added or removed, and the masked entries do not tell which one, so the
            // previous entries go where the first entry for the key was, and the other entries are dropped
            else if (index == 0)
                result.AddRange(previous);
        }

        return beforeQuery + string.Join("&", result);
    }

    /// <summary>
    /// The options that select the server a backend connects to, or the program it starts, instead of the host of the URL.
    /// A backend that gets such an option must have it listed here, as the stored credentials are otherwise
    /// sent to the server that a changed option points to.
    /// </summary>
    private static readonly IReadOnlySet<string> DestinationOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // S3 and the S3 compatible backends
        "s3-server-name",
        "s3-sts-endpoint",
        // Aliyun OSS
        "oss-endpoint",
        // OpenStack
        "openstack-authuri",
        // Storj
        "storj-satellite",
        // Drime, Filejump and Internxt
        "api-url",
        // Duplicati storage
        "duplicati-endpoint",
        // Backblaze B2
        "b2-download-url",
        // The backends that use an OAuth server to get their access token from the AuthID
        "oauth-url",
        // Rclone
        "rclone-executable",
        // Azure blob storage, where the account is the first part of the name of the server
        "azure-account-name",
        "azure-blob-endpoint",
        // Tencent COS, where the region is a part of the name of the server
        "cos-region",
        // Office 365
        "office365-graph-base-url",
    };

    /// <summary>
    /// The options that select the server for one backend only, by the scheme of the backend.
    /// For other backends the option has another meaning, and a change of it does not change the server.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> SchemeDestinationOptions = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        // The user name is another name for the account
        ["azure"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auth-username" },
    };

    /// <summary>
    /// The schemes of the backends that read the user name of the URL as a part of the name of the server
    /// </summary>
    private static readonly IReadOnlySet<string> SchemesWithUsernameAsServer = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "azure" };

    /// <summary>
    /// The names of the options that select a server for any backend
    /// </summary>
    public static IReadOnlySet<string> DestinationOptionNames => DestinationOptions;

    /// <summary>
    /// Gets the scheme of a URL
    /// </summary>
    /// <param name="url">The URL</param>
    /// <returns>The scheme, or an empty string if there is none</returns>
    private static string GetScheme(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";

        var ix = url.IndexOf("://", StringComparison.Ordinal);
        return ix <= 0 ? "" : url.Substring(0, ix);
    }

    /// <summary>
    /// Checks if an option selects the server for the backend with a scheme
    /// </summary>
    private static bool IsDestinationOptionForScheme(string name, string scheme)
        => DestinationOptions.Contains(name) || (SchemeDestinationOptions.TryGetValue(scheme, out var options) && options.Contains(name));

    /// <summary>
    /// The schemes of the backends that connect to a fixed service, or to a server selected by one of the
    /// <see cref="DestinationOptions"/>, and read the host of the URL as the first folder, the bucket or the container.
    /// For these schemes the host and the port can change without the credentials being sent to another server.
    /// A scheme that is not listed here has its host and port compared, so only add a backend
    /// after checking that it never connects to the host of its URL.
    /// </summary>
    private static readonly IReadOnlySet<string> SchemesWithHostAsPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // The host is the first folder of the path
        "aliyunoss",
        "box",
        "cos",
        "drimecloud",
        "dropbox",
        "filejump",
        "filen",
        "googledrive",
        "internxt",
        "jottacloud",
        "mega",
        "msgroup",
        "onedrivev2",
        "sharepoint",
        // The host is the bucket or the container
        "azure",
        "b2",
        "e2",
        "gcs",
        "openstack",
        "s3",
    };

    /// <summary>
    /// Checks if two URLs have the same destination, meaning that credentials used with one URL
    /// are sent to the same place when they are used with the other URL.
    /// </summary>
    /// <param name="url">The first URL.</param>
    /// <param name="otherUrl">The second URL.</param>
    /// <returns><c>true</c> if the scheme, the host, the port and the options that select a server are the same; <c>false</c> otherwise.
    /// The host and the port are not compared for the <see cref="SchemesWithHostAsPath"/>.</returns>
    public static bool IsSameDestination(string url, string otherUrl)
    {
        var uri = new Library.Utility.RelaxedUri(url);
        var otherUri = new Library.Utility.RelaxedUri(otherUrl);

        if (!string.Equals(uri.Scheme, otherUri.Scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!SchemesWithHostAsPath.Contains(uri.Scheme ?? ""))
        {
            if (!string.Equals(uri.Host ?? "", otherUri.Host ?? "", StringComparison.OrdinalIgnoreCase))
                return false;
            if (uri.Port != otherUri.Port)
                return false;
        }

        if (SchemesWithUsernameAsServer.Contains(uri.Scheme ?? "") && !string.Equals(uri.Username ?? "", otherUri.Username ?? "", StringComparison.OrdinalIgnoreCase))
            return false;

        return GetDestinationOptions(url).SequenceEqual(GetDestinationOptions(otherUrl), StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the options of a URL that select the server, in an order that does not depend on where they are in the query.
    /// </summary>
    /// <param name="url">The URL to get the options from.</param>
    /// <returns>The options as "key=value", with the key in lower case and both parts decoded.</returns>
    private static List<string> GetDestinationOptions(string url)
    {
        if (!TrySplitQuery(url, out _, out var parameters))
            return [];

        var scheme = GetScheme(url);

        // The order of the entries of a repeated key is kept, as it decides which entry a backend reads
        return parameters
            .Select(x => (Key: GetKey(x).TrimStart('-').ToLowerInvariant(), Value: Library.Utility.UrlEncoding.UrlDecode(GetEncodedValue(x))))
            .Where(x => IsDestinationOptionForScheme(x.Key, scheme))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + x.Value)
            .ToList();
    }

    /// <summary>
    /// Finds the previous URLs that masked values of a new URL may be copied from.
    /// </summary>
    /// <param name="newUrl">The new URL, which has masked values.</param>
    /// <param name="previousUrls">The previous URLs, used as a priority list.</param>
    /// <returns>The previous URLs that have the same destination as the new URL, in the same order.</returns>
    /// <exception cref="UserInformationException">There are previous URLs, and none of them has the same destination.</exception>
    private static IReadOnlyList<string> GetUrlsWithSameDestination(string newUrl, IReadOnlyList<string?>? previousUrls)
    {
        var stored = (previousUrls ?? []).OfType<string>().Where(x => x.Length > 0).ToList();
        var sameDestination = stored.Where(x => IsSameDestination(newUrl, x)).ToList();

        if (stored.Count > 0 && sameDestination.Count == 0)
            throw DestinationChanged();

        return sameDestination;
    }

    /// <summary>
    /// The error for masked credentials that are not restored, as the destination is not the one they were saved for
    /// </summary>
    /// <returns>The exception to throw</returns>
    public static UserInformationException DestinationChanged()
        => new UserInformationException(
            "The server of the destination was changed, and the stored credentials are only used with the server they were saved for. Enter the credentials again to use the new server.",
            "DestinationChangedWithMaskedCredentials");

    /// <summary>
    /// Checks if an option selects the server a backend connects to, see <see cref="DestinationOptions"/>.
    /// Such an option can be in the URL, but also among the settings of a backup or the options of a secondary destination.
    /// </summary>
    /// <param name="name">The name of the option, with or without the leading dashes</param>
    /// <param name="url">The URL of the destination the option is used with, as some options select the server for one backend only</param>
    /// <returns><c>true</c> if the option selects the server; <c>false</c> otherwise</returns>
    public static bool IsDestinationOption(string? name, string? url)
        => !string.IsNullOrEmpty(name) && IsDestinationOptionForScheme(name.TrimStart('-'), GetScheme(url));

    /// <summary>
    /// Counts the entries for a key in the query parameters.
    /// </summary>
    /// <param name="parameters">The query parameters, still encoded.</param>
    /// <param name="key">The decoded key to count (case-insensitive).</param>
    /// <returns>The number of entries for the key.</returns>
    private static int CountEntries(string[] parameters, string key)
        => parameters.Count(x => string.Equals(GetKey(x), key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The name of the option that a backend also reads from the user info of its URL
    /// </summary>
    private const string AuthPasswordOption = "auth-password";

    /// <summary>
    /// Checks if a query key is the password option, with or without the leading dashes
    /// </summary>
    private static bool IsAuthPassword(string key)
        => string.Equals(key.TrimStart('-'), AuthPasswordOption, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the password for the user info of a URL in the previous URLs: the password in their user info,
    /// or else their <c>auth-password</c> parameter, as a UI may have moved it from one to the other.
    /// </summary>
    /// <param name="previousUrls">The previous URLs, used as a priority list.</param>
    /// <returns>The password as it is written in the previous URL, or null if there is none.</returns>
    private static string? GetPreviousPassword(IReadOnlyList<string>? previousUrls)
    {
        foreach (var previousUrl in previousUrls ?? [])
        {
            if (string.IsNullOrEmpty(previousUrl))
                continue;

            if (TryGetUserInfoPassword(previousUrl, out var userInfo))
            {
                var password = userInfo.Groups["password"].Value;
                if (password.Length > 0 && !Connection.IsPasswordPlaceholder(password))
                    return password;
            }

            if (TrySplitQuery(previousUrl, out _, out var parameters))
            {
                var password = parameters
                    .Where(x => IsAuthPassword(GetKey(x)))
                    .Select(GetEncodedValue)
                    .FirstOrDefault(x => !Connection.IsPasswordPlaceholder(x));
                if (password != null)
                    return password;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the entries for a key in the previous URLs, as they are written there.
    /// </summary>
    /// <param name="key">The decoded key to find (case-insensitive).</param>
    /// <param name="encodedKey">The key as it is written in the new URL.</param>
    /// <param name="previousUrls">The previous URLs, used as a priority list.</param>
    /// <returns>The entries of the first URL that has a value for the key that is not masked.</returns>
    private static List<string> GetPreviousParameters(string key, string encodedKey, IReadOnlyList<string>? previousUrls)
    {
        var previous = new List<string>();

        // Search through previous URLs in priority order
        if (previousUrls != null)
        {
            foreach (var previousUrl in previousUrls)
            {
                if (string.IsNullOrEmpty(previousUrl))
                    continue;

                previous = TrySplitQuery(previousUrl, out _, out var previousParameters)
                    ? previousParameters.Where(x => string.Equals(GetKey(x), key, StringComparison.OrdinalIgnoreCase)).ToList()
                    : [];

                if (previous.Any(x => !Connection.IsPasswordPlaceholder(GetEncodedValue(x))))
                    break;
            }
        }

        // The password may have been in the user info of the previous URL, and a UI moved it to the query
        if (previous.Count == 0 && IsAuthPassword(key))
        {
            var password = GetPreviousPassword(previousUrls);
            if (password != null)
                previous = [encodedKey + "=" + password];
        }

        if (previous.Count == 0)
            throw new InvalidOperationException($"Missing previous value for protected parameter '{key}'.");

        return previous;
    }

    /// <summary>
    /// Finds the password in the user info of a URL (user:password@host), as it is written.
    /// </summary>
    /// <param name="url">The URL to look in.</param>
    /// <param name="match">The match, with the part before the password in the group "before" and the password in the group "password".</param>
    /// <returns><c>true</c> if the URL has a password in its user info; <c>false</c> otherwise.</returns>
    private static bool TryGetUserInfoPassword(string url, out System.Text.RegularExpressions.Match match)
    {
        match = UserInfoPasswordRegex.Match(url);

        // The pattern follows the parser of RelaxedUri. A path that the parser does not read as a URL,
        // such as a Windows path with a ':' or '@' (file://c:\@folder), has no user info.
        return match.Success && new Library.Utility.RelaxedUri(url).Password != null;
    }

    /// <summary>
    /// Matches the password in the user info of a URL, as the parser of RelaxedUri reads it
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex UserInfoPasswordRegex =
        new(@"^(?<before>[^:]+://[^:\?/]+:)(?<password>[^@:\?/]*)(?=@)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Splits a URL into the part up to and including the '?' and the query parameters, as they are written.
    /// </summary>
    /// <param name="url">The URL to split.</param>
    /// <param name="beforeQuery">The part of the URL before the query, including the '?'.</param>
    /// <param name="parameters">The query parameters, still encoded.</param>
    /// <returns><c>true</c> if the URL has a query; <c>false</c> otherwise.</returns>
    private static bool TrySplitQuery(string url, out string beforeQuery, out string[] parameters)
    {
        beforeQuery = url;
        parameters = [];

        // The URL is parsed only to find out if it has a query, and to reject URLs that cannot be parsed.
        // The query starts at the first raw '?', as no part before it may contain one.
        if (string.IsNullOrWhiteSpace(new Library.Utility.RelaxedUri(url).Query))
            return false;

        var index = url.IndexOf('?');
        if (index < 0)
            return false;

        beforeQuery = url.Substring(0, index + 1);
        parameters = url.Substring(index + 1).Split('&');
        return true;
    }

    /// <summary>
    /// Gets the key of a query parameter, as it is written.
    /// </summary>
    private static string GetEncodedKey(string parameter)
    {
        var index = parameter.IndexOf('=');
        return index < 0 ? parameter : parameter.Substring(0, index);
    }

    /// <summary>
    /// Gets the decoded key of a query parameter.
    /// </summary>
    private static string GetKey(string parameter)
        => Library.Utility.UrlEncoding.UrlDecode(GetEncodedKey(parameter));

    /// <summary>
    /// Gets the value of a query parameter, as it is written, or an empty string if it has none.
    /// </summary>
    private static string GetEncodedValue(string parameter)
    {
        var index = parameter.IndexOf('=');
        return index < 0 ? "" : parameter.Substring(index + 1);
    }
}
