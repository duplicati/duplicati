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
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using Duplicati.Library.Utility;
using System.Text.Json;
using Duplicati.StreamUtil;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend.Duplicati;

public class DuplicatiBackend : IBackend, IStreamingBackend, IQuotaEnabledBackend, IRenameEnabledBackend, ILockingBackend, IConditionalCapabilityBackend
{
    /// <summary>
    /// The authentication API key option name
    /// </summary>
    public const string AUTH_API_KEY_OPTION = "duplicati-auth-apikey";
    /// <summary>
    /// The authentication API id option name
    /// </summary>
    public const string AUTH_API_ID_OPTION = "duplicati-auth-apiid";
    /// <summary>
    /// The backup ID option name
    /// </summary>
    public const string BACKUP_ID_OPTION = "duplicati-backup-id";
    /// <summary>
    /// The endpoint option name
    /// </summary>
    public const string ENDPOINT_OPTION = "duplicati-endpoint";
    /// <summary>
    /// The authentication timeout option name
    /// </summary>
    public const string AUTH_TIMEOUT_OPTION = "duplicati-auth-timeout";

    /// <summary>
    /// The default authentication timeout
    /// </summary>
    public const string DEFAULT_AUTH_TIMEOUT = "120s";

    /// <summary>
    /// The protocol key for this backend
    /// </summary>
    public const string PROTOCOL = "duplicati";

    /// <summary>
    /// The default endpoint URL
    /// </summary>
    private const string DEFAULT_ENDPOINT = "https://storage.duplicati.com";

    /// <summary>
    /// The reason code reported by the server when uploads are disabled because the quota is exceeded
    /// </summary>
    internal const string UPLOADS_DISABLED_QUOTA_EXCEEDED = "quota-exceeded";
    /// <summary>
    /// The reason code reported by the server when uploads are disabled because the API key is read-only
    /// </summary>
    internal const string UPLOADS_DISABLED_READ_ONLY = "read-only";
    /// <summary>
    /// The help id used when an operation fails because the account is disabled
    /// </summary>
    internal const string HELP_ID_ACCOUNT_DISABLED = "DuplicatiStorageAccountDisabled";
    /// <summary>
    /// The help id used when an upload fails because uploads are disabled
    /// </summary>
    internal const string HELP_ID_UPLOADS_DISABLED = "DuplicatiStorageUploadsDisabled";
    /// <summary>
    /// The help id used when an operation that changes data fails because the API key is read-only
    /// </summary>
    internal const string HELP_ID_READ_ONLY_KEY = "DuplicatiStorageReadOnlyKey";
    /// <summary>
    /// The help id used when a lock operation fails because object locking is not enabled for the account
    /// </summary>
    internal const string HELP_ID_OBJECT_LOCK_NOT_ENABLED = "DuplicatiStorageObjectLockNotEnabled";
    /// <summary>
    /// The help id used when a point in time is set but the account cannot serve one: it uses gateway
    /// mode, which keeps no object versions, or its bucket has no object locking and versioning
    /// </summary>
    internal const string HELP_ID_POINT_IN_TIME_NOT_AVAILABLE = "DuplicatiStoragePointInTimeNotAvailable";
    /// <summary>
    /// The help id used when the server names a storage backend this version cannot connect with
    /// </summary>
    internal const string HELP_ID_UNSUPPORTED_BACKEND = "DuplicatiStorageUnsupportedBackend";
    /// <summary>
    /// The mode reported by the server when the client connects to the storage provider itself
    /// </summary>
    private const string MODE_DIRECT = "direct";
    /// <summary>
    /// The mode reported by the server when all data goes through the server
    /// </summary>
    private const string MODE_GATEWAY = "gateway";
    /// <summary>
    /// The scheme of the S3 backend, used when the server sends S3 credentials instead of a connection string
    /// </summary>
    private const string S3_SCHEME = "s3";
    /// <summary>
    /// How long before the credentials expire they are renewed
    /// </summary>
    private static readonly TimeSpan CREDENTIALS_RENEWAL_MARGIN = TimeSpan.FromMinutes(5);
    /// <summary>
    /// How long credentials are used when the server does not say when they expire
    /// </summary>
    private static readonly TimeSpan DEFAULT_CREDENTIALS_LIFETIME = TimeSpan.FromMinutes(15);
    /// <summary>
    /// The S3 option that selects the retention mode for object locks
    /// </summary>
    private const string S3_LOCK_MODE_OPTION = "s3-lock-mode";
    /// <summary>
    /// The maximum number of characters of a server error message to report
    /// </summary>
    internal const int MAX_ERROR_MESSAGE_LENGTH = 1024;
    /// <summary>
    /// The default minimum time between refreshing the account state after a failed upload
    /// </summary>
    private static readonly TimeSpan DEFAULT_ACCOUNT_STATE_REFRESH_INTERVAL = TimeSpan.FromMinutes(1);
    /// <summary>
    /// The maximum time to wait when refreshing the account state after a failed upload
    /// </summary>
    private static readonly TimeSpan ACCOUNT_STATE_REFRESH_TIMEOUT = TimeSpan.FromSeconds(30);
    /// <summary>
    /// The options used to read JSON responses from the server
    /// </summary>
    private static readonly JsonSerializerOptions JSON_OPTIONS = new() { PropertyNameCaseInsensitive = true };

    /// <inheritdoc />
    public string DisplayName => Strings.DuplicatiBackend.DisplayName;
    /// <inheritdoc />
    public string ProtocolKey => PROTOCOL;
    /// <inheritdoc />
    public bool SupportsStreaming => true;
    /// <inheritdoc />
    public string Description => Strings.DuplicatiBackend.Description;

    /// <summary>
    /// The authentication settings
    /// </summary>
    private readonly AuthOptionsHelper.AuthOptions _auth;
    /// <summary>
    /// The timeout settings
    /// </summary>
    private readonly TimeoutOptionsHelper.Timeouts _timeouts;
    /// <summary>
    /// The backup id
    /// </summary>
    private readonly string _backup_id;
    /// <summary>
    /// The authentication timeout
    /// </summary>
    private readonly TimeSpan _authTimeout;
    /// <summary>
    /// The UTC point in time to read the destination at, or <c>null</c> to read the current state
    /// </summary>
    private readonly DateTime? _pointInTime;

    /// <summary>
    /// The HttpClient used for requests
    /// </summary>
    private readonly HttpClient _client;

    /// <summary>
    /// The mode to use for the backend
    /// </summary>
    private string _mode = "unknown";
    /// <summary>
    /// The backend used for direct mode: the one the server's connection string names
    /// </summary>
    private IStreamingBackend? _directBackend;
    /// <summary>
    /// The connection string the direct mode backend was created from; it carries credentials
    /// </summary>
    private string? _directConnectionString;
    /// <summary>
    /// The credential expiration time for direct mode
    /// </summary>
    private DateTime _credentialsExpiry = DateTime.MinValue;
    /// <summary>
    /// Whether the server reports object locking as enabled for the account;
    /// <c>null</c> when the server did not say, which older servers do not
    /// </summary>
    private bool? _objectLockEnabled;
    /// <summary>
    /// The options the direct mode backend was created with on top of its connection string, or <c>null</c> in gateway mode; used for testing
    /// </summary>
    internal IReadOnlyDictionary<string, string?>? DirectModeOptions { get; private set; }
    /// <summary>
    /// The backend used in direct mode, or <c>null</c> in gateway mode; used for testing
    /// </summary>
    internal IBackend? DirectModeBackend => _directBackend;
    /// <summary>
    /// The lock used to protect the credentials
    /// </summary>
    private readonly SemaphoreSlim _credentialsLock = new(1, 1);
    /// <summary>
    /// The account state last reported by the server when authenticating
    /// </summary>
    private volatile AccountState _accountState = AccountState.Unknown;
    /// <summary>
    /// The minimum time between refreshing the account state after a failed upload,
    /// so repeated failures do not each ask the server again
    /// </summary>
    internal TimeSpan AccountStateRefreshInterval { get; set; } = DEFAULT_ACCOUNT_STATE_REFRESH_INTERVAL;

    /// <summary>
    /// Constructor used for dynamic loading
    /// </summary>
    public DuplicatiBackend()
    {
        // Parameterless constructor for dynamic loading
        _auth = null!;
        _timeouts = null!;
        _backup_id = null!;
        _client = null!;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicatiBackend"/> class.
    /// </summary>
    /// <param name="url">The backend URL</param>
    /// <param name="options">The backend options</param>
    public DuplicatiBackend(string url, Dictionary<string, string?> options)
        : this(url, options, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicatiBackend"/> class.
    /// </summary>
    /// <param name="url">The backend URL</param>
    /// <param name="options">The backend options</param>
    /// <param name="messageHandler">The message handler to send requests through, or <c>null</c> to use the default; used for testing</param>
    internal DuplicatiBackend(string url, Dictionary<string, string?> options, HttpMessageHandler? messageHandler)
    {
        var uri = new Utility.RelaxedUri(url);

        // Keep the credentials from the supplied url: uri is replaced with the
        // endpoint below, which does not carry them.
        var urlUsername = uri.Username;
        var urlPassword = uri.Password;

        if (string.IsNullOrWhiteSpace(uri.HostAndPath))
            uri = new Utility.RelaxedUri(DEFAULT_ENDPOINT);
        else
            uri = uri.SetScheme("https").SetQuery(null);

        var endpoint = options.GetValueOrDefault(ENDPOINT_OPTION);
        if (!string.IsNullOrWhiteSpace(endpoint))
            uri = new Utility.RelaxedUri(endpoint);

        _client = new HttpClient(messageHandler ?? new HttpClientHandler())
        {
            BaseAddress = new System.Uri(uri.ToString()),
            // Each request has its own timeout, and an upload can take longer than the default of 100 seconds
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders =
            {
                Accept = { new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json") },
            }
        };

        _backup_id = options.GetValueOrDefault(BACKUP_ID_OPTION) ?? string.Empty;
        if (string.IsNullOrEmpty(_backup_id))
            throw new ArgumentException(Strings.DuplicatiBackend.ErrorMissingBackupId, BACKUP_ID_OPTION);
        _auth = AuthOptionsHelper.ParseWithAlias(options, urlUsername, urlPassword, AUTH_API_ID_OPTION, AUTH_API_KEY_OPTION)
            .RequireCredentials();

        _authTimeout = Utility.Utility.ParseTimespanOption(options, AUTH_TIMEOUT_OPTION, DEFAULT_AUTH_TIMEOUT);

        // Honor the global "machine-id" option, falling back to the AutoUpdater machine id
        var machineId = options.GetValueOrDefault("machine-id");
        if (string.IsNullOrWhiteSpace(machineId))
            machineId = AutoUpdater.DataFolderManager.GetMachineID();

        _client.DefaultRequestHeaders.Add("X-Api-Key", _auth.Password);
        _client.DefaultRequestHeaders.Add("X-Organization-Id", _auth.Username);
        _client.DefaultRequestHeaders.Add("X-Machine-Id", System.Uri.EscapeDataString(machineId));
        _client.DefaultRequestHeaders.Add("X-Backup-Id", System.Uri.EscapeDataString(_backup_id));

        _timeouts = TimeoutOptionsHelper.Parse(options);
        _pointInTime = PointInTimeOptionsHelper.Parse(options);
    }

    /// <summary>
    /// Throws if the destination is read-only because a point in time is set
    /// </summary>
    private void EnsureWritable()
    {
        if (_pointInTime.HasValue)
            throw PointInTimeOptionsHelper.CreateReadOnlyException();
    }

    /// <summary>
    /// Merges the provided arguments into the URL
    /// </summary>
    /// <param name="url">The base URL</param>
    /// <param name="apiId">The API ID</param>
    /// <param name="apiKey">The API key</param>
    /// <param name="endpoint">The endpoint</param>
    /// <returns>The merged URL</returns>
    public static string MergeArgsIntoUrl(string url, string? apiId, string? apiKey, string? endpoint)
    {
        var uri = new Utility.RelaxedUri(url);
        var opts = new Dictionary<string, string?>
        {
            [AUTH_API_ID_OPTION] = apiId,
            [AUTH_API_KEY_OPTION] = apiKey,
        };

        var qp = uri.GetEncodedQueryParameters();
        foreach (var kvp in opts)
            if (!string.IsNullOrWhiteSpace(kvp.Value) && string.IsNullOrWhiteSpace(qp.Get(kvp.Key)))
                qp[kvp.Key] = Utility.UrlEncoding.UrlEncode(kvp.Value);

        var query = Utility.UrlEncoding.BuildUriQuery(qp, true);

        if (string.IsNullOrWhiteSpace(uri.HostAndPath) && !string.IsNullOrWhiteSpace(endpoint))
            uri = new Utility.RelaxedUri(endpoint).SetScheme(uri.Scheme).SetQuery(null);

        return uri.SetQuery(query).ToString();
    }

    /// <summary>
    /// Lists the backup folders on the destination
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The list of backup folders</returns>
    public async IAsyncEnumerable<string> ListBackupFolders([EnumeratorCancellation] CancellationToken cancelToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/listbackups");
        using var response = await Utility.Utility.WithTimeout(_timeouts.ListTimeout, cancelToken,
            ct => _client.SendAsync(request, ct))
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);

        var entries = await response.Content.ReadFromJsonAsync<List<string>>(cancellationToken: cancelToken).ConfigureAwait(false) ?? [];

        foreach (var entry in entries)
        {
            if (cancelToken.IsCancellationRequested)
                yield break;
            yield return entry;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
    }

    /// <summary>
    /// Ensures that we have valid credentials for direct access to the storage provider
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    internal async Task EnsureCredentialsAsync(CancellationToken cancelToken)
    {
        if (_mode == MODE_GATEWAY)
            return;

        if (HasValidDirectCredentials())
            return;

        await _credentialsLock.WaitAsync(cancelToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            if (HasValidDirectCredentials())
                return;

            var creds = await FetchCredentialsAsync(_authTimeout, cancelToken).ConfigureAwait(false);
            _objectLockEnabled = creds?.ObjectLockEnabled;

            if (creds?.Mode == MODE_DIRECT && !string.IsNullOrWhiteSpace(creds.ConnectionString))
            {
                // The server decides which backend holds the data and sends the complete
                // connection string for it, so any backend can be used without knowing it here
                var scheme = new Utility.RelaxedUri(creds.ConnectionString).Scheme;
                if (string.Equals(scheme, PROTOCOL, StringComparison.OrdinalIgnoreCase))
                    throw new UserInformationException(Strings.DuplicatiBackend.ErrorUnsupportedBackend(scheme), HELP_ID_UNSUPPORTED_BACKEND);

                // The point in time is only passed on when the server says the storage keeps
                // older versions, which it reports as object locking
                if (_pointInTime.HasValue && creds.ObjectLockEnabled != true)
                    throw new UserInformationException(Strings.DuplicatiBackend.ErrorPointInTimeNotAvailable, HELP_ID_POINT_IN_TIME_NOT_AVAILABLE);

                _mode = MODE_DIRECT;
                // The credentials in the connection string can stop working at this time,
                // so the time the server reports is used as it is
                _credentialsExpiry = creds.RotateAfter.HasValue
                    ? DateTime.UnixEpoch.AddSeconds(creds.RotateAfter.Value)
                    : DateTime.UtcNow.Add(DEFAULT_CREDENTIALS_LIFETIME);

                if (_directBackend == null || _directConnectionString != creds.ConnectionString)
                {
                    var options = new Dictionary<string, string?>();
                    PointInTimeOptionsHelper.ApplyTo(_pointInTime, options);
                    _timeouts.ApplyTo(options, overwrite: true);

                    var directBackend = CreateDirectBackend(creds.ConnectionString, scheme, options);

                    // A backend that does not know the option would ignore it and serve the
                    // current state, so one that cannot read older versions is refused
                    if (_pointInTime.HasValue && !directBackend.SupportedCommands.Any(x => x.Name == PointInTimeOptionsHelper.PointInTimeOption))
                    {
                        directBackend.Dispose();
                        throw new UserInformationException(Strings.DuplicatiBackend.ErrorPointInTimeNotAvailable, HELP_ID_POINT_IN_TIME_NOT_AVAILABLE);
                    }

                    SetDirectBackend(directBackend, creds.ConnectionString, options);
                }
            }
            else if (creds != null &&
                creds.Mode == MODE_DIRECT &&
                !string.IsNullOrEmpty(creds.Endpoint) &&
                !string.IsNullOrEmpty(creds.AccessKeyId) &&
                !string.IsNullOrEmpty(creds.SecretKey) &&
                !string.IsNullOrEmpty(creds.Bucket))
            {
                // A server that sends S3 credentials instead of a connection string

                // Older versions only exist on a bucket with object locking, which implies versioning,
                // so without it there is no earlier state to read
                if (_pointInTime.HasValue && creds.ObjectLockEnabled != true)
                    throw new UserInformationException(Strings.DuplicatiBackend.ErrorPointInTimeNotAvailable, HELP_ID_POINT_IN_TIME_NOT_AVAILABLE);

                _mode = MODE_DIRECT;
                _credentialsExpiry = DateTime.UnixEpoch.AddSeconds(creds.RotateAfter ?? 0);
                // In case the server doesn't provide a rotate-after value, we set a buffer
                if (_credentialsExpiry - DateTime.UtcNow < DEFAULT_CREDENTIALS_LIFETIME)
                    _credentialsExpiry = DateTime.UtcNow.Add(DEFAULT_CREDENTIALS_LIFETIME);

                // Build S3 URL: s3://bucket
                var s3Url = $"{S3_SCHEME}://{creds.Bucket}";
                if (!string.IsNullOrWhiteSpace(creds.Prefix))
                    s3Url += (creds.Prefix.StartsWith('/') ? "" : "/") + creds.Prefix;

                // Configure S3 options
                var s3Options = new Dictionary<string, string?>
                {
                    ["aws-access-key-id"] = creds.AccessKeyId,
                    ["aws-secret-access-key"] = creds.SecretKey,
                    ["s3-server-name"] = creds.Endpoint,
                    ["s3-ext-forcepathstyle"] = "true",
                };

                // The server owns the bucket, so it decides the retention mode for object locks
                if (!string.IsNullOrWhiteSpace(creds.LockMode))
                    s3Options[S3_LOCK_MODE_OPTION] = creds.LockMode;

                // The S3 backend resolves the object versions for the point in time, which is
                // forwarded as an absolute instant so it stays fixed across credential rotations
                PointInTimeOptionsHelper.ApplyTo(_pointInTime, s3Options);

                // Plug in timeout options
                _timeouts.ApplyTo(s3Options, overwrite: true);

                SetDirectBackend(new S3(s3Url, s3Options), null, s3Options);
            }
            else
            {
                // The gateway keeps one immutable copy of each locked file and no versions,
                // so there is no earlier state to read; refuse rather than serve the current state
                if (_pointInTime.HasValue)
                    throw new UserInformationException(Strings.DuplicatiBackend.ErrorPointInTimeNotAvailable, HELP_ID_POINT_IN_TIME_NOT_AVAILABLE);

                _mode = MODE_GATEWAY;
                SetDirectBackend(null, null, null);
            }
        }
        finally
        {
            _credentialsLock.Release();
        }
    }

    /// <summary>
    /// Gets a value indicating whether an optional backend interface is supported by the
    /// storage in use. In direct mode renaming and object locking are done by the backend
    /// the server names, so they are only supported when that backend supports them. The
    /// storage server itself does both in gateway mode, and always answers for the quota.
    /// </summary>
    /// <remarks>
    /// Which backend is used is only known once the server has been asked, so the first
    /// check for renaming or locking requests the credentials.
    /// </remarks>
    /// <typeparam name="T">The optional backend interface</typeparam>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns><c>true</c> if calls through the interface are supported</returns>
    public async Task<bool> HasCapabilityAsync<T>(CancellationToken cancellationToken) where T : class, IBackend
    {
        if (this is not T)
            return false;
        if (typeof(T) != typeof(IRenameEnabledBackend) && typeof(T) != typeof(ILockingBackend))
            return true;

        // The instance created for dynamic loading has no server to ask
        if (_client == null)
            return true;

        await EnsureCredentialsAsync(cancellationToken).ConfigureAwait(false);
        var directBackend = _directBackend;
        return directBackend == null || await directBackend.SupportsAsync<T>(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks if direct mode is set up with credentials that are not about to expire
    /// </summary>
    /// <returns><c>true</c> if the credentials can be used; <c>false</c> if they must be requested</returns>
    private bool HasValidDirectCredentials()
        => _mode == MODE_DIRECT && _directBackend != null && DateTime.UtcNow < _credentialsExpiry.Subtract(CREDENTIALS_RENEWAL_MARGIN);

    /// <summary>
    /// Creates the backend the server's connection string names
    /// </summary>
    /// <param name="connectionString">The connection string</param>
    /// <param name="scheme">The scheme of the connection string</param>
    /// <param name="options">The options to add to those in the connection string</param>
    /// <returns>The backend</returns>
    private static IStreamingBackend CreateDirectBackend(string connectionString, string scheme, Dictionary<string, string?> options)
    {
        var backend = BackendFactory.Create(connectionString, options);
        if (backend is IStreamingBackend streamingBackend)
            return streamingBackend;

        // A backend this version does not have must not fall back to gateway mode,
        // which would send the data somewhere else than the server intends
        backend?.Dispose();
        throw new UserInformationException(Strings.DuplicatiBackend.ErrorUnsupportedBackend(scheme), HELP_ID_UNSUPPORTED_BACKEND);
    }

    /// <summary>
    /// Replaces the direct mode backend, disposing the previous one
    /// </summary>
    /// <param name="backend">The new backend, or <c>null</c> for gateway mode</param>
    /// <param name="connectionString">The connection string the backend was created from, or <c>null</c> if it was not created from one</param>
    /// <param name="options">The options the backend was created with, or <c>null</c> for gateway mode</param>
    private void SetDirectBackend(IStreamingBackend? backend, string? connectionString, Dictionary<string, string?>? options)
    {
        _directBackend?.Dispose();
        _directBackend = backend;
        _directConnectionString = connectionString;
        DirectModeOptions = options;
    }

    /// <summary>
    /// Requests the credentials from the server, and records the account state it reports.
    /// </summary>
    /// <remarks>
    /// The server refuses credentials for a disabled account with a 403 that carries the same
    /// response shape as a successful request, so the state is read from both.
    /// </remarks>
    /// <param name="timeout">The timeout for the request</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The credentials response, or <c>null</c> if the server returned no content</returns>
    private async Task<CredentialsResponse?> FetchCredentialsAsync(TimeSpan timeout, CancellationToken cancelToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/credentials");
        using var response = await Utility.Utility.WithTimeout(timeout, cancelToken, ct =>
            _client.SendAsync(request, ct)
        ).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            var creds = await response.Content.ReadFromJsonAsync<CredentialsResponse>(JSON_OPTIONS, cancellationToken: cancelToken).ConfigureAwait(false);
            _accountState = AccountState.From(creds);
            return creds;
        }

        var body = await ReadErrorBodyAsync(response, cancelToken).ConfigureAwait(false);
        var refused = TryParseCredentialsResponse(body);
        if (refused?.AccountDisabled == true)
        {
            var state = AccountState.From(refused);
            _accountState = state;
            throw new UserInformationException(
                Strings.DuplicatiBackend.ErrorAccountDisabled(state.AccountDisabledDescription),
                HELP_ID_ACCOUNT_DISABLED,
                CreateHttpException(response, state.AccountDisabledDescription));
        }

        throw CreateHttpException(response, ExtractErrorMessage(response, body));
    }

    /// <summary>
    /// Attempts to read a credentials response from the body of a failed request
    /// </summary>
    /// <param name="body">The response body</param>
    /// <returns>The parsed response, or <c>null</c> if the body is not a credentials response</returns>
    private static CredentialsResponse? TryParseCredentialsResponse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
            return null;

        try
        {
            return JsonSerializer.Deserialize<CredentialsResponse>(body, JSON_OPTIONS);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ensures that the response was successful, and otherwise reports the error message from the server.
    /// </summary>
    /// <param name="response">The response to check</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <param name="notFoundIsMissingFile">Whether a 404 response means that the requested file does not exist</param>
    /// <returns>An awaitable task</returns>
    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancelToken, bool notFoundIsMissingFile = false)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await ReadErrorBodyAsync(response, cancelToken).ConfigureAwait(false);
        var ex = CreateHttpException(response, ExtractErrorMessage(response, body));
        if (notFoundIsMissingFile && response.StatusCode == HttpStatusCode.NotFound)
            throw new FileMissingException(ex);

        throw ex;
    }

    /// <summary>
    /// Creates the exception for a failed request, keeping the status code available to callers
    /// </summary>
    /// <param name="response">The failed response</param>
    /// <param name="message">The error message from the server, if any</param>
    /// <returns>The exception to throw</returns>
    private static HttpRequestException CreateHttpException(HttpResponseMessage response, string? message)
    {
        var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? response.StatusCode.ToString() : response.ReasonPhrase;
        return new HttpRequestException(
            string.IsNullOrWhiteSpace(message)
                ? Strings.DuplicatiBackend.ErrorServerResponseWithoutMessage((int)response.StatusCode, reason)
                : Strings.DuplicatiBackend.ErrorServerResponse((int)response.StatusCode, reason, message),
            null,
            response.StatusCode);
    }

    /// <summary>
    /// Reads the body of a failed response
    /// </summary>
    /// <param name="response">The failed response</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The body, or <c>null</c> if it could not be read</returns>
    private static async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancelToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The status code is still reported, the body only adds detail
            return null;
        }
    }

    /// <summary>
    /// Extracts the error message the server reported in the body of a failed response.
    /// </summary>
    /// <remarks>
    /// The server reports errors as plain text, or as JSON with a message field.
    /// A proxy in front of the server answers with html, which is not reported.
    /// </remarks>
    /// <param name="response">The failed response</param>
    /// <param name="body">The response body</param>
    /// <returns>The error message, or <c>null</c> if the body does not carry one</returns>
    internal static string? ExtractErrorMessage(HttpResponseMessage response, string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        string? text = body.Trim();
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) || text.StartsWith('<'))
            return null;

        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                text = null;
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var name in new[] { "accountDisabledMessage", "error", "message", "detail", "title" })
                        foreach (var prop in doc.RootElement.EnumerateObject())
                            if (text == null && string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                                && prop.Value.ValueKind == JsonValueKind.String
                                && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                                text = prop.Value.GetString()!.Trim();
            }
            catch (JsonException)
            {
                // Not JSON after all, report it as text
            }

            if (text == null)
                return null;
        }

        // Keep the message on one line and at a reasonable length
        text = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return text.Length > MAX_ERROR_MESSAGE_LENGTH
            ? text[..MAX_ERROR_MESSAGE_LENGTH] + "..."
            : text;
    }

    /// <summary>
    /// The kind of storage operation, which decides what part of the account state can explain a failure
    /// </summary>
    private enum OperationKind
    {
        /// <summary>
        /// Reads or lists data; only a disabled account explains a failure
        /// </summary>
        Read,
        /// <summary>
        /// Changes data without uploading any, such as a delete; a read-only key also explains a failure
        /// </summary>
        Modify,
        /// <summary>
        /// Uploads data; disabled uploads, such as an exceeded quota, also explain a failure
        /// </summary>
        Upload
    }

    /// <summary>
    /// Runs an operation, and explains a failure with the account state reported by the server.
    /// </summary>
    /// <param name="kind">The kind of operation</param>
    /// <param name="operation">The operation to run</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task RunAsync(OperationKind kind, Func<Task> operation, CancellationToken cancelToken)
        => await RunAsync(kind, async () => { await operation().ConfigureAwait(false); return true; }, cancelToken).ConfigureAwait(false);

    /// <summary>
    /// Runs an operation that produces a result, and explains a failure with the account state reported by the server.
    /// </summary>
    /// <typeparam name="T">The type of the result</typeparam>
    /// <param name="kind">The kind of operation</param>
    /// <param name="operation">The operation to run</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The result of the operation</returns>
    private async Task<T> RunAsync<T>(OperationKind kind, Func<Task<T>> operation, CancellationToken cancelToken)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (CanExplain(ex, cancelToken))
        {
            var explained = await ExplainFailureAsync(ex, kind, cancelToken).ConfigureAwait(false);
            if (explained == null)
                throw;
            throw explained;
        }
    }

    /// <summary>
    /// Checks if a failure is one that the account state can explain.
    /// </summary>
    /// <remarks>
    /// Exceptions that already carry a message for the user, or that the caller acts on
    /// (a missing file or folder, a cancellation, a retry request), are left untouched.
    /// </remarks>
    /// <param name="ex">The failure</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns><c>true</c> if the failure can be explained; <c>false</c> otherwise</returns>
    private static bool CanExplain(Exception ex, CancellationToken cancelToken)
        => !cancelToken.IsCancellationRequested
            && ex is not UserInformationException
            && ex is not OperationCanceledException
            && ex is not TooManyRequestException;

    /// <summary>
    /// Explains a failure with the account state reported by the server.
    /// </summary>
    /// <param name="ex">The failure</param>
    /// <param name="kind">The kind of operation that failed</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The exception to report, or <c>null</c> if the account state does not explain the failure</returns>
    private async Task<Exception?> ExplainFailureAsync(Exception ex, OperationKind kind, CancellationToken cancelToken)
    {
        var state = _accountState;

        // The account can run out of quota, or the key can become read-only, after the
        // state was retrieved, so a rejected change is worth asking the server about again
        if (kind != OperationKind.Read && !state.ExplainsFailure(kind) && IsRejection(ex)
            && DateTime.UtcNow - state.RetrievedAt >= AccountStateRefreshInterval)
        {
            await TryRefreshAccountStateAsync(cancelToken).ConfigureAwait(false);
            state = _accountState;
        }

        if (state.AccountDisabled)
            return new UserInformationException(
                string.IsNullOrWhiteSpace(state.AccountDisabledDescription)
                    ? Strings.DuplicatiBackend.ErrorAccountDisabled(ex.Message)
                    : Strings.DuplicatiBackend.ErrorAccountDisabledWithDetails(state.AccountDisabledDescription, ex.Message),
                HELP_ID_ACCOUNT_DISABLED,
                ex);

        // A read-only key is refused on every change, so it is reported before the
        // generic "uploads disabled" explanation
        if (kind != OperationKind.Read && state.IsReadOnly)
            return new UserInformationException(
                Strings.DuplicatiBackend.ErrorReadOnlyKey(ex.Message),
                HELP_ID_READ_ONLY_KEY,
                ex);

        if (kind == OperationKind.Upload && state.UploadsDisabled)
            return new UserInformationException(
                state.UploadsDisabledReason == UPLOADS_DISABLED_QUOTA_EXCEEDED
                    ? Strings.DuplicatiBackend.ErrorQuotaExceeded(ex.Message)
                    : Strings.DuplicatiBackend.ErrorUploadsDisabled(state.UploadsDisabledReason ?? string.Empty, ex.Message),
                HELP_ID_UPLOADS_DISABLED,
                ex);

        return null;
    }

    /// <summary>
    /// Checks if a failure is the storage refusing the request, as opposed to e.g. a network failure
    /// </summary>
    /// <param name="ex">The failure</param>
    /// <returns><c>true</c> if the storage refused the request; <c>false</c> otherwise</returns>
    private static bool IsRejection(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            var status = e switch
            {
                HttpRequestException hre => hre.StatusCode,
                Amazon.Runtime.AmazonServiceException ase => ase.StatusCode,
                _ => null
            };

            if (status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.InsufficientStorage)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Refreshes the account state, leaving the current credentials in place
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task TryRefreshAccountStateAsync(CancellationToken cancelToken)
    {
        try
        {
            var timeout = _authTimeout < ACCOUNT_STATE_REFRESH_TIMEOUT ? _authTimeout : ACCOUNT_STATE_REFRESH_TIMEOUT;
            await FetchCredentialsAsync(timeout, cancelToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancelToken.IsCancellationRequested)
        {
            // A refused request has recorded the state it reported; anything else
            // leaves the original failure to be reported as it is
            if (ex is not UserInformationException)
                _accountState = _accountState with { RetrievedAt = DateTime.UtcNow };
        }
    }

    /// <summary>
    /// The account state reported by the server when authenticating
    /// </summary>
    /// <param name="UploadsDisabled">Whether uploads are disabled</param>
    /// <param name="UploadsDisabledReason">The reason code for uploads being disabled</param>
    /// <param name="AccountDisabled">Whether the account is disabled</param>
    /// <param name="AccountDisabledReason">The reason code for the account being disabled</param>
    /// <param name="AccountDisabledMessage">The message describing why the account is disabled</param>
    /// <param name="RetrievedAt">When the state was retrieved</param>
    private sealed record AccountState(
        bool UploadsDisabled,
        string? UploadsDisabledReason,
        bool AccountDisabled,
        string? AccountDisabledReason,
        string? AccountDisabledMessage,
        DateTime RetrievedAt
    )
    {
        /// <summary>
        /// The state before the server has been asked
        /// </summary>
        public static readonly AccountState Unknown = new(false, null, false, null, null, DateTime.MinValue);

        /// <summary>
        /// The message describing why the account is disabled, falling back to the reason code
        /// </summary>
        public string AccountDisabledDescription
            => !string.IsNullOrWhiteSpace(AccountDisabledMessage)
                ? AccountDisabledMessage
                : AccountDisabledReason ?? string.Empty;

        /// <summary>
        /// Whether the API key is read-only, so that no operation that changes data succeeds
        /// </summary>
        public bool IsReadOnly
            => UploadsDisabled && UploadsDisabledReason == UPLOADS_DISABLED_READ_ONLY;

        /// <summary>
        /// Checks if the state explains a failed operation
        /// </summary>
        /// <param name="kind">The kind of operation that failed</param>
        /// <returns><c>true</c> if the state explains the failure; <c>false</c> otherwise</returns>
        public bool ExplainsFailure(OperationKind kind)
            => AccountDisabled
                || (kind != OperationKind.Read && IsReadOnly)
                || (kind == OperationKind.Upload && UploadsDisabled);

        /// <summary>
        /// Creates the state from a credentials response
        /// </summary>
        /// <param name="response">The credentials response</param>
        /// <returns>The account state</returns>
        public static AccountState From(CredentialsResponse? response)
            => new(
                response?.UploadsDisabled ?? false,
                response?.UploadsDisabledReason,
                response?.AccountDisabled ?? false,
                response?.AccountDisabledReason,
                response?.AccountDisabledMessage,
                DateTime.UtcNow);
    }

    /// <summary>
    /// A request to rename a file
    /// </summary>
    /// <param name="Source">The source file</param>
    /// <param name="Destination">The destination file</param>
    private record RenameRequest(
        string Source,
        string Destination
    );

    /// <summary>
    /// A request to apply an object lock to a file
    /// </summary>
    /// <param name="LockUntil">The UTC time until which the file is locked</param>
    private record SetLockRequest(
        DateTime LockUntil
    );

    /// <summary>
    /// The lock state of a file, as reported by the server
    /// </summary>
    private sealed record LockInfoResponse
    {
        /// <summary>
        /// The time until which the file is locked, or <c>null</c> if it is not locked
        /// </summary>
        public DateTimeOffset? LockUntil { get; set; }
    }

    /// <inheritdoc />
    public Task<DateTime?> GetObjectLockUntilAsync(string remotename, CancellationToken cancelToken)
        => RunAsync(OperationKind.Read, () => GetObjectLockUntilCoreAsync(remotename, cancelToken), cancelToken);

    /// <summary>
    /// Reads the object lock expiration of a file on the destination
    /// </summary>
    /// <param name="remotename">The name of the file</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The UTC time the lock expires, or <c>null</c> if the file is not locked</returns>
    private async Task<DateTime?> GetObjectLockUntilCoreAsync(string remotename, CancellationToken cancelToken)
    {
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        EnsureObjectLockEnabled();
        if (_directBackend is ILockingBackend lockingBackend)
            return await lockingBackend.GetObjectLockUntilAsync(remotename, cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
            throw new ObjectLockNotSupportedException(Strings.DuplicatiBackend.ErrorObjectLockNotEnabled, HELP_ID_OBJECT_LOCK_NOT_ENABLED);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/lock/{remotename}");
        using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
            ct => _client.SendAsync(request, ct))
            .ConfigureAwait(false);

        var lockInfo = await ReadLockInfoAsync(response, cancelToken).ConfigureAwait(false);
        return lockInfo?.LockUntil?.UtcDateTime;
    }

    /// <inheritdoc />
    public Task SetObjectLockUntilAsync(string remotename, DateTime lockUntilUtc, CancellationToken cancelToken)
        => RunAsync(OperationKind.Modify, () => SetObjectLockUntilCoreAsync(remotename, lockUntilUtc, cancelToken), cancelToken);

    /// <summary>
    /// Applies an object lock to a file on the destination
    /// </summary>
    /// <param name="remotename">The name of the file</param>
    /// <param name="lockUntilUtc">The UTC time until which the file is locked</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task SetObjectLockUntilCoreAsync(string remotename, DateTime lockUntilUtc, CancellationToken cancelToken)
    {
        EnsureWritable();
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        EnsureObjectLockEnabled();
        if (_directBackend is ILockingBackend lockingBackend)
        {
            await lockingBackend.SetObjectLockUntilAsync(remotename, lockUntilUtc, cancelToken).ConfigureAwait(false);
            return;
        }
        if (_directBackend != null)
            throw new ObjectLockNotSupportedException(Strings.DuplicatiBackend.ErrorObjectLockNotEnabled, HELP_ID_OBJECT_LOCK_NOT_ENABLED);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/lock/{remotename}");
        request.Content = JsonContent.Create(new SetLockRequest(lockUntilUtc.ToUniversalTime()));

        using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
            ct => _client.SendAsync(request, ct))
            .ConfigureAwait(false);

        var lockInfo = await ReadLockInfoAsync(response, cancelToken).ConfigureAwait(false);
        if (lockInfo?.LockUntil == null)
            throw new Exception(Strings.DuplicatiBackend.ErrorSetObjectLockNoRetention);
    }

    /// <summary>
    /// Throws if the server has reported that object locking is not enabled for the account
    /// </summary>
    private void EnsureObjectLockEnabled()
    {
        if (_objectLockEnabled == false)
            throw new ObjectLockNotSupportedException(Strings.DuplicatiBackend.ErrorObjectLockNotEnabled, HELP_ID_OBJECT_LOCK_NOT_ENABLED);
    }

    /// <summary>
    /// Reads the lock state from the response to a lock request
    /// </summary>
    /// <remarks>
    /// A server without the lock endpoints answers that the route is unknown,
    /// which is reported the same way as an account without object locking.
    /// </remarks>
    /// <param name="response">The response to read</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The lock state, or <c>null</c> if the server returned no content</returns>
    private static async Task<LockInfoResponse?> ReadLockInfoAsync(HttpResponseMessage response, CancellationToken cancelToken)
    {
        if (response.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed)
            throw new ObjectLockNotSupportedException(Strings.DuplicatiBackend.ErrorObjectLockNotEnabled, HELP_ID_OBJECT_LOCK_NOT_ENABLED);

        await EnsureSuccessAsync(response, cancelToken, notFoundIsMissingFile: true).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<LockInfoResponse>(JSON_OPTIONS, cancellationToken: cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task CreateFolderAsync(CancellationToken cancelToken)
        => RunAsync(OperationKind.Modify, () => CreateFolderCoreAsync(cancelToken), cancelToken);

    /// <summary>
    /// Creates the folder on the destination
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task CreateFolderCoreAsync(CancellationToken cancelToken)
    {
        EnsureWritable();
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
        {
            await _directBackend.CreateFolderAsync(cancelToken).ConfigureAwait(false);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/createfolder");
            using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
                ct => _client.SendAsync(request, ct))
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(string remotename, CancellationToken cancelToken)
        => RunAsync(OperationKind.Modify, () => DeleteCoreAsync(remotename, cancelToken), cancelToken);

    /// <summary>
    /// Deletes a file on the destination
    /// </summary>
    /// <param name="remotename">The name of the file to delete</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task DeleteCoreAsync(string remotename, CancellationToken cancelToken)
    {
        EnsureWritable();
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
        {
            await _directBackend.DeleteAsync(remotename, cancelToken).ConfigureAwait(false);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/delete/{remotename}");

            using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
                ct => _client.SendAsync(request, ct))
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task GetAsync(string remotename, Stream destination, CancellationToken cancelToken)
        => RunAsync(OperationKind.Read, () => GetCoreAsync(remotename, destination, cancelToken), cancelToken);

    /// <summary>
    /// Downloads a file from the destination
    /// </summary>
    /// <param name="remotename">The name of the file to download</param>
    /// <param name="destination">The stream to write the file to</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task GetCoreAsync(string remotename, Stream destination, CancellationToken cancelToken)
    {
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
        {
            await _directBackend.GetAsync(remotename, destination, cancelToken).ConfigureAwait(false);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/get/{remotename}");

            using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
                ct => _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancelToken, notFoundIsMissingFile: true).ConfigureAwait(false);

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);

            using (var timeoutStream = responseStream.ObserveReadTimeout(_timeouts.ReadWriteTimeout, false, TimeoutMode.Call))
                await Utility.Utility.CopyStreamAsync(timeoutStream, destination, cancelToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
    {
        await using var fs = File.Create(filename);
        await GetAsync(remotename, fs, cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
        => Task.FromResult(new[] { _client.BaseAddress?.Host ?? string.Empty });

    /// <inheritdoc />
    public async Task<IQuotaInfo?> GetQuotaInfoAsync(CancellationToken cancelToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/quota");

        using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
            ct => _client.SendAsync(request, ct))
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);
        var quotaInfo = await response.Content.ReadFromJsonAsync<QuotaInfo>(cancellationToken: cancelToken).ConfigureAwait(false);

        return quotaInfo;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
    {
        await using var entries = ListCoreAsync(cancelToken).GetAsyncEnumerator(cancelToken);
        while (true)
        {
            // A failure is explained here, as a yield is not allowed inside a try block with a catch clause
            try
            {
                if (!await entries.MoveNextAsync().ConfigureAwait(false))
                    break;
            }
            catch (Exception ex) when (CanExplain(ex, cancelToken))
            {
                var explained = await ExplainFailureAsync(ex, OperationKind.Read, cancelToken).ConfigureAwait(false);
                if (explained == null)
                    throw;
                throw explained;
            }

            yield return entries.Current;
        }
    }

    /// <summary>
    /// Lists the files on the destination
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The files on the destination</returns>
    private async IAsyncEnumerable<IFileEntry> ListCoreAsync([EnumeratorCancellation] CancellationToken cancelToken)
    {
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
        {
            await foreach (var f in _directBackend.ListAsync(cancelToken).ConfigureAwait(false))
                yield return f;
        }
        else
        {

            using var request = new HttpRequestMessage(HttpMethod.Get, "/list");

            using var response = await Utility.Utility.WithTimeout(_timeouts.ListTimeout, cancelToken,
                ct => _client.SendAsync(request, ct))
                .ConfigureAwait(false);

            await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);

            var entries = await response.Content.ReadFromJsonAsync<List<FileEntry>>(cancellationToken: cancelToken).ConfigureAwait(false) ?? [];

            foreach (var entry in entries)
            {
                if (cancelToken.IsCancellationRequested)
                    yield break;
                yield return entry;
            }
        }
    }

    /// <inheritdoc />
    public Task PutAsync(string remotename, Stream source, CancellationToken cancelToken)
        => RunAsync(OperationKind.Upload, () => PutCoreAsync(remotename, source, cancelToken), cancelToken);

    /// <summary>
    /// Uploads a file to the destination
    /// </summary>
    /// <param name="remotename">The name of the file to upload</param>
    /// <param name="source">The stream to read the file from</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task PutCoreAsync(string remotename, Stream source, CancellationToken cancelToken)
    {
        EnsureWritable();
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend != null)
        {
            await _directBackend.PutAsync(remotename, source, cancelToken).ConfigureAwait(false);
        }
        else
        {
            (source, var hashes, var tmp) = await Utility.Utility.CalculateThrottledStreamHash(source, ["MD5", "SHA256"], cancelToken).ConfigureAwait(false);
            using var _ = tmp;
            var md5 = Convert.ToBase64String(Utility.Utility.HexStringAsByteArray(hashes[0]));
            var sha256 = Convert.ToBase64String(Utility.Utility.HexStringAsByteArray(hashes[1]));
            await Utility.Utility.WithUploadTimeout(source, _timeouts.ReadWriteTimeout, _timeouts.UploadCompletionTimeout, cancelToken, async (timeoutStream, ct) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/put/{remotename}");
                request.Content = new StreamContent(timeoutStream);
                request.Content.Headers.ContentLength = source.Length;
                request.Headers.Add("X-Content-MD5", md5 ?? string.Empty);
                request.Headers.Add("X-Content-SHA256", sha256 ?? string.Empty);

                using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
                await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task PutAsync(string targetFilename, string sourceFilePath, CancellationToken cancelToken)
    {
        await using var fileStream = File.OpenRead(sourceFilePath);
        await PutAsync(targetFilename, fileStream, cancelToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RenameAsync(string oldname, string newname, CancellationToken cancelToken)
        => RunAsync(OperationKind.Upload, () => RenameCoreAsync(oldname, newname, cancelToken), cancelToken);

    /// <summary>
    /// Renames a file on the destination
    /// </summary>
    /// <param name="oldname">The current name of the file</param>
    /// <param name="newname">The new name of the file</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task RenameCoreAsync(string oldname, string newname, CancellationToken cancelToken)
    {
        EnsureWritable();
        await EnsureCredentialsAsync(cancelToken).ConfigureAwait(false);
        if (_directBackend is IRenameEnabledBackend renameBackend)
        {
            await renameBackend.RenameAsync(oldname, newname, cancelToken).ConfigureAwait(false);
        }
        else if (_directBackend != null)
        {
            throw new NotSupportedException(Strings.DuplicatiBackend.ErrorRenameNotSupported(_directBackend.ProtocolKey));
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/rename");
            var renameRequest = new RenameRequest(oldname, newname);
            request.Content = JsonContent.Create(renameRequest);

            using var response = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken,
                ct => _client.SendAsync(request, ct))
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancelToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands
        => [
            new CommandLineArgument(AUTH_API_ID_OPTION, CommandLineArgument.ArgumentType.String, Strings.DuplicatiBackend.AuthIdOptionsShort, Strings.DuplicatiBackend.AuthIdOptionsLong, null, [AuthOptionsHelper.AuthUsernameOption]),
            new CommandLineArgument(AUTH_API_KEY_OPTION, CommandLineArgument.ArgumentType.Password, Strings.DuplicatiBackend.AuthKeyOptionsShort, Strings.DuplicatiBackend.AuthKeyOptionsLong, null, [AuthOptionsHelper.AuthPasswordOption]),
            new CommandLineArgument(BACKUP_ID_OPTION, CommandLineArgument.ArgumentType.String, Strings.DuplicatiBackend.BackupIdOptionsShort, Strings.DuplicatiBackend.BackupIdOptionsLong),
            new CommandLineArgument(ENDPOINT_OPTION, CommandLineArgument.ArgumentType.String, Strings.DuplicatiBackend.EndpointOptionsShort, Strings.DuplicatiBackend.EndpointOptionsLong),
            new CommandLineArgument(AUTH_TIMEOUT_OPTION, CommandLineArgument.ArgumentType.Timespan, Strings.DuplicatiBackend.AuthTimeoutOptionsShort, Strings.DuplicatiBackend.AuthTimeoutOptionsLong, DEFAULT_AUTH_TIMEOUT),
            .. PointInTimeOptionsHelper.GetOptions(),
            .. TimeoutOptionsHelper.GetOptions()
        ];

    /// <inheritdoc />
    public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
        => this.TestBackendAsync(alsoWrite, cancelToken);

    /// <summary>
    /// Response from getting credentials
    /// </summary>
    private sealed record CredentialsResponse
    {
        /// <summary>
        /// The mode for connecting to storage, either "direct" or "gateway"
        /// </summary>
        public string? Mode { get; set; }
        /// <summary>
        /// The complete connection string of the backend to use in "direct" mode, credentials
        /// included. When set, that backend is used with it as supplied, and the S3 fields are ignored.
        /// </summary>
        public string? ConnectionString { get; set; }
        /// <summary>
        /// The S3 endpoint to connect to, in "direct" mode
        /// </summary>
        public string? Endpoint { get; set; }
        /// <summary>
        /// The access key ID to use for S3 in "direct" mode
        /// </summary>
        public string? AccessKeyId { get; set; }
        /// <summary>
        /// The secret key to use for S3 in "direct" mode
        /// </summary>
        public string? SecretKey { get; set; }
        /// <summary>
        /// The bucket to use for S3 in "direct" mode
        /// </summary>
        public string? Bucket { get; set; }
        /// <summary>
        /// The prefix to use for S3 in "direct" mode
        /// </summary>
        public string? Prefix { get; set; }
        /// <summary>
        /// The region to use for S3 in "direct" mode
        /// </summary>
        public string? Region { get; set; }
        /// <summary>
        /// The time the credentials were issued
        /// </summary>
        public long? IssuedAt { get; set; }
        /// <summary>
        /// The time the credentials expire
        /// </summary>
        public long? RotateAfter { get; set; }
        /// <summary>
        /// Whether object locking is enabled for the account; <c>null</c> if the server does not say
        /// </summary>
        public bool? ObjectLockEnabled { get; set; }
        /// <summary>
        /// The retention mode to use for object locks in "direct" mode, either "governance" or "compliance"
        /// </summary>
        public string? LockMode { get; set; }
        /// <summary>
        /// Whether uploads are currently disabled, e.g. because the quota is exceeded
        /// </summary>
        public bool? UploadsDisabled { get; set; }
        /// <summary>
        /// The reason code for uploads being disabled
        /// </summary>
        public string? UploadsDisabledReason { get; set; }
        /// <summary>
        /// Whether the account is disabled
        /// </summary>
        public bool AccountDisabled { get; set; }
        /// <summary>
        /// The reason code for the account being disabled
        /// </summary>
        public string? AccountDisabledReason { get; set; }
        /// <summary>
        /// The message describing why the account is disabled
        /// </summary>
        public string? AccountDisabledMessage { get; set; }
    }
}