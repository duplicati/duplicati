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
using System.Net.Http;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Utility.Options;

/// <summary>
/// Helper class for unified use of SSL certificate options
/// </summary>
public static class SslOptionsHelper
{
    /// <summary>
    /// The name of the ssl option without a prefix
    /// </summary>
    public const string UseSSLOption = "use-ssl";
    /// <summary>
    /// The name of the option that turns TLS off, without a prefix
    /// </summary>
    public const string DisableTlsOption = "disable-tls";
    /// <summary>
    /// The name of the accept any ssl certificate option without a prefix
    /// </summary>
    public const string AcceptAnySslCertificateOption = "accept-any-ssl-certificate";
    /// <summary>
    /// The name of the accept specified ssl hash option without a prefix
    /// </summary>
    public const string AcceptSpecifiedSslHashOption = "accept-specified-ssl-hash";

    /// <summary>
    /// The name of the ignore revocation failure option without a prefix
    /// </summary>
    public const string IgnoreRevocationFailureOption = "ignore-revocation-failure";

    /// <summary>
    /// Gets the SSL certificate options for certificate only
    /// </summary>
    /// <param name="prefix">An optional prefix for the options</param>
    /// <returns>The SSL certificate options</returns>
    public static CommandLineArgument[] GetCertOnlyOptions(string? prefix = null) =>
    [
        new CommandLineArgument($"{prefix}{AcceptAnySslCertificateOption}", CommandLineArgument.ArgumentType.Boolean, Strings.SslOptionsHelper.DescriptionAcceptAnyCertificateShort, Strings.SslOptionsHelper.DescriptionAcceptAnyCertificateLong, "false"),
        new CommandLineArgument($"{prefix}{AcceptSpecifiedSslHashOption}", CommandLineArgument.ArgumentType.String, Strings.SslOptionsHelper.DescriptionAcceptHashShort, Strings.SslOptionsHelper.DescriptionAcceptHashLong),
        new CommandLineArgument($"{prefix}{IgnoreRevocationFailureOption}", CommandLineArgument.ArgumentType.Boolean, Strings.SslOptionsHelper.DescriptionIgnoreRevocationFailureShort, Strings.SslOptionsHelper.DescriptionIgnoreRevocationFailureLong, "false")
    ];

    /// <summary>
    /// Gets the SSL certificate options for SSL only
    /// </summary>
    /// <param name="prefix">An optional prefix for the options</param>
    /// <returns>The SSL certificate options</returns>
    public static CommandLineArgument[] GetSslOnlyOption(string? prefix = null) =>
    [
        new CommandLineArgument($"{prefix}{UseSSLOption}", CommandLineArgument.ArgumentType.Boolean, Strings.SslOptionsHelper.DescriptionUseSSLShort, Strings.SslOptionsHelper.DescriptionUseSSLLong, "false"),
        GetDisableTlsOption(prefix)
    ];

    /// <summary>
    /// Gets the option that turns TLS off, for a destination that declares its own option for turning it on
    /// </summary>
    /// <param name="prefix">An optional prefix for the option</param>
    /// <returns>The option that turns TLS off</returns>
    public static CommandLineArgument GetDisableTlsOption(string? prefix) =>
        new CommandLineArgument($"{prefix}{DisableTlsOption}", CommandLineArgument.ArgumentType.Boolean, Strings.SslOptionsHelper.DescriptionDisableTlsShort, Strings.SslOptionsHelper.DescriptionDisableTlsLong($"{prefix}{UseSSLOption}"), "false");

    /// <summary>
    /// Tells if TLS was turned off with the option for it, which wins over the option that turns TLS on
    /// </summary>
    /// <param name="options">The options to read</param>
    /// <param name="prefix">An optional prefix for the option</param>
    /// <returns><c>true</c> if the connection must not use TLS</returns>
    public static bool IsTlsDisabled(IReadOnlyDictionary<string, string?> options, string? prefix) =>
        Utility.ParseBoolOption(options, $"{prefix}{DisableTlsOption}");

    /// <summary>
    /// A warning about how the two TLS options were given
    /// </summary>
    /// <param name="Id">The id of the log message</param>
    /// <param name="Message">The text for the user</param>
    public sealed record TlsOptionWarning(string Id, string Message);

    /// <summary>
    /// Looks at how the option that turns TLS on and the one that turns it off were given,
    /// and returns the warning the user should get, if any. The values are passed as they
    /// were given, so an option that was not given at all can be told from one that is empty.
    /// </summary>
    /// <param name="useSslGiven">Whether the option that turns TLS on was given</param>
    /// <param name="useSslValue">The value of the option that turns TLS on</param>
    /// <param name="disableTlsGiven">Whether the option that turns TLS off was given</param>
    /// <param name="disableTlsValue">The value of the option that turns TLS off</param>
    /// <returns>The warning, or <c>null</c> if there is nothing to tell</returns>
    public static TlsOptionWarning? GetTlsOptionWarning(bool useSslGiven, string? useSslValue, bool disableTlsGiven, string? disableTlsValue)
    {
        if (!useSslGiven)
            return null;

        var useSsl = Utility.ParseBool(useSslValue, true);
        var disableTls = disableTlsGiven && Utility.ParseBool(disableTlsValue, true);

        if (useSsl && disableTls)
            return new TlsOptionWarning("UseSslAndDisableTls", Strings.SslOptionsHelper.UseSslAndDisableTlsWarning(UseSSLOption, DisableTlsOption));

        // Turning TLS off by saying that it is not turned on is the spelling that goes away
        if (!useSsl && !disableTlsGiven)
            return new TlsOptionWarning("UseSslFalseDeprecated", Strings.SslOptionsHelper.UseSslFalseDeprecatedWarning(UseSSLOption, DisableTlsOption));

        return null;
    }

    /// <summary>
    /// Gets the SSL certificate options
    /// </summary>
    /// <param name="prefix">An optional prefix for the options</param>
    /// <returns>The SSL certificate options</returns>
    public static CommandLineArgument[] GetOptions(string? prefix = null) =>
    [
        .. GetSslOnlyOption(prefix),
        .. GetCertOnlyOptions(prefix)
    ];

    /// <summary>
    /// Parses the SSL certificate options from a dictionary
    /// </summary>
    /// <param name="options">The dictionary to parse</param>
    /// <param name="prefix">An optional prefix for the options</param>
    /// <returns>The parsed SSL certificate options</returns>
    public static SslCertificateOptions Parse(IReadOnlyDictionary<string, string?> options, string? prefix = null)
    {
        var acceptSpecificCertificatesString = options.TryGetValue($"{prefix}{AcceptSpecifiedSslHashOption}", out var value) ? value : null;
        return new SslCertificateOptions(
            Utility.ParseBoolOption(options, $"{prefix}{UseSSLOption}") && !IsTlsDisabled(options, prefix),
            Utility.ParseBoolOption(options, $"{prefix}{AcceptAnySslCertificateOption}"),
            string.IsNullOrWhiteSpace(acceptSpecificCertificatesString) ? Array.Empty<string>() : acceptSpecificCertificatesString.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries),
            Utility.ParseBoolOption(options, $"{prefix}{IgnoreRevocationFailureOption}")
        );
    }

    /// <summary>
    /// Structure to hold the SSL certificate options
    /// </summary>
    /// <param name="UseSSL">Flag to indicate if SSL is used</param>
    /// <param name="AcceptAllCertificates">Flag to accept all certificates</param>
    /// <param name="AcceptSpecificCertificateHashes">Array of specific certificate hashes to accept</param>
    /// <param name="IgnoreRevocationFailure">Flag to ignore certificate revocation check failures</param>
    public sealed record SslCertificateOptions(bool UseSSL, bool AcceptAllCertificates, string[] AcceptSpecificCertificateHashes, bool IgnoreRevocationFailure)
    {
        /// <summary>
        /// Creates a handler with the SSL certificate options
        /// </summary>
        /// <returns>The created handler</returns>
        public HttpClientHandler CreateHandler()
        {
            var handler = new HttpClientHandler();
            return ConfigureHandler(handler);
        }

        /// <summary>
        /// Configures an existing handler with the SSL certificate options
        /// </summary>
        /// <param name="handler">The handler to configure</param>
        /// <returns>The configured handler</returns>
        public HttpClientHandler ConfigureHandler(HttpClientHandler handler)
        {
            HttpClientHelper.ConfigureHandlerCertificateValidator(handler, AcceptAllCertificates, AcceptSpecificCertificateHashes, IgnoreRevocationFailure);
            return handler;
        }
    }
}
