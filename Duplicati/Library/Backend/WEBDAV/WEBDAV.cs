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

using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using System.Net;
using System.Runtime.CompilerServices;
using Duplicati.StreamUtil;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend
{
    public class WEBDAV : IStreamingBackend, IRenameEnabledBackend, IModificationTimeEnabledBackend, IFolderEnabledBackend
    {
        /// <summary>
        /// The integrated authentication option name
        /// </summary>
        private const string INTEGRATED_AUTHENTICATION_OPTION = "integrated-authentication";
        /// <summary>
        /// The force digest authentication option name
        /// </summary>
        private const string FORCE_DIGEST_AUTHENTICATION_OPTION = "force-digest-authentication";
        /// <summary>
        /// The debug propfind file option name
        /// </summary>
        private const string DEBUG_PROPFIND_FILE_OPTION = "debug-propfind-file";
        /// <summary>
        /// The use extended propfind option name
        /// </summary>
        private const string USE_EXTENDED_PROPFIND_OPTION = "use-extended-propfind";
        /// <summary>
        /// The use legacy propfind parsing option name
        /// </summary>
        private const string USE_LEGACY_PROPFIND_PARSING_OPTION = "use-legacy-parsing";
        /// <summary>
        /// The client certificate option name
        /// </summary>
        private const string CLIENT_CERTIFICATE_OPTION = "webdav-client-certificate";
        /// <summary>
        /// The client certificate password option name
        /// </summary>
        private const string CLIENT_CERTIFICATE_PASSWORD_OPTION = "webdav-client-certificate-password";

        /// <summary>
        /// The client certificate to present to the server, if any
        /// </summary>
        private readonly System.Security.Cryptography.X509Certificates.X509Certificate2? m_clientCertificate;

        /// <summary>
        /// The credentials to use for the connection
        /// </summary>
        private readonly NetworkCredential? m_userInfo;
        /// <summary>
        /// The URL to connect to
        /// </summary>
        private readonly string m_url;
        /// <summary>
        /// The path to use for all operations
        /// </summary>
        private readonly string m_path;
        /// <summary>
        /// The sanitized URL to use for listing
        /// </summary>
        private readonly string m_sanitizedUrl;
        /// <summary>
        /// The reverse protocol URL to use for listing
        /// </summary>
        private readonly string m_reverseProtocolUrl;
        /// <summary>
        /// The raw URL to use for listing
        /// </summary>
        private readonly string m_rawurl;
        /// <summary>
        /// The raw URL with port to use for listing
        /// </summary>
        private readonly string m_rawurlPort;
        /// <summary>
        /// The DNS name used for the connection
        /// </summary>
        private readonly string m_dnsName;
        /// <summary>
        /// Flag to indicate if integrated authentication should be used
        /// </summary>
        private readonly bool m_useIntegratedAuthentication = false;
        /// <summary>
        /// Flag to indicate if digest authentication should be used
        /// </summary>
        private readonly bool m_forceDigestAuthentication = false;
        /// <summary>
        /// The timeouts to use for the operations
        /// </summary>
        private readonly TimeoutOptionsHelper.Timeouts m_timeouts;
        /// <summary>
        /// The options for the SSL certificate validation
        /// </summary>
        private readonly SslOptionsHelper.SslCertificateOptions m_certificateOptions;
        /// <summary>
        /// The DSCP value to mark the connections with, if any
        /// </summary>
        private readonly DscpOptionsHelper.DscpOptions m_dscpOptions;
        /// <summary>
        /// Flag indicating if the legacy PROPFIND parsing should be used
        /// </summary>
        private readonly bool m_useLegacyParsing;
        /// <summary>
        /// The base URI that represents the configured WebDAV root
        /// </summary>
        private readonly System.Uri m_baseUri;
        /// <summary>
        /// Known path prefixes used to interpret PROPFIND href responses
        /// </summary>
        private readonly List<string> m_propfindPathPrefixes;

        /// <summary>
        /// A list of files seen in the last List operation.
        /// It is used to detect a problem with IIS where a file is listed,
        /// but IIS responds 404 because the file mapping is incorrect.
        /// </summary>
        private HashSet<string>? m_filenamelist = null;

        // According to the WEBDAV standard, the "allprop" request should return all properties, however this seems to fail on some servers (box.net).
        // I've found this description: http://www.webdav.org/specs/rfc2518.html#METHOD_PROPFIND
        //  "An empty PROPFIND request body MUST be treated as a request for the names and values of all properties."
        //
        private static readonly byte[] PROPFIND_BODY_EXT = System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><D:propfind xmlns:D=\"DAV:\"><D:allprop/></D:propfind>");
        private static readonly byte[] PROPFIND_BODY_EMPTY = new byte[0];

        /// <summary>
        /// The HTTP client to use for all operations
        /// </summary>
        private HttpClient? m_httpClient = null;

        /// <summary>
        /// If set, the PROPFIND response will be written to this file for debugging purposes.
        /// </summary>
        private readonly string? m_debugPropfindFile;

        /// <summary>
        /// Flag to indicate if extended PROPFIND should be used.
        /// </summary>
        private readonly bool m_useExtendedPropfind;

        public WEBDAV()
        {
            m_url = string.Empty;
            m_path = string.Empty;
            m_sanitizedUrl = string.Empty;
            m_reverseProtocolUrl = string.Empty;
            m_rawurl = string.Empty;
            m_rawurlPort = string.Empty;
            m_dnsName = string.Empty;
            m_certificateOptions = null!;
            m_timeouts = null!;
            m_dscpOptions = null!;
            m_useLegacyParsing = false;
            m_baseUri = null!;
            m_propfindPathPrefixes = null!;
        }

        /// <summary>
        /// Turns the escaped path of the destination url into the one the responses are compared
        /// against: rooted, ending in a separator, and decoded exactly once.
        /// </summary>
        /// <remarks>
        /// This decodes with <see cref="Utility.UrlEncoding.UrlPathDecode"/>, which is what the
        /// five places that read a path out of a PROPFIND response use. The configured path and
        /// the names taken from the responses are compared with StartsWith, so they have to come
        /// out of the same decoder or the comparison stops matching.
        /// </remarks>
        /// <param name="path">The escaped path, as <see cref="System.Uri.AbsolutePath"/> gives it</param>
        /// <returns>The path to compare the responses against</returns>
        internal static string NormalizePath(string path)
        {
            if (!path.StartsWith("/", StringComparison.Ordinal))
                path = "/" + path;

            return Utility.UrlEncoding.UrlPathDecode(Util.AppendDirSeparator(path, "/"));
        }

        /// <summary>
        /// The parts of a webdav url that the backend configures itself from.
        /// </summary>
        /// <param name="Host">The server to connect to. An IPv6 literal keeps its brackets.</param>
        /// <param name="Port">The port, or -1 when the url does not name one.</param>
        /// <param name="Path">The path, decoded, rooted and ending in a separator. Compared against the responses.</param>
        /// <param name="EscapedPath">The same path still escaped, rooted and ending in a separator. Used to build the requests.</param>
        /// <param name="Username">The user from the url, or null when it has none.</param>
        /// <param name="Password">The password from the url, or null when it has none.</param>
        /// <remarks>
        /// The two paths are separate on purpose. Reading a path out of a url that had already been
        /// decoded is what turned a folder named "My+Folder" into "My Folder": a "+" means a space
        /// in a query string and nowhere else, and decoding twice also lost a literal percent sign.
        /// Reported as issue #4880.
        /// </remarks>
        internal readonly record struct WebDavUrl(string Host, int Port, string Path, string EscapedPath, string? Username, string? Password);

        /// <summary>
        /// Splits a webdav url into the parts the backend needs.
        /// </summary>
        /// <param name="url">The url to split.</param>
        /// <returns>The parts the backend needs.</returns>
        internal static WebDavUrl ParseWebDavUrl(string url)
        {
            var uri = new System.Uri(url);
            uri.RequireHost(url);
            uri.RequireNoFragment(url);

            // AbsolutePath is still escaped, which is what the requests need. The previous parser
            // handed the path over already decoded, so decoding it again lost anything that was
            // spelled with a percent sign.
            var escaped = Util.AppendDirSeparator(uri.AbsolutePath, "/");

            // The user info is not decoded, so it is decoded here.
            var userinfo = uri.UserInfo.Split(new[] { ':' }, 2);
            var username = userinfo.Length > 0 && userinfo[0].Length > 0 ? System.Uri.UnescapeDataString(userinfo[0]) : null;
            var password = userinfo.Length > 1 ? System.Uri.UnescapeDataString(userinfo[1]) : null;

            // webdav is not a scheme with a registered default port, so an url without one answers
            // -1 here, the same way the previous parser did.
            return new WebDavUrl(uri.Host, uri.Port, NormalizePath(escaped), escaped, username, password);
        }

        /// <summary>
        /// Constructor used by the tests, so the requests can be observed without a server.
        /// </summary>
        /// <param name="url">The destination url</param>
        /// <param name="options">The options to use</param>
        /// <param name="handler">The handler that answers the requests</param>
        internal WEBDAV(string url, Dictionary<string, string?> options, HttpMessageHandler handler)
            : this(url, options)
            => m_httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        public WEBDAV(string url, Dictionary<string, string?> options)
        {
            var u = ParseWebDavUrl(url);
            m_dnsName = u.Host;
            var auth = AuthOptionsHelper.Parse(options, u.Username, u.Password);
            if (auth.HasUsername)
            {
                m_userInfo = new NetworkCredential() { Domain = "" };
                m_userInfo.UserName = auth.Username;
                if (auth.HasPassword)
                    m_userInfo.Password = auth.Password;
            }

            m_certificateOptions = SslOptionsHelper.Parse(options);
            m_useIntegratedAuthentication = Utility.Utility.ParseBoolOption(options, INTEGRATED_AUTHENTICATION_OPTION);
            m_forceDigestAuthentication = Utility.Utility.ParseBoolOption(options, FORCE_DIGEST_AUTHENTICATION_OPTION);
            m_useExtendedPropfind = Utility.Utility.ParseBoolOption(options, USE_EXTENDED_PROPFIND_OPTION);
            m_useLegacyParsing = Utility.Utility.ParseBoolOption(options, USE_LEGACY_PROPFIND_PARSING_OPTION);
            m_debugPropfindFile = options.GetValueOrDefault(DEBUG_PROPFIND_FILE_OPTION);

            var clientCertificatePath = options.GetValueOrDefault(CLIENT_CERTIFICATE_OPTION);
            if (!string.IsNullOrWhiteSpace(clientCertificatePath))
            {
                try
                {
                    m_clientCertificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
                        clientCertificatePath,
                        options.GetValueOrDefault(CLIENT_CERTIFICATE_PASSWORD_OPTION));
                }
                catch (Exception ex)
                {
                    throw new UserInformationException(Strings.WEBDAV.ClientCertificateLoadError(clientCertificatePath, ex.Message), "WebDAVClientCertificateLoadFailed", ex);
                }
            }

            // Explicitly support setups with no username and password
            if (m_forceDigestAuthentication && m_userInfo == null)
                throw new UserInformationException(Strings.WEBDAV.UsernameRequired, "UsernameRequired");

            // The escaped path goes into the url the requests are sent to, so a folder named
            // "My+Folder" is asked for by that name rather than by "My Folder".
            m_url = m_certificateOptions.UseSSL ? "https" : "http";
            m_url += "://" + u.Host + (u.Port >= 0 ? ":" + u.Port.ToString() : "") + u.EscapedPath;

            m_path = u.Path;

            // The four urls below are only ever used as candidate prefixes for the paths a server
            // puts in a PROPFIND response, and the shapes they happen to have are what makes that
            // matching tolerant. They keep the previous builder so the candidates stay the same.
            m_rawurl = new Utility.RelaxedUri(m_certificateOptions.UseSSL ? "https" : "http", u.Host, m_path).ToString();

            int port = u.Port;
            if (port <= 0)
                port = m_certificateOptions.UseSSL ? 443 : 80;

            m_rawurlPort = new Utility.RelaxedUri(m_certificateOptions.UseSSL ? "https" : "http", u.Host, m_path, null, null, null, port).ToString();
            m_sanitizedUrl = new Utility.RelaxedUri(m_certificateOptions.UseSSL ? "https" : "http", u.Host, m_path).ToString();
            m_reverseProtocolUrl = new Utility.RelaxedUri(m_certificateOptions.UseSSL ? "http" : "https", u.Host, m_path).ToString();
            m_timeouts = TimeoutOptionsHelper.Parse(options);
            m_dscpOptions = DscpOptionsHelper.Parse(options, null);

            m_baseUri = new System.Uri(m_url, System.UriKind.Absolute);
            m_propfindPathPrefixes = BuildPropfindPrefixes();
        }

        private List<string> BuildPropfindPrefixes()
        {
            var prefixes = new HashSet<string>(StringComparer.Ordinal);

            AddPropfindPrefix(prefixes, "/");
            AddPropfindPrefix(prefixes, m_baseUri.AbsolutePath);
            AddPropfindPrefix(prefixes, m_path);
            AddPropfindPrefix(prefixes, CollapseSlashes(m_path));
            AddPropfindPrefixFromUri(prefixes, m_url);
            AddPropfindPrefixFromUri(prefixes, m_rawurl);
            AddPropfindPrefixFromUri(prefixes, m_rawurlPort);
            AddPropfindPrefixFromUri(prefixes, m_sanitizedUrl);
            AddPropfindPrefixFromUri(prefixes, m_reverseProtocolUrl);

            var ordered = new List<string>(prefixes);
            ordered.Sort((left, right) => right.Length.CompareTo(left.Length));
            return ordered;
        }

        /// <summary>
        /// Replaces each run of slashes in a path with a single slash
        /// </summary>
        /// <remarks>
        /// Some servers read "//folder" as "/folder" and answer with the latter, so a destination url
        /// with an extra slash has to be recognized in that form as well. Reported as issue #8518.
        /// </remarks>
        /// <param name="path">The rooted path, ending in a separator</param>
        /// <returns>The path without empty segments</returns>
        private static string CollapseSlashes(string path)
            => "/" + string.Concat(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(x => x + "/"));

        private static void AddPropfindPrefixFromUri(HashSet<string> prefixes, string? uri)
        {
            if (string.IsNullOrWhiteSpace(uri))
                return;

            if (System.Uri.TryCreate(uri, System.UriKind.Absolute, out var parsed))
                AddPropfindPrefix(prefixes, parsed.AbsolutePath);
        }

        private static void AddPropfindPrefix(HashSet<string> prefixes, string? path)
        {
            if (path == null)
                return;

            var normalized = Utility.UrlEncoding.UrlPathDecode(path);

            if (!normalized.StartsWith("/", StringComparison.Ordinal))
                normalized = "/" + normalized;

            if (!normalized.EndsWith("/", StringComparison.Ordinal))
                normalized += "/";

            prefixes.Add(normalized);
        }

        private string? ExtractNameFromPropfindHref(string hrefValue)
        {
            if (string.IsNullOrWhiteSpace(hrefValue))
                return null;

            var trimmed = hrefValue.Trim();

            // On Linux and macOS a path such as "/dav/folder" parses as an absolute file uri, whose path
            // escapes the percent signs again, so it is read relative to the server like on Windows
            if (!System.Uri.TryCreate(trimmed, System.UriKind.Absolute, out var hrefUri) || hrefUri.IsFile)
            {
                if (System.Uri.TryCreate(trimmed, System.UriKind.Relative, out var relativeUri))
                {
                    hrefUri = new System.Uri(m_baseUri, relativeUri);
                }
                else
                {
                    var decodedValue = Utility.UrlEncoding.UrlPathDecode(trimmed);
                    return ExtractRelativeFromDecodedPath(decodedValue);
                }
            }

            var decodedPath = Utility.UrlEncoding.UrlPathDecode(hrefUri.AbsolutePath);
            var name = ExtractRelativeFromDecodedPath(decodedPath);
            if (!string.IsNullOrEmpty(name))
                return name;

            var decodedHref = Utility.UrlEncoding.UrlPathDecode(trimmed);
            return ExtractRelativeFromDecodedPath(decodedHref);
        }

        private string? ExtractRelativeFromDecodedPath(string decodedPath)
        {
            if (string.IsNullOrEmpty(decodedPath))
                return null;

            var comparisonPath = decodedPath.StartsWith("/", StringComparison.Ordinal)
                ? decodedPath
                : "/" + decodedPath;

            foreach (var prefix in m_propfindPathPrefixes)
            {
                if (comparisonPath.Equals(prefix, StringComparison.Ordinal))
                    return null;

                if (comparisonPath.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var remainder = comparisonPath.Substring(prefix.Length);
                    return remainder.Length == 0 ? null : remainder;
                }

                var trimmedPrefix = prefix.EndsWith("/", StringComparison.Ordinal)
                    ? prefix.Substring(0, prefix.Length - 1)
                    : prefix;

                if (trimmedPrefix.Length > 0)
                {
                    if (comparisonPath.Equals(trimmedPrefix, StringComparison.Ordinal))
                        return null;

                    if (comparisonPath.StartsWith(trimmedPrefix + "/", StringComparison.Ordinal))
                    {
                        var remainder = comparisonPath.Substring(trimmedPrefix.Length + 1);
                        return remainder.Length == 0 ? null : remainder;
                    }
                }
            }

            if (comparisonPath.StartsWith("/", StringComparison.Ordinal))
            {
                var remainder = comparisonPath.Substring(1);
                return remainder.Length == 0 ? null : remainder;
            }

            return comparisonPath.Length == 0 ? null : comparisonPath;
        }

        private string? ExtractNameFromPropfindHrefLegacy(string hrefValue)
        {
            if (string.IsNullOrWhiteSpace(hrefValue))
                return null;

            string name = Utility.UrlEncoding.UrlPathDecode(hrefValue);

            string cmp_path;

            if (name.StartsWith(m_url, StringComparison.Ordinal))
                cmp_path = m_url;
            else if (name.StartsWith(m_rawurl, StringComparison.Ordinal))
                cmp_path = m_rawurl;
            else if (name.StartsWith(m_rawurlPort, StringComparison.Ordinal))
                cmp_path = m_rawurlPort;
            else if (name.StartsWith(m_path, StringComparison.Ordinal))
                cmp_path = m_path;
            else if (name.StartsWith("/" + m_path, StringComparison.Ordinal))
                cmp_path = "/" + m_path;
            else if (name.StartsWith(m_sanitizedUrl, StringComparison.Ordinal))
                cmp_path = m_sanitizedUrl;
            else if (name.StartsWith(m_reverseProtocolUrl, StringComparison.Ordinal))
                cmp_path = m_reverseProtocolUrl;
            else if (name.StartsWith(CollapseSlashes(m_path), StringComparison.Ordinal))
                cmp_path = CollapseSlashes(m_path);
            else
                return null;

            if (name.Length <= cmp_path.Length)
                return null;

            return name.Substring(cmp_path.Length);
        }

        /// <summary>
        /// Creates the handler that marks its connections with the DSCP value.
        /// Only this kind of handler can open its connections itself, so it is used when the mark is asked for.
        /// </summary>
        /// <returns>The handler to use</returns>
        private SocketsHttpHandler CreateMarkingHandler()
        {
            var handler = m_dscpOptions.ConfigureHandler(m_certificateOptions.ConfigureHandler(new SocketsHttpHandler()));

            if (m_clientCertificate != null)
                handler.SslOptions.ClientCertificates = [m_clientCertificate];

            if (m_useIntegratedAuthentication)
            {
                handler.Credentials = CredentialCache.DefaultCredentials;
            }
            else if (m_forceDigestAuthentication)
            {
                handler.Credentials = new CredentialCache
                {
                    { new System.Uri(m_url), "Digest", m_userInfo! }
                };
            }

            return handler;
        }

        /// <summary>
        /// Gets the HTTP client to use for all operations
        /// </summary>
        /// <returns>The HTTP client to use</returns>
        private HttpClient GetHttpClient()
        {
            if (m_httpClient == null)
            {
                if (m_dscpOptions.IsSet)
                {
                    m_httpClient = new HttpClient(CreateMarkingHandler());
                }
                else
                {
                    var httpHandler = new HttpClientHandler();
                    HttpClientHelper.ConfigureHandlerCertificateValidator(httpHandler, m_certificateOptions.AcceptAllCertificates, m_certificateOptions.AcceptSpecificCertificateHashes, m_certificateOptions.IgnoreRevocationFailure);

                    if (m_clientCertificate != null)
                    {
                        httpHandler.ClientCertificateOptions = ClientCertificateOption.Manual;
                        httpHandler.ClientCertificates.Add(m_clientCertificate);
                    }

                    if (m_useIntegratedAuthentication)
                    {
                        httpHandler.UseDefaultCredentials = true;
                    }
                    else if (m_forceDigestAuthentication)
                    {
                        httpHandler.Credentials = new CredentialCache
                        {
                            { new System.Uri(m_url), "Digest", m_userInfo! }
                        };
                    }

                    m_httpClient = HttpClientHelper.CreateClient(httpHandler);
                }

                m_httpClient.Timeout = Timeout.InfiniteTimeSpan;

                if (!m_useIntegratedAuthentication && !m_forceDigestAuthentication && m_userInfo != null)
                {
                    m_httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                        "Basic",
                        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{m_userInfo.UserName}:{m_userInfo.Password}"))
                    );
                }
            }

            return m_httpClient;
        }

        /// <summary>
        /// Throws if the response is not a success. If the server is rate limiting the requests, the
        /// exception carries the Retry-After value, so the retry waits as long as the server asks for.
        /// </summary>
        /// <param name="response">The response to check</param>
        private static void EnsureSuccess(HttpResponseMessage response)
        {
            try
            {
                response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException(ex.Message, new TooManyRequestException(response.Headers.RetryAfter!), ex.StatusCode);
            }
        }

        #region IBackend Members

        ///<inheritdoc/>
        public string DisplayName => Strings.WEBDAV.DisplayName;

        ///<inheritdoc/>
        public string ProtocolKey => "webdav";

        ///<inheritdoc/>
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            var entries = await PropfindAsync(string.Empty, "1", cancelToken).ConfigureAwait(false);
            if (entries == null)
            {
                m_filenamelist = new();
                yield break;
            }

            m_filenamelist = entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (cancelToken.IsCancellationRequested)
                    yield break;

                yield return entry;
            }
        }

        ///<inheritdoc/>
        public async IAsyncEnumerable<IFileEntry> ListAsync(string? path, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var folder = ToRelativeFolder(path);
            var entries = await PropfindAsync(folder, "1", cancellationToken).ConfigureAwait(false);
            if (entries == null)
                yield break;

            foreach (var entry in entries)
            {
                if (cancellationToken.IsCancellationRequested)
                    yield break;

                // The names are relative to the backend folder, and the listing includes the
                // listed folder itself, which may be given with or without the trailing slash
                if (!entry.Name.StartsWith(folder, StringComparison.Ordinal))
                    continue;

                var name = entry.Name.Substring(folder.Length);
                if (name.Length == 0 || name == "/")
                    continue;

                yield return WithName(entry, name);
            }
        }

        ///<inheritdoc/>
        public async Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
        {
            var relative = (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
            if (relative.Trim('/').Length == 0)
                return new FileEntry(string.Empty) { IsFolder = true };

            List<IFileEntry>? entries;
            try
            {
                entries = await PropfindAsync(relative, "0", cancellationToken).ConfigureAwait(false);
            }
            catch (FolderMissingException)
            {
                return null;
            }

            var entry = entries?.FirstOrDefault();
            if (entry == null)
                return null;

            var trimmed = relative.TrimEnd('/');
            return WithName(entry, trimmed.Substring(trimmed.LastIndexOf('/') + 1));
        }

        ///<inheritdoc/>
        public bool HasCaseSensitivePaths => false;

        /// <summary>
        /// Turns a folder path below the backend folder into the form the listing names start with:
        /// no leading slash, and a trailing slash unless it is the backend folder itself
        /// </summary>
        /// <param name="path">The folder path, with either separator, empty or null for the backend folder</param>
        /// <returns>The relative folder path</returns>
        internal static string ToRelativeFolder(string? path)
        {
            var folder = (path ?? string.Empty).Replace('\\', '/').Trim('/');
            return folder.Length == 0 ? string.Empty : folder + "/";
        }

        /// <summary>
        /// Copies an entry with a new name, adding the trailing slash to a folder name
        /// </summary>
        /// <param name="entry">The entry to copy</param>
        /// <param name="name">The new name</param>
        /// <returns>The copied entry</returns>
        private static FileEntry WithName(IFileEntry entry, string name)
            => new FileEntry(entry.IsFolder ? Util.AppendDirSeparator(name, "/") : name, entry.Size, entry.LastAccess, entry.LastModification)
            {
                IsFolder = entry.IsFolder
            };

        /// <summary>
        /// Sends a PROPFIND request for a path below the backend folder
        /// </summary>
        /// <param name="remotename">The path to ask for, relative to the backend folder, empty for the backend folder</param>
        /// <param name="depth">The value of the Depth header</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The entries in the response, named relative to the backend folder, or null if the response has none</returns>
        private async Task<List<IFileEntry>?> PropfindAsync(string remotename, string depth, CancellationToken cancelToken)
        {
            var body = m_useExtendedPropfind ? PROPFIND_BODY_EXT : PROPFIND_BODY_EMPTY;
            using var request = CreateRequest(remotename, new HttpMethod("PROPFIND"));
            request.Headers.Add("Depth", depth);
            request.Content = new StreamContent(new MemoryStream(body));
            request.Content.Headers.ContentLength = body.Length;

            var doc = new System.Xml.XmlDocument();

            try
            {
                using var response = await Utility.Utility.WithTimeout(m_timeouts.ListTimeout, cancelToken, ct =>
                    GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                ).ConfigureAwait(false);

                EnsureSuccess(response);

                using var sourceStream = await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, ct =>
                    response.Content.ReadAsStreamAsync(ct)
                ).ConfigureAwait(false);

                using var timeoutStream = sourceStream.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
                if (!string.IsNullOrWhiteSpace(m_debugPropfindFile))
                {
                    // Write the response to a file for debugging purposes
                    using (var debugStream = File.Create(m_debugPropfindFile))
                        await timeoutStream.CopyToAsync(debugStream, cancelToken).ConfigureAwait(false);

                    doc.Load(m_debugPropfindFile);
                }
                else
                {
                    doc.Load(timeoutStream);
                }
            }
            catch (HttpRequestException wex)
            {
                var inner = wex.InnerException;
                while (inner != null)
                {
                    if (inner is SslCertificateValidator.InvalidCertificateException)
                        throw inner;
                    inner = inner.InnerException;
                }

                if (wex.StatusCode == HttpStatusCode.NotFound || wex.StatusCode == HttpStatusCode.Conflict)
                    throw new FolderMissingException(Strings.WEBDAV.MissingFolderError(m_path + remotename, wex.Message), wex);

                if (wex.StatusCode == HttpStatusCode.MethodNotAllowed)
                    throw new UserInformationException(Strings.WEBDAV.MethodNotAllowedError((HttpStatusCode)wex.StatusCode), "WebdavMethodNotAllowed", wex);

                throw;
            }

            var nm = new System.Xml.XmlNamespaceManager(doc.NameTable);
            nm.AddNamespace("D", "DAV:");

            var lst = doc.SelectNodes("D:multistatus/D:response/D:href", nm);
            if (lst == null)
                return null;

            var entries = new List<IFileEntry>();
            foreach (var n in lst.Cast<System.Xml.XmlNode>())
            {
                var name = m_useLegacyParsing
                    ? ExtractNameFromPropfindHrefLegacy(n.InnerText)
                    : ExtractNameFromPropfindHref(n.InnerText) ?? ExtractNameFromPropfindHrefLegacy(n.InnerText);

                if (string.IsNullOrEmpty(name))
                    continue;

                var size = -1L;
                var lastAccess = new DateTime();
                var lastModified = new DateTime();
                var isCollection = false;

                var stat = n.ParentNode?.SelectSingleNode("D:propstat/D:prop", nm);
                if (stat != null)
                {
                    var s = stat.SelectSingleNode("D:getcontentlength", nm);
                    if (s != null)
                        size = long.Parse(s.InnerText);
                    s = stat.SelectSingleNode("D:getlastmodified", nm);
                    if (s != null)
                        try
                        {
                            // Not important if this succeeds.
                            // The value is normally an RFC 1123 date in GMT; a plain parse would convert it to
                            // local time, which the remote synchronization planner then compares against the
                            // UTC timestamps of other backends. A value without a zone is taken as UTC.
                            lastAccess = lastModified = DateTime.Parse(s.InnerText, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
                        }
                        catch { }

                    s = stat.SelectSingleNode("D:iscollection", nm);
                    if (s != null)
                        isCollection = s.InnerText.Trim() == "1";
                    else
                        isCollection = stat.SelectSingleNode("D:resourcetype/D:collection", nm) != null;
                }

                // The URL of a collection ends with a slash. Some servers do not mark the collection in
                // the properties read above, and a folder must not be listed as a file (issue #8395)
                if (!isCollection && n.InnerText.Trim().EndsWith('/'))
                    isCollection = true;

                var fe = new FileEntry(name, size, lastAccess, lastModified)
                {
                    IsFolder = isCollection
                };

                entries.Add(fe);
            }

            return entries;
        }

        ///<inheritdoc/>
        public async Task PutAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            await using FileStream fs = File.OpenRead(filename);
            await PutAsync(remotename, fs, cancelToken).ConfigureAwait(false);
        }

        ///<inheritdoc/>
        public async Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            await using var fs = File.Create(filename);
            await GetAsync(remotename, fs, cancelToken).ConfigureAwait(false);
        }

        ///<inheritdoc/>
        public async Task DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            try
            {
                await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, async ct =>
                {
                    using var request = CreateRequest(remotename);
                    request.Method = HttpMethod.Delete;

                    var response = await GetHttpClient().SendAsync(request, ct).ConfigureAwait(false);

                    EnsureSuccess(response);
                }).ConfigureAwait(false);

            }
            catch (HttpRequestException wex)
            {
                if (wex.StatusCode == HttpStatusCode.NotFound)
                    throw new FileMissingException(wex);
                throw;
            }
        }

        ///<inheritdoc/>
        public IList<ICommandLineArgument> SupportedCommands =>
        [
            .. AuthOptionsHelper.GetOptions(),
            new CommandLineArgument(INTEGRATED_AUTHENTICATION_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.WEBDAV.DescriptionIntegratedAuthenticationShort, Strings.WEBDAV.DescriptionIntegratedAuthenticationLong),
            new CommandLineArgument(FORCE_DIGEST_AUTHENTICATION_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.WEBDAV.DescriptionForceDigestShort, Strings.WEBDAV.DescriptionForceDigestLong),
            new CommandLineArgument(DEBUG_PROPFIND_FILE_OPTION, CommandLineArgument.ArgumentType.Path, Strings.WEBDAV.DescriptionDebugPropfindShort, Strings.WEBDAV.DescriptionDebugPropfindLong),
            new CommandLineArgument(USE_EXTENDED_PROPFIND_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.WEBDAV.DescriptionUseExtendedPropfindShort, Strings.WEBDAV.DescriptionUseExtendedPropfindLong),
            new CommandLineArgument(USE_LEGACY_PROPFIND_PARSING_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.WEBDAV.DescriptionUseLegacyPropfindParsingShort, Strings.WEBDAV.DescriptionUseLegacyPropfindParsingLong, "false"),
            new CommandLineArgument(CLIENT_CERTIFICATE_OPTION, CommandLineArgument.ArgumentType.Path, Strings.WEBDAV.DescriptionClientCertificateShort, Strings.WEBDAV.DescriptionClientCertificateLong),
            new CommandLineArgument(CLIENT_CERTIFICATE_PASSWORD_OPTION, CommandLineArgument.ArgumentType.Password, Strings.WEBDAV.DescriptionClientCertificatePasswordShort, Strings.WEBDAV.DescriptionClientCertificatePasswordLong),
            .. SslOptionsHelper.GetOptions(),
            .. TimeoutOptionsHelper.GetOptions(),
            .. DscpOptionsHelper.GetOptions(null)
        ];

        ///<inheritdoc/>
        public string Description => Strings.WEBDAV.Description;

        ///<inheritdoc/>
        public bool SupportsStreaming => true;

        ///<inheritdoc/>
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(new[] { m_dnsName });

        ///<inheritdoc/>
        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => this.TestBackendAsync(alsoWrite, cancelToken);

        ///<inheritdoc/>
        public async Task CreateFolderAsync(CancellationToken cancelToken)
        {
            await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, async ct =>
            {
                using var response = await CreateFolderWithParentsAsync(m_baseUri, ct).ConfigureAwait(false);
                EnsureSuccess(response);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates a folder. The server answers with a conflict when the parent folder
        /// does not exist, and that is then created first.
        /// </summary>
        /// <param name="folder">The url of the folder, ending with a slash</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The response for the folder</returns>
        private async Task<HttpResponseMessage> CreateFolderWithParentsAsync(System.Uri folder, CancellationToken cancelToken)
        {
            var response = await SendMkcolAsync(folder, cancelToken).ConfigureAwait(false);

            var parent = new System.Uri(folder, "..");
            if (response.StatusCode != HttpStatusCode.Conflict || parent.AbsolutePath.Length < 2 || parent == folder)
                return response;

            using (var parentResponse = await CreateFolderWithParentsAsync(parent, cancelToken).ConfigureAwait(false))
                if (!parentResponse.IsSuccessStatusCode)
                    return response;

            response.Dispose();
            return await SendMkcolAsync(folder, cancelToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends the request that creates a folder
        /// </summary>
        /// <param name="folder">The url of the folder</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The response</returns>
        private async Task<HttpResponseMessage> SendMkcolAsync(System.Uri folder, CancellationToken cancelToken)
        {
            using var request = CreateRequest(string.Empty, new HttpMethod("MKCOL"));
            request.RequestUri = folder;
            return await GetHttpClient().SendAsync(request, cancelToken).ConfigureAwait(false);
        }

        #endregion

        #region IDisposable Members

        public void Dispose()
        {
            m_clientCertificate?.Dispose();
        }

        #endregion

        /// <summary>
        /// Escapes a path below the backend folder for a request url. Each folder and file name is
        /// escaped on its own, so the separators between them stay separators.
        /// </summary>
        /// <param name="remotename">The path, relative to the backend folder</param>
        /// <returns>The escaped path</returns>
        internal static string EncodeRelativePath(string remotename)
            => string.Join("/", remotename.Split('/').Select(x => Utility.UrlEncoding.UrlEncode(x).Replace("+", "%20")));

        private HttpRequestMessage CreateRequest(string remotename, HttpMethod? method = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{m_url}{EncodeRelativePath(remotename)}");
            request.Headers.Add("User-Agent", "Duplicati WEBDAV Client v" + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);

            request.Headers.ConnectionClose = !m_useIntegratedAuthentication; // ConnectionClose is incompatible with integrated authentication

            if (method != null)
                request.Method = method;

            return request;

        }

        #region IStreamingBackend Members

        ///<inheritdoc/>
        public Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
            => PutAsync(remotename, stream, null, cancelToken);

        ///<inheritdoc/>
        public Task PutAsync(string remotename, Stream stream, DateTime lastModifiedUtc, CancellationToken cancelToken)
            => PutAsync(remotename, stream, (DateTime?)lastModifiedUtc, cancelToken);

        /// <summary>
        /// Uploads the stream, optionally asking the server to keep the given modification time
        /// </summary>
        /// <param name="remotename">The remote filename</param>
        /// <param name="stream">The stream to upload</param>
        /// <param name="lastModifiedUtc">The modification time to keep, or null for the time of the upload</param>
        /// <param name="cancelToken">The cancellation token</param>
        private async Task PutAsync(string remotename, Stream stream, DateTime? lastModifiedUtc, CancellationToken cancelToken)
        {
            try
            {
                using var request = CreateRequest(remotename, HttpMethod.Put);
                // Nextcloud and ownCloud set the modification time from this header, in seconds
                // since the epoch; other servers ignore it
                if (lastModifiedUtc.HasValue)
                    request.Headers.Add("X-OC-Mtime", Utility.Utility.NormalizeDateTimeToEpochSeconds(lastModifiedUtc.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
                request.Version = HttpVersion.Version11;

                await Utility.Utility.WithUploadTimeout(stream, m_timeouts.ReadWriteTimeout, m_timeouts.UploadCompletionTimeout, cancelToken, async (timeoutStream, ct) =>
                {
                    request.Content = new StreamContent(timeoutStream);
                    request.Content.Headers.ContentLength = stream.Length;
                    request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

                    using var response = await GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    EnsureSuccess(response);
                }).ConfigureAwait(false);
            }
            catch (HttpRequestException wex)
            {
                if (wex.StatusCode == HttpStatusCode.Conflict || wex.StatusCode == HttpStatusCode.NotFound)
                    throw new FolderMissingException(Strings.WEBDAV.MissingFolderError(m_path, wex.Message), wex);

                throw;
            }
        }

        ///<inheritdoc/>
        public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            try
            {
                using var request = CreateRequest(remotename, HttpMethod.Get);
                using var response = await Utility.Utility.WithTimeout(m_timeouts.ShortTimeout, cancelToken, ct =>
                    GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                ).ConfigureAwait(false);
                EnsureSuccess(response);

                // The timeout is on the response, as a timeout on the destination is only seen
                // at the next write, which never comes when the server stops sending
                await using var source = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
                using var timeoutStream = source.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
                await timeoutStream.CopyToAsync(stream, cancelToken).ConfigureAwait(false);
            }
            catch (HttpRequestException wex)
            {
                if (wex.StatusCode == HttpStatusCode.Conflict)
                    throw new FolderMissingException(Strings.WEBDAV.MissingFolderError(m_path, wex.Message), wex);

                if
                (
                    wex.StatusCode == HttpStatusCode.NotFound
                    &&
                    m_filenamelist != null
                    &&
                    m_filenamelist.Contains(remotename)
                )
                    throw new Exception(Strings.WEBDAV.SeenThenNotFoundError(m_path, remotename, Path.GetExtension(remotename), wex.Message), wex);

                if (wex.StatusCode == HttpStatusCode.NotFound)
                    throw new FileMissingException(wex);

                throw;
            }
        }

        public async Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
        {
            try
            {
                using var request = CreateRequest(oldname, new HttpMethod("MOVE"));
                request.Headers.Add("Destination", $"{m_url}{EncodeRelativePath(newname)}");
                request.Headers.Add("Overwrite", "T");

                using var response = await GetHttpClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
                EnsureSuccess(response);
            }
            catch (HttpRequestException wex)
            {
                if (wex.StatusCode == HttpStatusCode.NotFound)
                    throw new FileMissingException(wex);
                throw;
            }
        }

        #endregion
    }
}