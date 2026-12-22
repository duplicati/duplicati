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

using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;

namespace Duplicati.Library.SourceProvider.Builtin.IMAP;

/// <summary>
/// The connection options of an IMAP source
/// </summary>
/// <param name="Host">The server name</param>
/// <param name="Port">The server port</param>
/// <param name="Username">The username to sign in with</param>
/// <param name="Password">The password to sign in with</param>
/// <param name="Ssl">The TLS options; with <c>use-ssl</c> the connection is encrypted from the start, and otherwise STARTTLS is used when the server offers it</param>
/// <param name="RootFolder">The folder to back up, with the folders below it, or empty for the whole mailbox</param>
public sealed record ImapOptions(string Host, int Port, string Username, string Password, SslOptionsHelper.SslCertificateOptions Ssl, string RootFolder)
{
    /// <summary>
    /// The URL scheme of the source
    /// </summary>
    public const string Scheme = "imap";

    /// <summary>
    /// The port of an IMAP server that uses TLS from the start
    /// </summary>
    public const int SslPort = 993;

    /// <summary>
    /// The port of an IMAP server without TLS, or with STARTTLS
    /// </summary>
    public const int PlainPort = 143;

    /// <summary>
    /// The options the source supports
    /// </summary>
    public static IList<ICommandLineArgument> SupportedCommands =>
    [
        .. AuthOptionsHelper.GetOptions(),
        .. SslOptionsHelper.GetOptions(),
    ];

    /// <summary>
    /// Names the server only, so the password is not written to a log
    /// </summary>
    /// <returns>The server and port</returns>
    public override string ToString() => $"{Host}:{Port}";

    /// <summary>
    /// Reads the options from the source URL and the backup options
    /// </summary>
    /// <param name="url">The source URL, as in imap://mail.example.com/INBOX</param>
    /// <param name="options">The backup options, with those of the URL</param>
    /// <returns>The parsed options</returns>
    public static ImapOptions Parse(string url, IReadOnlyDictionary<string, string?> options)
    {
        var uri = new RelaxedUri(url);
        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new UserInformationException(Strings.ImapSourceProvider.MissingHost, "ImapMissingHost");

        var auth = AuthOptionsHelper.Parse(options, uri.Username, uri.Password);
        if (string.IsNullOrEmpty(auth.Username) || auth.Password == null)
            throw new UserInformationException(Strings.ImapSourceProvider.MissingCredentials, "ImapMissingCredentials");

        var ssl = SslOptionsHelper.Parse(options);
        var port = uri.Port > 0 ? uri.Port : ssl.UseSSL ? SslPort : PlainPort;
        var rootFolder = UrlEncoding.UrlPathDecode(uri.Path ?? string.Empty).Trim('/');

        return new ImapOptions(uri.Host, port, auth.Username, auth.Password, ssl, rootFolder);
    }
}
