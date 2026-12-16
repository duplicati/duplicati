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

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Security.Cryptography;
using Jose;
using System.Text.Json;
using CoCoL;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Logging;
using Duplicati.Library.Utility;

namespace Duplicati.Library.RemoteControl;

/// <summary>
/// Support class for keeping a connection to a remote server
/// </summary>
public class KeepRemoteConnection : IDisposable
{
    /// <summary>
    /// The protocol version this client speaks. Version 2 requires end-to-end encrypted command payloads,
    /// see <see cref="CommandPayloadEncryption"/>. 
    /// </summary>
    private const int PROTOCOL_VERSION = 2;

    /// <summary>
    /// The status code returned for a command whose envelope is missing a message ID
    /// </summary>
    private const int BadRequestStatusCode = 400;

    /// <summary>
    /// The status code returned for a command whose message ID has already been processed on this connection
    /// </summary>
    private const int ConflictStatusCode = 409;

    /// <summary>
    /// The status code returned for a command whose payload is not end-to-end encrypted
    /// </summary>
    private const int UpgradeRequiredStatusCode = 426;
    /// <summary>
    /// The log tag for messages from this class
    /// </summary>
    private static readonly string LogTag = Log.LogTagFromType<KeepRemoteConnection>();

    /// <summary>
    /// The interval between reconnect attempts
    /// </summary>
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The interval between heartbeats
    /// </summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The time between reconnect attempts if no response is received
    /// </summary>
    private static readonly TimeSpan NoResponseTimeout = HeartbeatInterval * 5;

    /// <summary>
    /// The minimum time between certificate refreshes
    /// </summary>
    private static readonly TimeSpan MinimumCertificateRefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The interval between certificate refreshes
    /// </summary>
    private static readonly TimeSpan CertificateRefreshInterval = TimeSpan.FromDays(7);

    /// <summary>
    /// The per-connection client key used for transport and payload decryption (rotated per <see cref="KeepRemoteConnection"/> instance)
    /// </summary>
    private readonly ClientKeyHolder _clientKey = new();
    private int _disposed;

    /// <summary>
    /// Bounded replay-protection tracker for processed command message IDs on this connection
    /// </summary>
    private readonly BoundedMessageIdTracker _processedCommandIds = new(8192);

    /// <summary>
    /// The default identity, shared by all agent connections in the process
    /// </summary>
    private static readonly RemoteClientIdentity DefaultIdentity = RemoteClientIdentity.CreateAgent();

    /// <summary>
    /// The identity used for this connection
    /// </summary>
    private readonly RemoteClientIdentity _identity;

    /// <summary>
    /// The client ID to use for identifying the client
    /// </summary>
    private string ClientId => _identity.ClientId;

    /// <summary>
    /// The JSON options to use for deserialization
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// The stats the connection can be in
    /// </summary>
    public enum ConnectionState
    {
        /// <summary>
        /// The connection is not established
        /// </summary>
        NotConnected,
        /// <summary>
        /// We received a welcome message
        /// </summary>
        WelcomeReceived,
        /// <summary>
        /// The connection is authenticated
        /// </summary>
        Authenticated,
        /// <summary>
        /// The connection is in an error state
        /// </summary>
        Error
    }

    /// <summary>
    /// The websocket client
    /// </summary>
    private readonly Websocket.Client.WebsocketClient _client;
    /// <summary>
    /// The cancellation token source
    /// </summary>
    private readonly CancellationTokenSource _cancellationTokenSource;
    /// <summary>
    /// The current state of the connection
    /// </summary>
    private ConnectionState _state = ConnectionState.NotConnected;

    /// <summary>
    /// Event raised when the connection state changes
    /// </summary>
    public event EventHandler<ConnectionState>? StateChanged;

    /// <summary>
    /// Sets the connection state and raises the StateChanged event if it changed
    /// </summary>
    /// <param name="newState">The new state</param>
    private void SetState(ConnectionState newState)
    {
        if (_state == newState)
            return;

        _state = newState;
        StateChanged?.Invoke(this, newState);
    }
    /// <summary>
    /// The task that runs the connection
    /// </summary>
    private Task _runnerTask;
    /// <summary>
    /// The currently negotiated server certificate
    /// </summary>
    private MiniServerCertificate? _serverCertificate;
    /// <summary>
    /// The public key of the server
    /// </summary>
    private RSA? _serverPublicKey;

    /// <summary>
    /// The callback to call when connecting
    /// </summary>
    private readonly Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> _onConnect;
    /// <summary>
    /// The callback to call when rekeying
    /// </summary>
    private readonly Func<ClaimedClientData, Task> _onReKey;
    /// <summary>
    /// The callback to call when a control message is received
    /// </summary>
    private readonly Func<ControlMessage, Task> _onControl;
    /// <summary>
    /// The callback to call when a command message is received
    /// </summary>
    private readonly Func<CommandMessage, Task> _onMessage;

    /// <summary>
    /// The current JWT token
    /// </summary>
    private string _token;
    /// <summary>
    /// The server URL
    /// </summary>
    private string _serverUrl;
    /// <summary>
    /// The certificate URL
    /// </summary>
    private string _certificateUrl;
    /// <summary>
    /// The server keys
    /// </summary>
    private IEnumerable<MiniServerCertificate> _serverKeys;
    /// <summary>
    /// The last time a message was received
    /// </summary>
    private DateTimeOffset _lastMessageReceived = DateTimeOffset.MinValue;
    /// <summary>
    /// The time to refresh the settings by, or null if keeping a persistent connection
    /// </summary>
    private DateTimeOffset _refreshSettingsBy = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates a new connection to the remote server
    /// </summary>
    /// <param name="serverUrl">The url to use</param>
    /// <param name="JWT">The JWT token to use</param>
    /// <param name="certificateUrl">The certificate url to use</param>
    /// <param name="serverKeys">The server keys to use</param>
    /// <param name="refreshSettingsBy">The time to refresh the settings by, or null if keeping a persistent connection</param>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    /// <param name="cancellationToken">The token to cancel the connection</param>
    /// <param name="onConnect">The callback to call when connecting</param>
    /// <param name="onReKey">The callback to call when rekeying</param>
    /// <param name="onControl">The callback to call when a control message is received</param>
    /// <param name="onMessage">The callback to call when a command message is received</param>
    /// <param name="identity">The identity to present to the server</param>
    private KeepRemoteConnection(
        string serverUrl,
        string JWT,
        string certificateUrl,
        IEnumerable<MiniServerCertificate> serverKeys,
        DateTimeOffset? refreshSettingsBy,
        bool forceConnect,
        CancellationToken cancellationToken,
        Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> onConnect,
        Func<ClaimedClientData, Task> onReKey,
        Func<ControlMessage, Task> onControl,
        Func<CommandMessage, Task> onMessage,
        RemoteClientIdentity identity)
    {
        _identity = identity;
        _serverUrl = serverUrl;
        _certificateUrl = certificateUrl;
        _token = JWT;
        _serverKeys = serverKeys;
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _onConnect = onConnect;
        _onReKey = onReKey;
        _onControl = onControl;
        _onMessage = onMessage;
        _refreshSettingsBy = refreshSettingsBy ?? DateTimeOffset.MinValue;

        _client = new Websocket.Client.WebsocketClient(new Uri(serverUrl));
        _runnerTask = RunMainLoopAsync(forceConnect);
    }

    /// <summary>
    /// Runs the inner loop of the connection
    /// </summary>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    private async Task RunMainLoopAsync(bool forceConnect)
    {
        _client.ReconnectTimeout = NoResponseTimeout;
        _client.IsReconnectionEnabled = true;
        RandomizeReconnectDelays();

        // The very first connection is made without a delay
        var isFirstConnect = true;

        // Set while waiting to reconnect after the server closed the connection
        var isServerClosePending = false;

        // Set up the periodic refreshers
        using var reconnectHelper = new PeriodicRefresher(
            System.Threading.Timeout.InfiniteTimeSpan,
            ReconnectInterval,
            async token =>
            {
                if (!isFirstConnect)
                    await Task.Delay(ReconnectDelay.NextAfterDisconnect(), token);
                isFirstConnect = false;
                await _client.Start();
            },
            _cancellationTokenSource.Token);

        // The reconnect helper ignores signals that arrive shortly after the last connect, but the
        // server can close the connection at any time, so that case is handled without a minimum interval
        using var serverClosedHelper = new PeriodicRefresher(
            System.Threading.Timeout.InfiniteTimeSpan,
            TimeSpan.Zero,
            async token =>
            {
                try
                {
                    await Task.Delay(ReconnectDelay.NextAfterDisconnect(), token);

                    // Turned off in the disconnect handler
                    _client.IsReconnectionEnabled = true;

                    // If the server closes the connection while it is being set up, the websocket client
                    // still considers itself started, and ignores a request to start
                    if (_client.IsStarted && _client.NativeClient?.State != System.Net.WebSockets.WebSocketState.Open)
                        await _client.Reconnect();
                    else
                        await _client.Start();
                }
                finally
                {
                    isServerClosePending = false;
                }
            },
            _cancellationTokenSource.Token);

        using var heartbeatHelper = new PeriodicRefresher(
            HeartbeatInterval,
            TimeSpan.FromSeconds(1),
            _ =>
            {
                // Reconnect if we have disconnected (but not if auto-reconnect is disabled)
                if (!_client.IsRunning && !IsAutoReconnectDisabled())
                {
                    if (!isServerClosePending)
                        reconnectHelper.Signal();
                }
                // If we do not get any response from the server, we should reconnect
                else if ((_state == ConnectionState.Authenticated || _state == ConnectionState.WelcomeReceived) && _lastMessageReceived.Add(NoResponseTimeout) < DateTimeOffset.UtcNow)
                {
                    SetState(ConnectionState.Error);
                    SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketDisconnect", null, "No response from server");
                    _client.Stop(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "No response").FireAndForget();
                }

                SendEnvelope(new EnvelopedMessage()
                {
                    From = ClientId,
                    To = "server",
                    Type = "ping",
                    ErrorMessage = null,
                    Payload = null,
                    MessageId = Guid.NewGuid().ToString()
                });

                return Task.CompletedTask;
            },
            _cancellationTokenSource.Token);

        using var certificateRefreshHelper = new PeriodicRefresher(
            CertificateRefreshInterval,
            MinimumCertificateRefreshInterval,
            RefreshCertificatesAsync,
            _cancellationTokenSource.Token);

        // Note: this handler is invoked synchronously by the websocket client.
        // An exception escaping here would detach the subscription and be passed
        // back into the websocket client, leaving it unable to ever reconnect,
        // so everything in here must be exception free.
        using var h1 = _client.DisconnectionHappened.Subscribe(info =>
        {
            try
            {
                SetState(ConnectionState.NotConnected);
                _serverCertificate = null;
                _serverPublicKey = null;
                RandomizeReconnectDelays();

                // The websocket client reconnects right away when the server closes the connection,
                // and has no setting for a delay, so here the reconnect is left to the helper
                var closedByServer = info.Type == Websocket.Client.DisconnectionType.ByServer;
                if (closedByServer && !IsAutoReconnectDisabled())
                    _client.IsReconnectionEnabled = false;

                if (!IsAutoReconnectDisabled())
                {
                    if (closedByServer)
                    {
                        isServerClosePending = true;
                        serverClosedHelper.Signal();
                    }
                    else
                        reconnectHelper.Signal();

                    SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketDisconnect", null, "Disconnected from server. Type: {0}, Status: {1}, Description: {2}", info.Type, info.CloseStatus, info.CloseStatusDescription);
                }
                else
                {
                    SafeLog.Write(LogMessageType.Information, LogTag, "WebsocketDisconnect", null, "Disconnected from the server. Auto-reconnect disabled until {0}", _refreshSettingsBy.ToLocalTime());
                }
            }
            catch (Exception ex)
            {
                // Make sure the reconnect is still attempted, even if the handler failed
                try
                {
                    if (!IsAutoReconnectDisabled())
                        reconnectHelper.Signal();
                }
                catch { }
                SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketDisconnectHandlerError", ex, "Failed to handle the disconnect event");
            }
        });

        using var h2 = _client.MessageReceived
            // Use specific pool to avoid deep-sleep pausing the receive
            .ObserveOn(TaskPoolScheduler.Default)
            // The remote UI may send multiple concurrent requests,
            // and the SelectMany allows us to handle multiple messages concurrently.
            // Only the initial handshake requires strict ordering, but here the
            // server will only send a single message anyway.
            // Nothing must escape this handler; an exception here would detach the
            // subscription, and no further messages would ever be processed,
            // leaving the connection unable to complete the handshake
            .SelectMany(async msg =>
            {
                try
                {
                    await OnMessageAsync(msg, certificateRefreshHelper, reconnectHelper);
                }
                catch (Exception ex)
                {
                    SafeLog.Write(LogMessageType.Warning, LogTag, "MessageProcessingError", ex, "Failed to process message");
                }
                return System.Reactive.Unit.Default;
            })
            .Subscribe();

        // Start the connection
        if (forceConnect || !IsAutoReconnectDisabled())
            reconnectHelper.Signal();

        var t = await Task.WhenAny(
            heartbeatHelper.RunLoopAsync(),
            reconnectHelper.RunLoopAsync(),
            serverClosedHelper.RunLoopAsync(),
            certificateRefreshHelper.RunLoopAsync()
        );

        await _cancellationTokenSource.CancelAsync();

        // Re-throw any exceptions
        await t;
    }

    /// <summary>
    /// Picks new random delays for the reconnects that the websocket client does on its own
    /// </summary>
    private void RandomizeReconnectDelays()
    {
        _client.LostReconnectTimeout = ReconnectDelay.NextAfterDisconnect();
        _client.ErrorReconnectTimeout = ReconnectDelay.NextAfterFailedConnect();
    }

    private async Task OnMessageAsync(Websocket.Client.ResponseMessage msg, PeriodicRefresher certificateRefreshHelper, PeriodicRefresher reconnectHelper)
    {
        // Ignore messages if we are in an error state or already disposed
        if (_state == ConnectionState.Error || Volatile.Read(ref _disposed) != 0)
            return;

        _lastMessageReceived = DateTimeOffset.UtcNow;
        if (_state == ConnectionState.NotConnected)
            SafeLog.Write(LogMessageType.Verbose, LogTag, "WebsocketMessage", null, "Received message from server: {0}", msg);
        else // Encrypted messages are not logged, as the content has no meaning before being decrypted
            SafeLog.Write(LogMessageType.Verbose, LogTag, "WebsocketMessage", null, "Received encrypted message from server");

        try
        {
            if (string.IsNullOrWhiteSpace(msg.Text))
                throw new ProtocolViolationException("Empty message");

            if (_serverCertificate == null || _serverPublicKey == null || _state == ConnectionState.NotConnected)
            {
                // Should be safe from replay, as the response is encrypted with the server public key
                // So even a replay attack would not let the attacker know the client's token
                var welcomeEnvelope = EnvelopedMessage.ForceParse(msg.Text);
                if (welcomeEnvelope.GetMessageType() != MessageType.Welcome)
                    throw new ProtocolViolationException("Expected welcome message");
                if (string.IsNullOrWhiteSpace(welcomeEnvelope.Payload))
                    throw new ProtocolViolationException("No payload in welcome message");

                var welcomeMessage = welcomeEnvelope.GetPayload<WelcomeMessage>()
                    ?? throw new ProtocolViolationException("Invalid welcome message");

                if (string.IsNullOrWhiteSpace(welcomeMessage.PublicKeyHash))
                    throw new ProtocolViolationException("No public key hash in welcome message");

                // Requiere the current version on the server
                if (welcomeMessage.SupportedProtocolVersions == null || !welcomeMessage.SupportedProtocolVersions.Contains(PROTOCOL_VERSION))
                    throw new ProtocolViolationException($"The server does not support protocol version {PROTOCOL_VERSION}, which this client requires");
                _serverCertificate = _serverKeys.FirstOrDefault(x => x.PublicKeyHash == welcomeMessage.PublicKeyHash && x.Expiry.ToUniversalTime() > DateTimeOffset.UtcNow);

                if (_serverCertificate == null)
                {
                    certificateRefreshHelper.Signal();
                    throw new ProtocolViolationException("No valid server certificate");
                }

                try
                {
                    var tmp = RSA.Create();
                    tmp.ImportFromPem(_serverCertificate.PublicKey);
                    _serverPublicKey = tmp;
                }
                catch
                {
                    certificateRefreshHelper.Signal();
                    throw new ProtocolViolationException("Invalid server certificate");
                }

                SetState(ConnectionState.WelcomeReceived);

                // Prepare basic metadata and allow additional metadata to be added
                var metadata = await _onConnect(new Dictionary<string, string?>() {
                        { "client-version", UpdaterManager.SelfVersion?.Version ?? "0.0.0.0" },
                        { "client-id", ClientId },
                        { "client-uptime", (DateTime.Now - Process.GetCurrentProcess().StartTime).ToString() },
                        { "machine-name", DataFolderManager.MachineName },
                        { "machine-id", DataFolderManager.GetMachineID() },
                        { "install-id", DataFolderManager.GetInstallID() },
                        { "machine-os", UpdaterManager.OperatingSystemName },
                        { "package-id", UpdaterManager.PackageTypeId },
                        { "update-channel", UpdaterManager.CurrentChannel.ToString() }
                    });

                if (!_clientKey.TryUse(key => key.ExportRSAPublicKeyPem(), out var publicKeyPem))
                    return;

                SendEnvelope(
                    welcomeEnvelope.RespondWith(
                        new AuthMessage(
                            _token,
                            publicKeyPem,
                            UpdaterManager.SelfVersion?.Version ?? "0.0.0.0",
                            PROTOCOL_VERSION,
                            metadata
                        ),
                        _identity.AuthMessageType
                    ),
                    force: true);
                return;
            }

            if (_serverCertificate == null || _serverPublicKey == null || _serverCertificate.HasExpired())
            {
                certificateRefreshHelper.Signal();
                throw new ProtocolViolationException("No valid server certificate");
            }

            if (!_clientKey.TryUse(key => TransportHelper.ParseFromEncryptedMessage(msg.Text, key), out var envelope))
                return;
            if (_state == ConnectionState.WelcomeReceived)
            {
                if (envelope.GetMessageType() != MessageType.Auth)
                    throw new ProtocolViolationException("Expected welcome message");

                var authMessage = envelope.GetPayload<AuthResultMessage>();
                if (!authMessage.Accepted ?? false)
                    throw new ProtocolViolationException("Authentication failed");

                SetState(ConnectionState.Authenticated);

                if ((authMessage.WillReplaceToken ?? false) && authMessage.NewToken != null)
                {
                    _token = authMessage.NewToken;
                    await InvokeReKeyAsync();
                }
            }
            else if (_state == ConnectionState.Authenticated)
            {
                SafeLog.Write(LogMessageType.Verbose, LogTag, "WebsocketMessage", null, "Processing message of type {0}", envelope.GetMessageType());
                switch (envelope.GetMessageType())
                {
                    case MessageType.Pong:
                        break;

                    case MessageType.Command:
                        await HandleCommandAsync(envelope);
                        break;

                    case MessageType.Control:
                        await _onControl(new ControlMessage(
                            envelope.GetPayload<ControlRequestMessage>(),
                            response => SendEnvelope(envelope.RespondWith(response)),
                            refreshSettingsBy =>
                            {
                                _refreshSettingsBy = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(Math.Max(refreshSettingsBy.ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds()), DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeMilliseconds()));
                                _client.Stop(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Disconnect requested").FireAndForget();
                            }
                        ));
                        break;

                    default:
                        throw new ProtocolViolationException("Unexpected message");
                }
            }
            else
            {
                throw new ProtocolViolationException("Unexpected message");
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            SetState(ConnectionState.Error);
            SafeLog.Write(LogMessageType.Error, LogTag, "WebsocketMessage", ex, "Failed to process message");

            await _client.Stop(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Error");
            reconnectHelper.Signal();
        }

    }

    /// <summary>
    /// Unwraps an end-to-end encrypted command and hands it to the command handler, with the response
    /// encrypted to the portal's reply key. Commands that are missing a message ID, not encrypted, or
    /// replayed are refused with an error response the portal can read instead of timing out.
    /// </summary>
    /// <param name="envelope">The command envelope</param>
    private Task HandleCommandAsync(EnvelopedMessage envelope)
        => HandleCommandAsync(envelope, _clientKey, _processedCommandIds, e => SendEnvelope(e), _onMessage);

    /// <summary>
    /// Sends a plain-text error response envelope for a refused command so the portal reports a reason instead of timing out.
    /// </summary>
    /// <param name="sendEnvelope">Callback used to send the response envelope</param>
    /// <param name="envelope">The refused command envelope to respond to</param>
    /// <param name="statusCode">The HTTP-style status code for the error response</param>
    /// <param name="message">The plain-text error reason</param>
    private static void SendCommandErrorResponse(
        Func<EnvelopedMessage, bool> sendEnvelope,
        EnvelopedMessage envelope,
        int statusCode,
        string message)
        => sendEnvelope(envelope.RespondWith(new CommandResponseMessage(
            statusCode,
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(message)),
            new Dictionary<string, string> { { "Content-Type", "text/plain; charset=utf-8" } })));

    /// <summary>
    /// Decrypts, replay-checks, and dispatches a command envelope using the provided key holder, replay tracker, and callbacks.
    /// </summary>
    /// <param name="envelope">The command envelope</param>
    /// <param name="clientKey">The per-connection client key holder</param>
    /// <param name="processedCommandIds">The bounded replay tracker for processed command IDs</param>
    /// <param name="sendEnvelope">Callback used to send response envelopes</param>
    /// <param name="onMessage">Callback invoked for accepted commands</param>
    internal static async Task HandleCommandAsync(
        EnvelopedMessage envelope,
        ClientKeyHolder clientKey,
        BoundedMessageIdTracker processedCommandIds,
        Func<EnvelopedMessage, bool> sendEnvelope,
        Func<CommandMessage, Task> onMessage)
    {
        if (string.IsNullOrWhiteSpace(envelope.MessageId))
        {
            SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketCommandMissingMessageId", null, "Refusing command without message ID from {0}", envelope.From);
            SendCommandErrorResponse(sendEnvelope, envelope, BadRequestStatusCode, "Command message ID is required.");
            return;
        }

        CommandRequestMessage request;
        Jwk replyKey;
        try
        {
            if (!clientKey.TryUse(key =>
            {
                var req = CommandPayloadEncryption.DecryptRequest(envelope.Payload, key, envelope.MessageId, out var rk);
                return (req, rk);
            }, out var decrypted))
                return;

            (request, replyKey) = decrypted;
        }
        catch (CommandPayloadException ex)
        {
            // The payload is not logged, it may be plain text with data that should not be logged
            SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketCommandRefused", null, "Refusing command {0} from {1}: {2}", envelope.MessageId, envelope.From, ex.Message);
            SendCommandErrorResponse(sendEnvelope, envelope, UpgradeRequiredStatusCode, $"This client requires end-to-end encrypted commands (protocol version {PROTOCOL_VERSION}): {ex.Message}");
            return;
        }

        if (!processedCommandIds.TryAdd(envelope.MessageId))
        {
            SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketCommandReplayed", null, "Refusing replayed command {0} from {1}", envelope.MessageId, envelope.From);
            // The request was decrypted, so the refusal is encrypted to the reply key like any other response;
            // a portal only accepts an encrypted response to an encrypted request
            sendEnvelope(envelope.RespondWith(CommandPayloadEncryption.EncryptResponse(
                envelope.MessageId,
                new CommandResponseMessage(
                    ConflictStatusCode,
                    Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"Duplicate command message ID: {envelope.MessageId}")),
                    new Dictionary<string, string> { { "Content-Type", "text/plain; charset=utf-8" } }),
                replyKey)));
            return;
        }

        await onMessage(new CommandMessage(
            request,
            response => sendEnvelope(envelope.RespondWith(CommandPayloadEncryption.EncryptResponse(envelope.MessageId, response, replyKey)))
        ));
    }

    /// <summary>
    /// Helper method to invoke the rekey callback
    /// </summary>
    /// <returns>An awaitable task</returns>
    private Task InvokeReKeyAsync()
        => _onReKey(new ClaimedClientData(_token, _serverUrl, _certificateUrl, _serverKeys, null, null));

    /// <summary>
    /// Creates a new connection to the remote server
    /// </summary>
    /// <param name="serverUrl">The url to use</param>
    /// <param name="JWT">The JWT to use</param>
    /// <param name="certificateUrl">The certificate url to use</param>
    /// <param name="serverKeys">The server keys to use</param>
    /// <param name="refreshSettingsBy">The time to refresh settings by</param>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    /// <param name="cancellationToken">The token to cancel the connection</param>
    /// <param name="onConnect">The callback to call when connecting</param>
    /// <param name="onReKey">The callback to call when rekeying</param>
    /// <param name="onControl">The callback to call when a control message is received</param>
    /// <param name="onMessage">The callback to call when a command message is received</param>
    /// <returns></returns>
    public static Task StartAsync(
        string serverUrl,
        string JWT,
        string certificateUrl,
        IEnumerable<MiniServerCertificate> serverKeys,
        DateTimeOffset? refreshSettingsBy,
        bool forceConnect,
        CancellationToken cancellationToken,
        Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> onConnect,
        Func<ClaimedClientData, Task> onReKey,
        Func<ControlMessage, Task> onControl,
        Func<CommandMessage, Task> onMessage)
        => StartAsync(serverUrl, JWT, certificateUrl, serverKeys, refreshSettingsBy, forceConnect, cancellationToken, onConnect, onReKey, onControl, onMessage, DefaultIdentity);

    /// <summary>
    /// Creates a new connection to the remote server with a specific identity
    /// </summary>
    /// <param name="serverUrl">The url to use</param>
    /// <param name="JWT">The JWT to use</param>
    /// <param name="certificateUrl">The certificate url to use</param>
    /// <param name="serverKeys">The server keys to use</param>
    /// <param name="refreshSettingsBy">The time to refresh settings by</param>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    /// <param name="cancellationToken">The token to cancel the connection</param>
    /// <param name="onConnect">The callback to call when connecting</param>
    /// <param name="onReKey">The callback to call when rekeying</param>
    /// <param name="onControl">The callback to call when a control message is received</param>
    /// <param name="onMessage">The callback to call when a command message is received</param>
    /// <param name="identity">The identity to present to the server</param>
    /// <returns>The task representing the connection</returns>
    public static Task StartAsync(
        string serverUrl,
        string JWT,
        string certificateUrl,
        IEnumerable<MiniServerCertificate> serverKeys,
        DateTimeOffset? refreshSettingsBy,
        bool forceConnect,
        CancellationToken cancellationToken,
        Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> onConnect,
        Func<ClaimedClientData, Task> onReKey,
        Func<ControlMessage, Task> onControl,
        Func<CommandMessage, Task> onMessage,
        RemoteClientIdentity identity)
        => Task.Run(async () =>
        {
            using var connection = new KeepRemoteConnection(serverUrl, JWT, certificateUrl, serverKeys, refreshSettingsBy, forceConnect, cancellationToken, onConnect, onReKey, onControl, onMessage, identity);
            await connection._runnerTask;
        });

    /// <summary>
    /// Gets the task representing the connection
    /// </summary>
    /// <returns>The task</returns>
    public Task RunAsync()
        => _runnerTask;

    /// <summary>
    /// Stops the connection
    /// </summary>
    /// <returns>An awaitable task</returns>
    public async Task StopAsync()
    {
        await _cancellationTokenSource.CancelAsync();
        await _runnerTask;
    }

    /// <summary>
    /// Sends an enveloped message to the remote server
    /// </summary>
    /// <param name="envelope">The envelope to send</param>
    /// <returns>True if the message was sent</returns>
    private bool SendEnvelope(EnvelopedMessage envelope, bool force = true)
    {
        if ((_state != ConnectionState.Authenticated && !force) || _serverPublicKey == null)
            return false;

        _client.Send(TransportHelper.CreateEncryptedMessage(envelope with { From = ClientId }, _serverPublicKey));
        return true;
    }

    /// <summary>
    /// Sends a new command to the server
    /// </summary>
    /// <param name="message">The message to send</param>
    /// <returns>True if the message was sent</returns>
    public bool SendCommand(CommandRequestMessage message)
    {
        if (_state != ConnectionState.Authenticated || _serverPublicKey == null)
            return false;

        _client.Send(TransportHelper.CreateEncryptedMessage(new EnvelopedMessage()
        {
            From = ClientId,
            To = "server",
            Type = "command",
            MessageId = Guid.NewGuid().ToString(),
            Payload = JsonSerializer.Serialize(message, options: JsonOptions),
            ErrorMessage = null
        }, _serverPublicKey));

        return true;
    }

    /// <summary>
    /// The current state of the connection
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// Checks if automatic reconnection should be disabled based on the RefreshSettingsBy timestamp.
    /// </summary>
    /// <returns>True if automatic reconnect is disabled; otherwise, false.</returns>
    public bool IsAutoReconnectDisabled()
        => DateTimeOffset.UtcNow < _refreshSettingsBy;

    /// <summary>
    /// The time until which the server has asked this client to stay disconnected,
    /// or null if automatic reconnect is active.
    /// </summary>
    public DateTimeOffset? AutoReconnectDisabledUntil
    {
        get
        {
            // Read once, the value is replaced from the message handler
            var until = _refreshSettingsBy;
            return DateTimeOffset.UtcNow < until ? until : null;
        }
    }

    /// <summary>
    /// Creates a new connection to the remote server
    /// </summary>
    /// <param name="serverUrl">The url to use</param>
    /// <param name="JWT">The JWT token to use</param>
    /// <param name="certificateUrl">The certificate url to use</param>
    /// <param name="serverKeys">The server keys to use</param>
    /// <param name="refreshSettingsBy">The timestamp to disable automatic reconnect</param>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    /// <param name="cancellationToken">The cancellation token to use</param>
    /// <param name="onConnect">The callback to call when connecting</param>
    /// <param name="onReKey">The callback to call when rekeying</param>
    /// <param name="onControl">The callback to call when a control message is received</param>
    /// <param name="onMessage">The callback to call when a message is received</param>
    /// <returns>The connection object</returns>
    public static KeepRemoteConnection CreateRemoteListener(
        string serverUrl,
        string JWT,
        string certificateUrl,
        IEnumerable<MiniServerCertificate> serverKeys,
        DateTimeOffset? refreshSettingsBy,
        bool forceConnect,
        CancellationToken cancellationToken,
        Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> onConnect,
        Func<ClaimedClientData, Task> onReKey,
        Func<ControlMessage, Task> onControl,
        Func<CommandMessage, Task> onMessage)
        => CreateRemoteListener(serverUrl, JWT, certificateUrl, serverKeys, refreshSettingsBy, forceConnect, cancellationToken, onConnect, onReKey, onControl, onMessage, DefaultIdentity);

    /// <summary>
    /// Creates a new connection to the remote server with a specific identity
    /// </summary>
    /// <param name="serverUrl">The url to use</param>
    /// <param name="JWT">The JWT token to use</param>
    /// <param name="certificateUrl">The certificate url to use</param>
    /// <param name="serverKeys">The server keys to use</param>
    /// <param name="refreshSettingsBy">The timestamp to disable automatic reconnect</param>
    /// <param name="forceConnect">If the connection should be force enabled, ignoring re-connect delays</param>
    /// <param name="cancellationToken">The cancellation token to use</param>
    /// <param name="onConnect">The callback to call when connecting</param>
    /// <param name="onReKey">The callback to call when rekeying</param>
    /// <param name="onControl">The callback to call when a control message is received</param>
    /// <param name="onMessage">The callback to call when a message is received</param>
    /// <param name="identity">The identity to present to the server</param>
    /// <returns>The connection object</returns>
    public static KeepRemoteConnection CreateRemoteListener(
        string serverUrl,
        string JWT,
        string certificateUrl,
        IEnumerable<MiniServerCertificate> serverKeys,
        DateTimeOffset? refreshSettingsBy,
        bool forceConnect,
        CancellationToken cancellationToken,
        Func<Dictionary<string, string?>, Task<Dictionary<string, string?>>> onConnect,
        Func<ClaimedClientData, Task> onReKey,
        Func<ControlMessage, Task> onControl,
        Func<CommandMessage, Task> onMessage,
        RemoteClientIdentity identity)
        => new KeepRemoteConnection(serverUrl, JWT, certificateUrl, serverKeys, refreshSettingsBy, forceConnect, cancellationToken, onConnect, onReKey, onControl, onMessage, identity);

    /// <summary>
    /// Requests a certificate refresh
    /// </summary>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async Task RefreshCertificatesAsync(CancellationToken cancelToken)
    {
        // The keys from this url replace the keys the server is validated with
        if (!RemoteEndpointValidator.IsSecure(_certificateUrl))
        {
            SafeLog.Write(LogMessageType.Warning, LogTag, "CertificateRefreshInsecure", null, "The server certificates are not refreshed, as the certificate url is not an https url");
            return;
        }

        using var client = HttpClientHelper.CreateClient(); // We won't set infiniteTimeout and keep the default 100s timeout
        var response = await client.GetAsync(_certificateUrl, cancelToken);
        if (!response.IsSuccessStatusCode)
        {
            SafeLog.Write(LogMessageType.Warning, LogTag, "CertificateRefreshFailed", null, "Failed to refresh the server certificates, status code: {0}", response.StatusCode);
            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancelToken);
        var serverKeys = await JsonSerializer.DeserializeAsync<IEnumerable<MiniServerCertificate>>(stream, options: RegisterForRemote.JsonOptions, cancellationToken: cancelToken);

        var usableKeys = (serverKeys ?? [])
            .Where(x => !x.HasExpired() && !string.IsNullOrWhiteSpace(x.PublicKeyHash) && !string.IsNullOrWhiteSpace(x.PublicKey))
            .ToList();

        // Never discard the keys we already have in favor of nothing;
        // the previous keys are stored, and replacing them with an empty
        // list would make it impossible to validate the server, also after a restart
        if (usableKeys.Count == 0)
        {
            SafeLog.Write(LogMessageType.Warning, LogTag, "CertificateRefreshEmpty", null, "The server returned no usable certificates, keeping the previous certificates");
            return;
        }

        _serverKeys = usableKeys;
        await InvokeReKeyAsync();
    }

    /// </inheritdoc>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DisposeResources(_cancellationTokenSource, _client, _clientKey);
    }

    /// <summary>
    /// Releases the connection resources, guaranteeing the per-connection key holder is disposed even if
    /// cancellation callbacks or closing the websocket throw.
    /// </summary>
    /// <param name="cancellationTokenSource">The connection cancellation token source</param>
    /// <param name="client">The underlying websocket client</param>
    /// <param name="clientKey">The per-connection client key holder</param>
    internal static void DisposeResources(CancellationTokenSource cancellationTokenSource, IDisposable client, ClientKeyHolder clientKey)
    {
        try
        {
            cancellationTokenSource.Cancel();
        }
        finally
        {
            try
            {
                client.Dispose();
            }
            finally
            {
                try
                {
                    cancellationTokenSource.Dispose();
                }
                finally
                {
                    clientKey.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Synchronizes access to and idempotent disposal of the per-connection <see cref="RSA"/> key so concurrent
    /// message handlers run in parallel and <see cref="Dispose"/> defers disposing the key until all in-flight operations finish.
    /// </summary>
    internal sealed class ClientKeyHolder : IDisposable
    {
        private const long DisposedBit = 1L << 62;
        private readonly RSA _key = CreateInitializedKey();
        private long _state;

        private static RSA CreateInitializedKey()
        {
            var key = RSA.Create(2048);
            try
            {
                // Materialize the RSA keypair upfront so concurrent first-time TryUse calls do not race on lazy keygen.
                _ = key.ExportParameters(false);
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }

        public bool TryUse<T>(Func<RSA, T> operation, out T result)
        {
            var state = Volatile.Read(ref _state);
            while (true)
            {
                if ((state & DisposedBit) != 0)
                {
                    result = default!;
                    return false;
                }

                var observed = Interlocked.CompareExchange(ref _state, state + 1, state);
                if (observed == state)
                    break;
                state = observed;
            }

            try
            {
                result = operation(_key);
                return true;
            }
            finally
            {
                if (Interlocked.Decrement(ref _state) == DisposedBit)
                    _key.Dispose();
            }
        }

        public void Dispose()
        {
            var state = Volatile.Read(ref _state);
            while (true)
            {
                if ((state & DisposedBit) != 0)
                    return;

                var observed = Interlocked.CompareExchange(ref _state, state | DisposedBit, state);
                if (observed == state)
                {
                    if (state == 0)
                        _key.Dispose();
                    return;
                }

                state = observed;
            }
        }
    }

    /// <summary>
    /// Thread-safe bounded FIFO set of seen message IDs to reject replayed commands without unbounded memory growth
    /// </summary>
    internal sealed class BoundedMessageIdTracker
    {
        private readonly int _maxEntries;
        private readonly object _lock = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public BoundedMessageIdTracker(int maxEntries)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);
            _maxEntries = maxEntries;
        }

        public bool TryAdd(string? messageId)
        {
            if (string.IsNullOrWhiteSpace(messageId))
                return false;

            lock (_lock)
            {
                if (!_seen.Add(messageId))
                    return false;

                _order.Enqueue(messageId);
                while (_order.Count > _maxEntries)
                    _seen.Remove(_order.Dequeue());

                return true;
            }
        }
    }

    /// <summary>
    /// A wrapper for allowing external code to handle a command message
    /// </summary>
    public sealed class CommandMessage
    {
        /// <summary>
        /// The callback method that will receive the response
        /// </summary>
        private readonly Func<CommandResponseMessage, bool> _respondCommand;
        /// <summary>
        /// The command request message
        /// </summary>
        public CommandRequestMessage CommandRequestMessage { get; }

        /// <summary>
        /// Creates a new command message
        /// </summary>
        /// <param name="commandRequestMessage">The command request message</param>
        /// <param name="respondCommand">The callback method that will receive the response</param>
        public CommandMessage(CommandRequestMessage commandRequestMessage, Func<CommandResponseMessage, bool> respondCommand)
        {
            CommandRequestMessage = commandRequestMessage;
            _respondCommand = respondCommand;
        }

        /// <summary>
        /// Responds to the command message
        /// </summary>
        /// <param name="response">The response to send</param>
        /// <returns>True if the response was sent</returns>
        public bool Respond(CommandResponseMessage response)
            => _respondCommand(response);

        /// <summary>
        /// The remote-supplied headers that are forwarded to the local server.
        /// Anything not listed is dropped, so the remote cannot override the credentials set on the client,
        /// or spoof headers the server uses for access decisions, such as Host, X-Real-IP or X-Forwarded-*.
        /// </summary>
        private static readonly HashSet<string> AllowedRequestHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Accept",
            "Accept-Language",
            "Cache-Control",
            "Content-Type",
            "If-Match",
            "If-Modified-Since",
            "If-None-Match",
            "If-Unmodified-Since",
            "Pragma",
            "User-Agent",
            "X-UI-Language"
        };

        /// <summary>
        /// Checks if a remote-supplied header is allowed to be forwarded to the local server
        /// </summary>
        /// <param name="name">The header name</param>
        /// <returns><c>true</c> if the header is forwarded; <c>false</c> if it is dropped</returns>
        public static bool IsAllowedRequestHeader(string? name)
            => !string.IsNullOrWhiteSpace(name) && AllowedRequestHeaders.Contains(name);

        /// <summary>
        /// Resolves the requested path against the base address, and ensures the result still targets the base address.
        /// This prevents a remote-supplied path, such as an absolute or scheme-relative url, from redirecting
        /// the request, to a different host.
        /// </summary>
        /// <param name="baseAddress">The base address of the local server</param>
        /// <param name="path">The remote-supplied path</param>
        /// <param name="target">The resolved target url</param>
        /// <returns><c>true</c> if the path targets the base address; <c>false</c> otherwise</returns>
        public static bool TryGetLocalTarget(Uri? baseAddress, string? path, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? target)
        {
            target = null;
            if (baseAddress == null || !baseAddress.IsAbsoluteUri || string.IsNullOrWhiteSpace(path))
                return false;

            // Only rooted paths are allowed, rejecting absolute urls,
            // and scheme-relative urls, including the backslash variants that Uri treats as slashes
            if (path[0] != '/' || path.Length > 1 && (path[1] == '/' || path[1] == '\\'))
                return false;

            if (!Uri.TryCreate(path, UriKind.Relative, out var relative))
                return false;

            if (!Uri.TryCreate(baseAddress, relative, out var resolved))
                return false;

            // Verify the resolved url, in case the parser interprets the path differently than expected
            if (Uri.Compare(baseAddress, resolved, UriComponents.SchemeAndServer | UriComponents.UserInfo, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
                return false;

            target = resolved;
            return true;
        }

        /// <summary>
        /// Handles the command message with a configured http client.
        /// The client must be configured with the correct base address and authorization headers.
        /// </summary>
        /// <param name="client">The pre-configured http client</param>
        /// <returns>An awaitable task</returns>
        public async Task HandleAsync(HttpClient client)
        {
            try
            {
                SafeLog.Write(LogMessageType.Verbose, LogTag, "WebsocketCommand", null, "Handling command {0} {1}", CommandRequestMessage.Method, CommandRequestMessage.Path);

                if (!TryGetLocalTarget(client.BaseAddress, CommandRequestMessage.Path, out var target))
                {
                    SafeLog.Write(LogMessageType.Warning, LogTag, "WebsocketCommandInvalidPath", null, "Rejecting command with a path that does not target the local server: {0}", CommandRequestMessage.Path);
                    Respond(new CommandResponseMessage(400, "Invalid path", null));
                    return;
                }

                var request = new HttpRequestMessage(new HttpMethod(CommandRequestMessage.Method), target);
                if (!string.IsNullOrWhiteSpace(CommandRequestMessage.Body))
                    request.Content = new ByteArrayContent(Convert.FromBase64String(CommandRequestMessage.Body));
                if (CommandRequestMessage.Headers != null)
                {
                    foreach (var header in CommandRequestMessage.Headers)
                    {
                        if (!IsAllowedRequestHeader(header.Key))
                        {
                            SafeLog.Write(LogMessageType.Verbose, LogTag, "WebsocketCommandHeaderDropped", null, "Dropping header that is not allowed to be forwarded: {0}", header.Key);
                            continue;
                        }

                        if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            if (request.Content != null)
                                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(header.Value);
                        }
                        else
                            request.Headers.Add(header.Key, header.Value);
                    }
                }

                var response = await client.SendAsync(request);
                var responseBody = await response.Content.ReadAsByteArrayAsync();
                var responseHeaders = response.Headers.ToDictionary(x => x.Key, x => x.Value.First());

                Respond(new CommandResponseMessage((int)response.StatusCode, responseBody == null ? null : Convert.ToBase64String(responseBody), responseHeaders));
            }
            catch (Exception ex)
            {
                Respond(new CommandResponseMessage(500, ex.Message, null));
            }
        }
    }

    /// <summary>
    /// A wrapper for allowing external code to handle a control message
    /// </summary>
    public sealed class ControlMessage
    {
        /// <summary>
        /// The callback method that will receive the response
        /// </summary>
        private readonly Func<ControlResponseMessage, bool> _respondCommand;
        /// <summary>
        /// The callback method to request disconnect after responding
        /// </summary>
        private readonly Action<DateTimeOffset>? _requestDisconnect;
        /// <summary>
        /// The command request message
        /// </summary>
        public ControlRequestMessage ControlRequestMessage { get; }

        /// <summary>
        /// Creates a new command message
        /// </summary>
        /// <param name="controlRequestMessage">The command request message</param>
        /// <param name="respondCommand">The callback method that will receive the response</param>
        /// <param name="requestDisconnect">Optional callback to request disconnect after responding</param>
        public ControlMessage(ControlRequestMessage controlRequestMessage, Func<ControlResponseMessage, bool> respondCommand, Action<DateTimeOffset>? requestDisconnect)
        {
            ControlRequestMessage = controlRequestMessage;
            _respondCommand = respondCommand;
            _requestDisconnect = requestDisconnect;
        }

        /// <summary>
        /// Responds to the command message
        /// </summary>
        /// <param name="response">The response to send</param>
        /// <returns>True if the response was sent</returns>
        public bool Respond(ControlResponseMessage response)
            => _respondCommand(response);

        /// <summary>
        /// Requests the connection to be closed after responding.
        /// This is used when the server indicates the client should disconnect
        /// </summary>
        /// <param name="refreshSettingsBy">The time to refresh settings by</param>
        public void RequestDisconnect(DateTimeOffset refreshSettingsBy)
            => _requestDisconnect?.Invoke(refreshSettingsBy);

        /// <summary>
        /// Creates a control message for initial settings from ClaimedClientData.
        /// This is used to apply settings that are returned when the machine is claimed.
        /// </summary>
        /// <param name="settings">The settings dictionary from ClaimedClientData.Settings</param>
        /// <returns>A control message with the settings as parameters</returns>
        public static ControlMessage CreateSettingsControlMessage(Dictionary<string, string?> settings)
            => new(
                new ControlRequestMessage(ControlRequestMessage.UpdateSettingsCommand, settings),
                _ => true, // No-op response handler since there's no websocket connection for this
                _ => { } // No-op disconnect handler since there's no websocket connection for this
            );
    }
}
