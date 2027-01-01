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

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Localization.Short;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using Duplicati.StreamUtil;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend;

public class Jottacloud : IStreamingBackend, IRenameEnabledBackend
{
    private static readonly string TOKEN_URL = AuthIdOptionsHelper.GetOAuthLoginUrl("jottacloud", null);
    private const string JFS_ROOT = "https://jfs.jottacloud.com/jfs";
    private const string JFS_ROOT_UPLOAD = "https://up.jottacloud.com/jfs"; // Separate host for uploading files with the legacy upload
    private const string JFS_API_ROOT = "https://api.jottacloud.com"; // Host for the newer API, used to allocate uploads
    private const string JFS_ALLOCATE_URL = JFS_API_ROOT + "/files/v1/allocate";
    private const string JFS_BUILTIN_DEVICE = "Jotta"; // The built-in device used for the built-in Sync and Archive mount points.
    private static readonly string JFS_DEFAULT_BUILTIN_MOUNT_POINT = "Archive"; // When using the built-in device we pick this mount point as our default.
    private static readonly string JFS_DEFAULT_CUSTOM_MOUNT_POINT = "Duplicati"; // When custom device is specified then we pick this mount point as our default.
    private static readonly string[] JFS_BUILTIN_MOUNT_POINTS = { "Archive", "Sync" }; // Name of built-in mount points that we can use.
    private static readonly string[] JFS_BUILTIN_ILLEGAL_MOUNT_POINTS = { "Trash", "Links", "Latest", "Shared" }; // Name of built-in mount points that we can not use. These are treated as mount points in the API, but they are for used for special functionality and we cannot upload files to them!
    private const string JFS_DEVICE_OPTION = "jottacloud-device";
    private const string JFS_MOUNT_POINT_OPTION = "jottacloud-mountpoint";
    private const string JFS_THREADS = "jottacloud-threads";
    private const string JFS_CHUNKSIZE = "jottacloud-chunksize";
    private const string JFS_LEGACY_UPLOAD = "jottacloud-legacy-upload";
    private const string JFS_DATE_FORMAT = "yyyy'-'MM'-'dd-'T'HH':'mm':'ssK";
    private readonly string m_device;
    private readonly bool m_device_builtin;
    private readonly string m_mountPoint;
    private readonly string m_path;

    private static readonly string JFS_DEFAULT_CHUNKSIZE = "5mb";
    private static readonly string JFS_DEFAULT_THREADS = "4";
    private readonly int m_threads;
    private readonly long m_chunksize;
    private readonly bool m_legacyUpload;
    private readonly TimeoutOptionsHelper.Timeouts m_timeouts;

    private JottacloudAuthHelper? m_oauth;
    private readonly HttpClient? m_httpClient;
    private readonly AuthIdOptionsHelper.AuthIdOptions m_authIdOptions;

    /// <summary>
    /// How long to hold back requests after a rate limit that did not say how long to wait
    /// </summary>
    private static readonly TimeSpan RATE_LIMIT_DELAY = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The URLs and paths used for the requests
    /// </summary>
    /// <param name="Url">The URL of the folder on the JFS host</param>
    /// <param name="DeviceUrl">The URL of the device on the JFS host</param>
    /// <param name="UploadUrl">The URL of the folder on the legacy upload host</param>
    /// <param name="AccountUrl">The URL that identifies the account, used to share the rate limit</param>
    /// <param name="AllocatePath">The unescaped path of the folder, as the allocate API expects it</param>
    private record Urls(string Url, string DeviceUrl, string UploadUrl, string AccountUrl, string AllocatePath);
    private Urls? m_urls;

    public Jottacloud()
    {
        m_device = null!;
        m_mountPoint = null!;
        m_path = null!;
        m_timeouts = null!;
        m_authIdOptions = null!;
    }

    /// <inheritdoc/>
    public Jottacloud(string url, Dictionary<string, string?> options)
    {
        // Duplicati back-end url for Jottacloud is in format "jottacloud://folder/subfolder", we transform them to
        // the Jottacloud REST API (JFS) url format "https://jfs.jottacloud.com/jfs/[username]/[device]/[mountpoint]/[folder]/[subfolder]".

        // Find out what JFS device to use.
        var device = options.GetValueOrDefault(JFS_DEVICE_OPTION);
        if (!string.IsNullOrWhiteSpace(device))
        {
            // Custom device specified.
            m_device = device;
            if (string.Equals(m_device, JFS_BUILTIN_DEVICE, StringComparison.OrdinalIgnoreCase))
            {
                m_device_builtin = true; // Device is configured, but value set to the built-in device!
                m_device = JFS_BUILTIN_DEVICE; // Ensure correct casing (doesn't seem to matter, but in theory it could).
            }
            else
            {
                m_device_builtin = false;
            }
        }
        else
        {
            // Use default: The built-in device.
            m_device = JFS_BUILTIN_DEVICE;
            m_device_builtin = true;
        }

        // Find out what JFS mount point to use on the device.
        var mountPoint = options.GetValueOrDefault(JFS_MOUNT_POINT_OPTION);
        if (!string.IsNullOrWhiteSpace(mountPoint))
        {
            // Custom mount point specified.
            m_mountPoint = mountPoint;

            // If we are using the built-in device make sure we have picked a mount point that we can use.
            if (m_device_builtin)
            {
                // Check that it is not set to one of the special built-in mount points that we definitely cannot make use of.
                if (Array.FindIndex(JFS_BUILTIN_ILLEGAL_MOUNT_POINTS, x => x.Equals(m_mountPoint, StringComparison.OrdinalIgnoreCase)) != -1)
                    throw new UserInformationException(Strings.Jottacloud.IllegalMountPoint, "JottaIllegalMountPoint");
                // Check if it is one of the legal built-in mount points.
                // What to do if it is not is open for discussion: The JFS API supports creation of custom mount points not only
                // for custom (backup) devices, but also for the built-in device. But this will not be visible via the official
                // web interface, so you are kind of working in the dark and need to use the REST API to delete it etc. Therefore
                // we do not allow this for now, although in future maybe we could consider it, as a "hidden" location?
                var i = Array.FindIndex(JFS_BUILTIN_MOUNT_POINTS, x => x.Equals(m_mountPoint, StringComparison.OrdinalIgnoreCase));
                if (i != -1)
                    m_mountPoint = JFS_BUILTIN_MOUNT_POINTS[i]; // Ensure correct casing (doesn't seem to matter, but in theory it could).
                else
                    throw new UserInformationException(Strings.Jottacloud.IllegalMountPoint, "JottaIllegalMountPoint"); // User defined mount points on built-in device currently not allowed.
            }
        }
        else
        {
            m_mountPoint = m_device_builtin ? JFS_DEFAULT_BUILTIN_MOUNT_POINT : // Set a suitable built-in mount point for the built-in device.
                JFS_DEFAULT_CUSTOM_MOUNT_POINT; // Set a suitable default mount point for custom (backup) devices.
        }

        m_authIdOptions = AuthIdOptionsHelper.Parse(options)
            .RequireCredentials(TOKEN_URL);

        // Build URL
        var u = new Utility.RelaxedUri(url);
        m_path = u.HostAndPath; // Host and path of "jottacloud://folder/subfolder" is "folder/subfolder", so the actual folder path within the mount point.
        if (string.IsNullOrEmpty(m_path)) // Require a folder. Actually it is possible to store files directly on the root level of the mount point, but that does not seem to be a good option.
            throw new UserInformationException(Strings.Jottacloud.NoPathError, "JottaNoPath");
        m_path = Util.AppendDirSeparator(m_path, "/");

        var jfsThreads = options.GetValueOrDefault(JFS_THREADS);
        if (string.IsNullOrWhiteSpace(jfsThreads))
            jfsThreads = JFS_DEFAULT_THREADS;

        m_threads = int.Parse(jfsThreads);

        var jfsChunksize = options.GetValueOrDefault(JFS_CHUNKSIZE);
        if (string.IsNullOrWhiteSpace(jfsChunksize))
            jfsChunksize = JFS_DEFAULT_CHUNKSIZE;

        var chunksize = Sizeparser.ParseSize(jfsChunksize, "mb");

        // Chunk size is bound by BinaryReader.ReadBytes(length) where length is an int.

        if (chunksize > int.MaxValue || chunksize < 1024)
            throw new ArgumentOutOfRangeException(nameof(chunksize), $"The chunk size cannot be less than {Utility.Utility.FormatSizeString(1024)}, nor larger than {Utility.Utility.FormatSizeString(int.MaxValue)}");

        m_chunksize = chunksize;
        m_legacyUpload = Utility.Utility.ParseBoolOption(options, JFS_LEGACY_UPLOAD);
        m_timeouts = TimeoutOptionsHelper.Parse(options);
    }

    /// <summary>
    /// Creates a backend that sends its requests through the supplied <see cref="HttpClient"/>,
    /// so the Jottacloud responses can be stubbed in tests
    /// </summary>
    /// <param name="url">The backend url</param>
    /// <param name="options">The options to use</param>
    /// <param name="httpClient">The client to use</param>
    internal Jottacloud(string url, Dictionary<string, string?> options, HttpClient httpClient)
        : this(url, options)
    {
        m_httpClient = httpClient;
    }

    /// <inheritdoc/>
    public string DisplayName => Strings.Jottacloud.DisplayName;

    /// <inheritdoc/>
    public string ProtocolKey => "jottacloud";

    /// <summary>
    /// Creates a request client and configures the request URLs
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The request client and the URLs</returns>
    private async Task<(JottacloudAuthHelper, Urls)> GetClient(CancellationToken cancelToken)
    {
        if (m_oauth == null || m_urls == null)
        {
            m_oauth = await JottacloudAuthHelper.CreateAsync(m_authIdOptions.AuthId!, m_authIdOptions.OAuthUrl, m_httpClient, cancelToken).ConfigureAwait(false);

            // The names can hold characters that end the path of a URL, such as # and ?
            var device = EscapePath(m_device);
            var folder = device + "/" + EscapePath(m_mountPoint) + "/" + EscapePath(m_path);

            var url_device = JFS_ROOT + "/" + m_oauth.Username + "/" + device;
            var url = JFS_ROOT + "/" + m_oauth.Username + "/" + folder;
            var url_upload = JFS_ROOT_UPLOAD + "/" + m_oauth.Username + "/" + folder; // Different hostname, else identical to m_url.

            var allocatePath = "/jfs/" + m_device + "/" + m_mountPoint + "/" + m_path; // The allocate API takes the path without the username

            m_urls = new Urls(url, url_device, url_upload, JFS_ROOT + "/" + m_oauth.Username, allocatePath);
        }

        return (m_oauth, m_urls);
    }

    /// <summary>
    /// Escapes each part of a path for use in a URL
    /// </summary>
    /// <param name="path">The path, with / between the parts</param>
    /// <returns>The escaped path</returns>
    private static string EscapePath(string path)
        => string.Join("/", path.Split('/').Select(System.Uri.EscapeDataString));

    /// <inheritdoc />
    public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
    {
        var doc = new System.Xml.XmlDocument();
        try
        {
            // Send request and load XML response.
            using var req = await CreateRequest(HttpMethod.Get, "", "", false, cancelToken).ConfigureAwait(false);

            using var response = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, m_timeouts.ListTimeout, cancelToken).ConfigureAwait(false);
            await using var rs = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
            await using var ts = rs.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
            doc.Load(ts);

        }
        catch (HttpRequestException wex)
        {
            if (wex.StatusCode == HttpStatusCode.NotFound)
                throw new FolderMissingException(wex);
            throw;
        }
        // Handle XML response. Since we in the constructor demand a folder below the mount point we know the root
        // element must be a "folder", else it could also have been a "mountPoint" (which has a very similar structure).
        // We must check for "deleted" attribute, because files/folders which has it is deleted (attribute contains the timestamp of deletion)
        // so we treat them as non-existent here.
        var xRoot = doc.DocumentElement;
        if (xRoot == null)
            throw new FolderMissingException();
        if (xRoot.Attributes["deleted"] != null)
            throw new FolderMissingException();

        var folders = xRoot.SelectNodes("folders/folder[not(@deleted)]");
        if (folders != null)
            foreach (System.Xml.XmlNode xFolder in folders)
            {
                // Subfolders are only listed with name. We can get a timestamp by sending a request for each folder, but that is probably not necessary?
                var name = xFolder.Attributes?["name"]?.Value;
                if (string.IsNullOrEmpty(name))
                    continue;

                yield return new FileEntry(name) { IsFolder = true };
            }

        var files = xRoot.SelectNodes("files/file[not(@deleted)]");
        if (files != null)
            foreach (System.Xml.XmlNode xFile in files)
            {
                var fe = ToFileEntry(xFile);
                if (fe != null)
                    yield return fe;
            }
    }

    /// <summary>
    /// Converter to convert the XML node to a file entry.
    /// </summary>
    /// <param name="xFile"></param>
    /// <returns></returns>
    private static IFileEntry? ToFileEntry(System.Xml.XmlNode? xFile)
    {
        if (xFile == null)
            return null;

        var name = xFile.Attributes?["name"]?.Value;
        if (string.IsNullOrWhiteSpace(name))
            return null;

        // Normal files have an "currentRevision", which represent the most recent successfully upload
        // (could also checked that currentRevision/state is "COMPLETED", but should not be necessary).
        // There might also be a newer "latestRevision" coming from an incomplete or corrupt upload,
        // but we ignore that here and use the information about the last valid version.
        var xRevision = xFile.SelectSingleNode("currentRevision");
        if (xRevision != null)
        {
            var xState = xRevision.SelectSingleNode("state");
            if (xState is { InnerText: "COMPLETED" }) // Think "currentRevision" always is a complete version, but just to be on the safe side..
            {
                var xSize = xRevision.SelectSingleNode("size");
                if (xSize == null || !long.TryParse(xSize.InnerText, out var size))
                    size = -1;

                var xModified = xRevision.SelectSingleNode("modified"); // There is created, modified and updated time stamps, but not last accessed.
                if (xModified == null || !DateTime.TryParseExact(xModified.InnerText, JFS_DATE_FORMAT, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var lastModified))
                    lastModified = new DateTime();
                return new FileEntry(name, size, lastModified, lastModified);
            }
        }
        return null;
    }

    /// <summary>
    /// Retrieves info for a single file (used to determine file size for chunking)
    /// </summary>
    /// <param name="remotename">The remote file name</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The file entry</returns>
    private async Task<IFileEntry?> Info(string remotename, CancellationToken cancelToken)
    {
        var doc = new System.Xml.XmlDocument();
        try
        {
            // Send request and load XML response.
            using var req = await CreateRequest(HttpMethod.Get, remotename, "", false, cancelToken).ConfigureAwait(false);

            using var response = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, m_timeouts.ListTimeout, cancelToken).ConfigureAwait(false);

            await using var rs = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
            await using var ts = rs.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
            doc.Load(ts);
        }
        catch (HttpRequestException wex)
        {
            if (wex.StatusCode == HttpStatusCode.NotFound)
                throw new FileMissingException(wex);
            throw;
        }

        // Handle XML response. Since we in the constructor demand a folder below the mount point we know the root
        // element must be a "folder", else it could also have been a "mountPoint" (which has a very similar structure).
        // We must check for "deleted" attribute, because files/folders which has it is deleted (attribute contains the timestamp of deletion)
        // so we treat them as non-existent here.
        var xFile = doc.DocumentElement;
        if (xFile?.Attributes["deleted"] != null)
            throw new FileMissingException($"{LC.L("The requested file does not exist")}: {remotename}");

        return ToFileEntry(xFile);
    }

    /// <inheritdoc/>
    public async Task PutAsync(string remotename, string filename, CancellationToken cancelToken)
    {
        await using var fs = File.OpenRead(filename);
        await PutAsync(remotename, fs, cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
    {
        await using var fs = File.Create(filename);
        await GetAsync(remotename, fs, cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string remotename, CancellationToken cancelToken)
    {
        using var req = await CreateRequest(HttpMethod.Post, remotename, "rm=true", false, cancelToken).ConfigureAwait(false); // rm=true means permanent delete, dl=true would be move to trash.
        using var response = await SendAsync(req, HttpCompletionOption.ResponseContentRead, m_timeouts.ListTimeout, cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public IList<ICommandLineArgument> SupportedCommands => [
        .. AuthIdOptionsHelper.GetOptions(TOKEN_URL),
        new CommandLineArgument(JFS_DEVICE_OPTION, CommandLineArgument.ArgumentType.String, Strings.Jottacloud.DescriptionDeviceShort, Strings.Jottacloud.DescriptionDeviceLong(JFS_MOUNT_POINT_OPTION)),
        new CommandLineArgument(JFS_MOUNT_POINT_OPTION, CommandLineArgument.ArgumentType.String, Strings.Jottacloud.DescriptionMountPointShort, Strings.Jottacloud.DescriptionMountPointLong(JFS_DEVICE_OPTION)),
        new CommandLineArgument(JFS_THREADS, CommandLineArgument.ArgumentType.Integer, Strings.Jottacloud.ThreadsShort, Strings.Jottacloud.ThreadsLong, JFS_DEFAULT_THREADS),
        new CommandLineArgument(JFS_CHUNKSIZE, CommandLineArgument.ArgumentType.Size, Strings.Jottacloud.ChunksizeShort, Strings.Jottacloud.ChunksizeLong, JFS_DEFAULT_CHUNKSIZE),
        new CommandLineArgument(JFS_LEGACY_UPLOAD, CommandLineArgument.ArgumentType.Boolean, Strings.Jottacloud.LegacyUploadShort, Strings.Jottacloud.LegacyUploadLong, "false"),
        .. TimeoutOptionsHelper.GetOptions(),
    ];

    /// <inheritdoc/>
    public string Description => Strings.Jottacloud.Description;

    /// <inheritdoc/>
    public bool SupportsStreaming => true;

    /// <inheritdoc/>
    public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
        => this.TestBackendAsync(alsoWrite, cancelToken);

    /// <inheritdoc/>
    public async Task CreateFolderAsync(CancellationToken cancelToken)
    {
        (var _, var urls) = await GetClient(cancelToken).ConfigureAwait(false);

        // When using custom (backup) device we must create the device first (if not already exists).
        if (!m_device_builtin)
        {
            using var request = await CreateRequest(urls.DeviceUrl, "type=WORKSTATION", HttpMethod.Post, cancelToken).ConfigureAwait(false); // Hard-coding device type. Must be one of "WORKSTATION", "LAPTOP", "IMAC", "MACBOOK", "IPAD", "ANDROID", "IPHONE" or "WINDOWS_PHONE".

            using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, m_timeouts.ListTimeout, cancelToken).ConfigureAwait(false);
        }
        // Create the folder path, and if using custom mount point it will be created as well in the same operation.
        {
            using var request = await CreateRequest(HttpMethod.Post, "", "mkDir=true", false, cancelToken).ConfigureAwait(false);
            using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, m_timeouts.ListTimeout, cancelToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        m_oauth?.Dispose();
        m_oauth = null;
        m_urls = null;
    }

    /// <summary>
    /// Creates the request configured with the OAuth token.
    /// </summary>
    /// <param name="url">url</param>
    /// <param name="queryparams">Querystring parameters</param>
    /// <param name="method">HttpMethod</param>
    /// <param name="cancelToken">Cancellation token</param>
    /// <returns></returns>
    private async Task<HttpRequestMessage> CreateRequest(string url, string queryparams, HttpMethod? method, CancellationToken cancelToken)
    {
        (var client, var urls) = await GetClient(cancelToken).ConfigureAwait(false);

        // Hold back while the account is rate limited, before the request gets its access token
        await GetRateLimitGate(urls).WaitForRetryAfterAsync(cancelToken).ConfigureAwait(false);

        return await client.CreateRequestAsync(url + (string.IsNullOrEmpty(queryparams) || queryparams.Trim().Length == 0 ? "" : "?" + queryparams),
             method == null ? HttpMethod.Get : method, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the request configured with the OAuth token.
    /// </summary>
    /// <param name="method">HttpMethod</param>
    /// <param name="remotename">remotefilename</param>
    /// <param name="queryparams">Query parameters</param>
    /// <param name="upload">If its an upload</param>
    /// <param name="cancelToken">Cancellation token</param>
    /// <returns></returns>
    private async Task<HttpRequestMessage> CreateRequest(HttpMethod method, string remotename, string queryparams, bool upload, CancellationToken cancelToken)
    {
        (var _, var urls) = await GetClient(cancelToken).ConfigureAwait(false);
        return await CreateRequest((upload ? urls.UploadUrl : urls.Url) + Utility.UrlEncoding.UrlEncode(remotename).Replace("+", "%20"), queryparams, method, cancelToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the gate that holds back requests to the account while it is rate limited.
    /// The gate is shared by all backend instances for the same account, so parallel
    /// transfers and the next operation also wait.
    /// </summary>
    /// <param name="urls">The URLs for the account</param>
    /// <returns>The gate</returns>
    private static RetryAfterHelper GetRateLimitGate(Urls urls)
        => RetryAfterHelper.CreateOrGetRetryAfterHelper(urls.AccountUrl);

    /// <summary>
    /// Sends a request, and closes the rate limit gate for the account if the server
    /// answers that too many requests are being sent
    /// </summary>
    /// <param name="req">The request to send</param>
    /// <param name="completionOption">When the call completes</param>
    /// <param name="timeout">The timeout for the call</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The response</returns>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption completionOption, TimeSpan timeout, CancellationToken cancelToken)
    {
        (var client, var urls) = await GetClient(cancelToken).ConfigureAwait(false);
        try
        {
            return await Utility.Utility.WithTimeout(timeout, cancelToken,
                innerCancellationToken => client.GetResponseAsync(req, completionOption, innerCancellationToken)).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is TooManyRequestException rateLimit)
        {
            // Jottacloud does not promise a Retry-After value, so wait a while if none is given
            var retryAfter = rateLimit.RetryAfter;
            if (retryAfter?.Delta == null && retryAfter?.Date == null)
                retryAfter = new RetryConditionHeaderValue(RATE_LIMIT_DELAY);

            GetRateLimitGate(urls).SetRetryAfter(retryAfter);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(new string[] {
        new Uri(JFS_ROOT).Host,
        new Uri(JFS_ROOT_UPLOAD).Host,
        new Uri(JFS_API_ROOT).Host
    });

    /// <inheritdoc/>
    public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
    {
        if (m_threads > 1)
        {
            await ParallelGetAsync(remotename, stream, cancelToken).ConfigureAwait(false);
            return;
        }

        // Downloading from Jottacloud: Will only succeed if the file has a completed revision,
        // and if there are multiple versions of the file we will only get the latest completed version,
        // ignoring any incomplete or corrupt versions.
        using var req = await CreateRequest(HttpMethod.Get, remotename, "mode=bin", false, cancelToken).ConfigureAwait(false);
        using var response = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, m_timeouts.ShortTimeout, cancelToken).ConfigureAwait(false);

        await using var s = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
        await using var t = s.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
        await Utility.Utility.CopyStreamAsync(t, stream, true, cancelToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the file in chunks (parallelized)
    /// </summary>
    private async Task ParallelGetAsync(string remotename, Stream stream, CancellationToken cancelToken)
    {
        // Get file info and validate
        var info = await Info(remotename, cancelToken).ConfigureAwait(false);
        if (info == null)
            throw new FileMissingException(remotename);

        var size = info.Size;
        if (size < 0)
            throw new InvalidOperationException($"Invalid file size for {remotename}");

        // Calculate chunks with bounds checking
        var chunks = new Queue<(long start, long end)>();
        long position = 0;
        while (position < size)
        {
            var length = Math.Min(m_chunksize, size - position);
            if (length <= 0)
                throw new InvalidOperationException($"Invalid chunk length calculated for {remotename}");
            chunks.Enqueue((position, position + length));
            position += length;
        }

        var tasks = new List<Task<(byte[] buffer, long start, Exception? error)>>();
        var completedChunks = new SortedDictionary<long, byte[]>();
        var semaphore = new SemaphoreSlim(m_threads, m_threads);
        long nextWritePosition = 0;

        while (chunks.Count > 0 || tasks.Count > 0 || completedChunks.Any())
        {
            cancelToken.ThrowIfCancellationRequested();

            // Start new tasks up to thread limit
            while (chunks.Count > 0 && tasks.Count < m_threads)
            {
                if (!await semaphore.WaitAsync(1000, cancelToken).ConfigureAwait(false))
                    continue;

                var chunk = chunks.Dequeue();
                var task = Task.Run(async () =>
                {
                    try
                    {
                        using var request = await CreateRequest(HttpMethod.Get, remotename, "mode=bin", false, cancelToken).ConfigureAwait(false);
                        request.Headers.Range = new RangeHeaderValue(chunk.start, chunk.end - 1);

                        using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, m_timeouts.ShortTimeout, cancelToken).ConfigureAwait(false);

                        // Verify Content-Range header
                        var contentRange = response.Content.Headers.ContentRange;
                        if (contentRange == null || contentRange.From != chunk.start || contentRange.To != chunk.end - 1)
                            throw new InvalidOperationException($"Invalid Content-Range response for chunk {chunk.start}-{chunk.end - 1}");

                        await using var responseStream = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
                        await using var timeoutStream = responseStream.ObserveReadTimeout(m_timeouts.ReadWriteTimeout, false, TimeoutMode.Call);
                        using var memoryStream = new MemoryStream();
                        await timeoutStream.CopyToAsync(memoryStream, cancelToken).ConfigureAwait(false);

                        var buffer = memoryStream.ToArray();
                        if (buffer.Length != chunk.end - chunk.start)
                            throw new InvalidOperationException($"Unexpected buffer size for chunk {chunk.start}-{chunk.end - 1}");

                        return (buffer, chunk.start, null);
                    }
                    catch (Exception ex)
                    {
                        return (Array.Empty<byte>(), chunk.start, (Exception?)ex);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancelToken);

                tasks.Add(task);
            }

            if (tasks.Count > 0)
            {
                var completedTask = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(completedTask);
                var (buffer, startPosition, error) = await completedTask.ConfigureAwait(false);

                if (error != null)
                    throw error;

                // Store completed chunk in sorted order
                completedChunks[startPosition] = buffer;
            }

            // Write chunks in sequential order to avoid hash missmatch on outer wrapper streamhasher.
            while (completedChunks.TryGetValue(nextWritePosition, out var buffer))
            {
                await stream.WriteAsync(buffer, 0, buffer.Length, cancelToken).ConfigureAwait(false);
                completedChunks.Remove(nextWritePosition);
                nextWritePosition += buffer.Length;
            }
        }

        // Verify final stream position
        if (stream.Position != size)
            throw new InvalidOperationException($"Stream position mismatch after download for {remotename}");

    }

    /// <inheritdoc/>
    public async Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
    {
        // Both ways of uploading need the MD5 hash of the content before it is sent
        (stream, var md5Hash, var tmp) = await Utility.Utility.CalculateThrottledStreamHash(stream, "MD5", cancelToken).ConfigureAwait(false);
        using var _ = tmp;

        if (m_legacyUpload)
            await LegacyPutAsync(remotename, stream, md5Hash, cancelToken).ConfigureAwait(false);
        else
            await AllocatePutAsync(remotename, stream, md5Hash, cancelToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a file the way the Jottacloud clients do: the upload is first allocated with the
    /// size and MD5 hash of the content, and the content is then sent to the URL the allocation
    /// returns. Content the server already has is not sent again, and an interrupted upload is
    /// resumed from where it stopped.
    /// </summary>
    /// <param name="remotename">The remote file name</param>
    /// <param name="stream">The content to upload</param>
    /// <param name="md5Hash">The MD5 hash of the content, as a hex string</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task AllocatePutAsync(string remotename, Stream stream, string md5Hash, CancellationToken cancelToken)
    {
        (var _, var urls) = await GetClient(cancelToken).ConfigureAwait(false);

        var fileSize = stream.Length;
        var md5 = md5Hash.ToLowerInvariant();
        var timestamp = DateTime.UtcNow.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        AllocateFileResponse allocation;
        while (true)
        {
            using (var req = await CreateRequest(JFS_ALLOCATE_URL, "", HttpMethod.Post, cancelToken).ConfigureAwait(false))
            {
                req.Content = new StringContent(JsonSerializer.Serialize(new AllocateFileRequest
                {
                    Bytes = fileSize,
                    Created = timestamp,
                    Modified = timestamp,
                    Md5 = md5,
                    Path = urls.AllocatePath + remotename
                }, JsonWebHelperHttpClient.JsonOptions), Encoding.UTF8, "application/json");

                using var response = await SendAsync(req, HttpCompletionOption.ResponseContentRead, m_timeouts.ShortTimeout, cancelToken).ConfigureAwait(false);
                allocation = await ReadJsonAsync<AllocateFileResponse>(response, cancelToken).ConfigureAwait(false);
            }

            // When another transfer hit the rate limit after this allocation, the upload would wait for it,
            // which can take hours. Allocate again after the wait instead of sending to an allocation that may have expired.
            if (allocation.State == "COMPLETED" || !GetRateLimitGate(urls).IsHoldingBack)
                break;
        }

        // The server already has this content at this path, so there is nothing to send
        if (allocation.State == "COMPLETED")
            return;

        if (string.IsNullOrWhiteSpace(allocation.UploadUrl))
            throw new HttpRequestException(HttpRequestError.InvalidResponse, Strings.Jottacloud.FileUploadError);

        var resumePos = allocation.ResumePos;
        if (resumePos < 0 || resumePos > fileSize)
            throw new HttpRequestException(HttpRequestError.InvalidResponse, Strings.Jottacloud.FileUploadError);

        // Skip the part the server already has from an earlier, interrupted upload
        if (resumePos > 0)
            await SkipAsync(stream, resumePos, cancelToken).ConfigureAwait(false);

        using var uploadReq = await CreateRequest(allocation.UploadUrl, "", HttpMethod.Post, cancelToken).ConfigureAwait(false);
        if (resumePos > 0)
            uploadReq.Headers.Range = new RangeHeaderValue(resumePos, fileSize - 1);

        // The upload timeout guards the request, as the server may stop taking the content, so the request itself has no timeout
        HttpResponseMessage? sent = null;
        await Utility.Utility.WithUploadTimeout(stream, m_timeouts.ReadWriteTimeout, m_timeouts.UploadCompletionTimeout, cancelToken, async (timeoutStream, ct) =>
        {
            uploadReq.Content = new StreamContent(timeoutStream);
            uploadReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            uploadReq.Content.Headers.ContentLength = fileSize - resumePos;
            sent = await SendAsync(uploadReq, HttpCompletionOption.ResponseContentRead, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        using var uploadResponse = sent!;
        var result = await ReadJsonAsync<UploadResponse>(uploadResponse, cancelToken).ConfigureAwait(false);

        // The server reports what it stored; anything other than our content is a failed upload
        if ((result.Bytes > 0 && result.Bytes != fileSize) || (!string.IsNullOrWhiteSpace(result.Md5) && !string.Equals(result.Md5, md5, StringComparison.OrdinalIgnoreCase)))
            throw new HttpRequestException(HttpRequestError.InvalidResponse, Strings.Jottacloud.FileUploadError, null, uploadResponse.StatusCode);
    }

    /// <summary>
    /// Reads past the start of a stream
    /// </summary>
    /// <param name="stream">The stream</param>
    /// <param name="count">The number of bytes to skip</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private static async Task SkipAsync(Stream stream, long count, CancellationToken cancelToken)
    {
        if (stream.CanSeek)
        {
            stream.Position += count;
            return;
        }

        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancelToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException();
            count -= read;
        }
    }

    /// <summary>
    /// Reads a JSON response from the newer API
    /// </summary>
    /// <typeparam name="T">The type of the response</typeparam>
    /// <param name="response">The response</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The parsed response</returns>
    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancelToken)
        where T : class
    {
        var body = await response.Content.ReadAsStringAsync(cancelToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonWebHelperHttpClient.JsonOptions)
                ?? throw new HttpRequestException(HttpRequestError.InvalidResponse, Strings.Jottacloud.FileUploadError, null, response.StatusCode);
        }
        catch (JsonException jex)
        {
            throw new HttpRequestException(HttpRequestError.InvalidResponse, Strings.Jottacloud.FileUploadError, jex, response.StatusCode);
        }
    }

    /// <summary>
    /// The request that allocates an upload
    /// </summary>
    private sealed class AllocateFileRequest
    {
        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }
        [JsonPropertyName("created")]
        public string? Created { get; set; }
        [JsonPropertyName("md5")]
        public string? Md5 { get; set; }
        [JsonPropertyName("modified")]
        public string? Modified { get; set; }
        [JsonPropertyName("path")]
        public string? Path { get; set; }
    }

    /// <summary>
    /// The answer to an allocation, which says where to send the content and how much the server already has
    /// </summary>
    private sealed class AllocateFileResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("path")]
        public string? Path { get; set; }
        [JsonPropertyName("state")]
        public string? State { get; set; }
        [JsonPropertyName("upload_id")]
        public string? UploadId { get; set; }
        [JsonPropertyName("upload_url")]
        public string? UploadUrl { get; set; }
        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }
        [JsonPropertyName("resume_pos")]
        public long ResumePos { get; set; }
    }

    /// <summary>
    /// The answer to an upload, with what the server stored
    /// </summary>
    private sealed class UploadResponse
    {
        [JsonPropertyName("path")]
        public string? Path { get; set; }
        [JsonPropertyName("content_id")]
        public string? ContentId { get; set; }
        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }
        [JsonPropertyName("md5")]
        public string? Md5 { get; set; }
        [JsonPropertyName("modified")]
        public long Modified { get; set; }
    }

    /// <summary>
    /// Uploads a file with a single request to the legacy upload host
    /// </summary>
    /// <param name="remotename">The remote file name</param>
    /// <param name="stream">The content to upload</param>
    /// <param name="md5Hash">The MD5 hash of the content, as a hex string</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task LegacyPutAsync(string remotename, Stream stream, string md5Hash, CancellationToken cancelToken)
    {
        //   Some challenges with uploading to Jottacloud:
        // - Jottacloud supports use of a custom header where we can tell the server the MD5 hash of the file
        //   we are uploading, and then it will verify the content of our request against it. But the HTTP
        //   status code we get back indicates success even if there is a mismatch, so we must dig into the
        //   XML response to see if we were able to correctly upload the new content or not. Another issue 
        //   is that if the stream is not seek-able we have a challenge pre-calculating MD5 hash on it before
        //   writing it out on the HTTP request stream. And even if the stream is seek-able it may be throttled.
        //   One way to avoid using the throttled stream for calculating the MD5 is to try to get the
        //   underlying stream from the "m_basestream" field, with fall-back to a temporary file.
        // - We can instead chose to upload the data without setting the MD5 hash header. The server will
        //   calculate the MD5 on its side and return it in the response back to use. We can then compare it
        //   with the MD5 hash of the stream (using a MD5CalculatingStream), and if there is a mismatch we can
        //   request the server to remove the file again and throw an exception. But there is a requirement that
        //   we specify the file size in a custom header. And if the stream is not seek-able we are not able
        //   to use stream.Length, so we are back at square one.

        // Create request, with query parameter, and a few custom headers.
        // NB: If we wanted to we could send the same POST request as below but without the file contents
        // and with "cphash=[md5Hash]" as the only query parameter. Then we will get an HTTP 200 (OK) response
        // if an identical file already exists, and we can skip uploading the new file. We will get
        // HTTP 404 (Not Found) if file does not exists or it exists with a different hash, in which
        // case we must send a new request to upload the new content.
        var fileSize = stream.Length;
        using var req = await CreateRequest(HttpMethod.Post, remotename, "umode=nomultipart", true, cancelToken).ConfigureAwait(false);

        req.Headers.Add("JMd5", md5Hash); // Not required, but it will make the server verify the content and mark the file as corrupt if there is a mismatch.
        req.Headers.Add("JSize", fileSize.ToString()); // Required, and used to mark file as incomplete if we upload something  be the total size of the original file!

        // The upload timeout guards the request, as the server may stop taking the content, so the request itself has no timeout
        HttpResponseMessage? uploadResponse = null;
        await Utility.Utility.WithUploadTimeout(stream, this.m_timeouts.ReadWriteTimeout, this.m_timeouts.UploadCompletionTimeout, cancelToken, async (timeoutStream, ct) =>
        {
            req.Content = new StreamContent(timeoutStream);

            req.Content.Headers.Add("Content-Type", "application/octet-stream");
            req.Content.Headers.Add("Content-Length", fileSize.ToString());

            uploadResponse = await SendAsync(req, HttpCompletionOption.ResponseContentRead, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        using var response = uploadResponse!;

        if (response.StatusCode != HttpStatusCode.Created)
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, Strings.Jottacloud.FileUploadError, null, response.StatusCode);

        // Request seems to be successful, but we must verify the response XML content to be sure that the file
        // was correctly uploaded: The server will verify the JSize header and mark the file as incomplete if
        // there was mismatch, and it will verify the JMd5 header and mark the file as corrupt if there was a hash
        // mismatch. The returned XML contains a file element, and if upload was error free it contains a single
        // child element "currentRevision", which has a "state" child element with the string "COMPLETED".
        // If there was a problem we should have a "latestRevision" child element, and this will have state with
        // value "INCOMPLETE" or "CORRUPT". If the file was new or had no previous complete versions the latestRevision
        // will be the only child, but if not there may also be a "currentRevision" representing the previous
        // complete version - and then we need to detect the case where our upload failed but there was an existing
        // complete version!
        await using var rs = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
        var doc = new System.Xml.XmlDocument();
        try { doc.Load(rs); }
        catch (System.Xml.XmlException xex)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, Strings.Jottacloud.FileUploadError, xex, response.StatusCode);
        }
        bool uploadCompletedSuccessfully = false;
        var xFile = doc["file"];
        if (xFile != null)
        {
            var xRevState = xFile.SelectSingleNode("latestRevision");
            if (xRevState == null)
            {
                xRevState = xFile.SelectSingleNode("currentRevision/state");
                if (xRevState != null)
                    uploadCompletedSuccessfully = xRevState.InnerText == "COMPLETED"; // Success: There is no "latestRevision", only a "currentRevision" (and it specifies the file is complete, but I think it always will).
            }
        }
        if (!uploadCompletedSuccessfully) // Report error (and we just let the incomplete/corrupt file revision stay on the server..)
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, Strings.Jottacloud.FileUploadError, null, response.StatusCode);
    }

    public async Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
    {
        // The destination must be the full JFS path, including the username, device and mount point
        (var client, var _) = await GetClient(cancellationToken).ConfigureAwait(false);
        var destPath = "/" + client.Username + "/" + m_device + "/" + m_mountPoint + "/" + m_path + newname;
        using var req = await CreateRequest(HttpMethod.Post, oldname, "mv=" + Utility.UrlEncoding.UrlEncode(destPath), false, cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(req, HttpCompletionOption.ResponseContentRead, m_timeouts.ShortTimeout, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.Created && response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, Strings.Jottacloud.FileUploadError, null, response.StatusCode);
    }
}