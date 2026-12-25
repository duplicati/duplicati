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
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Duplicati.Library.Logging;
using Duplicati.Server;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Abstractions.Notifications;
using Duplicati.WebserverCore.Services;

namespace Duplicati.WebserverCore.Notifications;

public class WebsocketAccessor : IWebsocketAccessor
{
    private static readonly string LOGTAG = Log.LogTagFromType<WebsocketAccessor>();
    private readonly ConcurrentDictionary<WebSocket, ConcurrentDictionary<SubscriptionService, string>> _subscribers = new();
    private readonly ConcurrentBag<WebSocket> _connections = new();
    /// <summary>
    /// The token family each connection was authenticated with; connections not tied to a token family are not listed
    /// </summary>
    private readonly ConcurrentDictionary<WebSocket, IJWTTokenProvider.TokenFamilyReference> _tokenFamilies = new();
    /// <summary>
    /// The connections of the restricted login. A connection is added before it can receive anything, and is
    /// not removed, so it can never be taken for a connection with full access.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<WebSocket, object> _restricted = new();
    /// <summary>
    /// The services the restricted login can subscribe to
    /// </summary>
    private static readonly IReadOnlySet<SubscriptionService> RestrictedServices = new HashSet<SubscriptionService>
    {
        SubscriptionService.LegacyStatus,
        SubscriptionService.BackupList,
        SubscriptionService.Progress,
        SubscriptionService.TaskQueue,
        SubscriptionService.TaskCompleted,
        SubscriptionService.Notifications
    };
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IStatusService _statusService;
    private readonly ITaskQueueService _taskQueueService;
    private readonly ISettingsService _settingsService;
    private readonly INotificationService _notificationService;
    private readonly IBackupListService _backupListService;
    private readonly IRemoteController _remoteController;
    private readonly IRemoteControllerRegistration _remoteControllerRegistration;
    private readonly ISystemStatusService _systemStatusService;

    /// <summary>
    /// Flag indicating if the system status loop is running; 1 if running, 0 otherwise
    /// </summary>
    private int _systemStatusLoopRunning;

    private const int APIVersion = 1;

    /// <summary>
    /// The time to wait for the close message to be sent when closing a connection
    /// </summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);


    private record WebSocketRequest(int Version, string Id, string Action, string? Service);
    private record WebSocketRequest<T>(int Version, string Id, string Action, string? Service, T? Data) where T : class;
    private record WebSocketReply(int Version, string? Id, string? Service, string Message, bool Success, object? Data = null)
    {
        // For type detection on the client
        public string Type => "reply";
    }

    private sealed record WebsocketEventMessage<T>(string Type, int ApiVersion, T? Data);

    public WebsocketAccessor(
        JsonSerializerOptions jsonOptions,
        EventPollNotify eventPollNotify,
        IStatusService statusService,
        ITaskQueueService taskQueueService,
        ISettingsService settingsService,
        INotificationService notificationService,
        IBackupListService backupListService,
        IRemoteController remoteController,
        IRemoteControllerRegistration remoteControllerRegistration,
        ISystemStatusService systemStatusService,
        IJWTConfigProvider jwtConfigProvider)
    {
        _jsonOptions = jsonOptions;
        _statusService = statusService;
        _backupListService = backupListService;
        _taskQueueService = taskQueueService;
        _settingsService = settingsService;
        _notificationService = notificationService;
        _remoteController = remoteController;
        _remoteControllerRegistration = remoteControllerRegistration;
        _systemStatusService = systemStatusService;

        // Connections were authenticated with tokens that a reset has revoked, so make the clients authenticate again
        jwtConfigProvider.ConfigReset += async (_, _) => { await CloseAllConnectionsAsync(); };
        eventPollNotify.NewEvent += async (_, _) => { await SendAsync(SubscriptionService.LegacyStatus); };
        eventPollNotify.ServerSettingsUpdate += async (_, _) => { await SendAsync(SubscriptionService.ServerSettings); };
        eventPollNotify.BackupListUpdate += async (_, _) => { await SendAsync(SubscriptionService.BackupList); };
        eventPollNotify.NotificationsUpdated += async (_, _) => { await SendAsync(SubscriptionService.Notifications); };
        eventPollNotify.TaskQueueUpdate += async (_, _) => { await SendAsync(SubscriptionService.TaskQueue); };
        eventPollNotify.TaskCompleted += async (_, taskId) => { await SendTaskCompletedAsync(taskId, GetConnections()); };
        eventPollNotify.RemoteControlUpdate += async (_, _) => { await SendAsync(SubscriptionService.RemoteControl); };
        eventPollNotify.ProgressUpdate += async (_, progress) =>
        {
            if (progress == null)
                return;

            // Avoid generating data for subscriptions that are not active
            if (!_subscribers.Any(c => c.Value.ContainsKey(SubscriptionService.Progress)))
                return;

            await SendDataAsync(SubscriptionService.Progress, progress(), GetConnections());
        };
    }

    public async Task AddConnectionAsync(WebSocket newConnection, bool subscribeToLegacyStatus, IJWTTokenProvider.TokenFamilyReference? tokenFamily)
    {
        if (tokenFamily?.UserId == IRestrictedLoginStore.UserId)
            _restricted.AddOrUpdate(newConnection, true);

        var subscribed = new ConcurrentDictionary<SubscriptionService, string>();
        if (subscribeToLegacyStatus)
            subscribed.TryAdd(SubscriptionService.LegacyStatus, "");
        _subscribers.TryAdd(newConnection, subscribed);
        if (tokenFamily != null)
            _tokenFamilies[newConnection] = tokenFamily;

        _connections.Add(newConnection);
        if (subscribeToLegacyStatus)
            await SendAsync(SubscriptionService.LegacyStatus, [newConnection]);
        ClearClosed();
        await HandleClientDataAsync(newConnection);
    }

    private async Task HandleClientDataAsync(WebSocket webSocket, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[1024 * 4];
        var result = await ReceiveAsync();

        while (!result?.CloseStatus.HasValue == true)
            result = await ReceiveAsync();

        if (result?.CloseStatus is not null)
            await webSocket.CloseAsync(result.CloseStatus.Value, result.CloseStatusDescription, CancellationToken.None);

        return;

        async Task<WebSocketReceiveResult?> ReceiveAsync()
        {
            WebSocketReceiveResult? receiveResult;
            try
            {
                receiveResult = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            }
            catch (WebSocketException e)
                when (e is { WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely })
            {
                receiveResult = null;
            }

            if (receiveResult is not null && receiveResult.CloseStatus is null)
            {
                var message = Encoding.UTF8.GetString(buffer[..receiveResult.Count]);
                await HandleClientMessageAsync(webSocket, message);
            }

            return receiveResult;
        }
    }

    private void ClearClosed()
    {
        var openConnections = _connections.Where(c => c.State == WebSocketState.Open).ToHashSet();

        // No closed connections, nothing to do
        if (openConnections.Count == _connections.Count)
            return;

        foreach (var c in _tokenFamilies.Keys)
            if (!openConnections.Contains(c))
                _tokenFamilies.TryRemove(c, out _);

        _connections.Clear();
        foreach (var connection in openConnections)
            if (!_connections.Contains(connection))
                _connections.Add(connection);

        var substate = _subscribers.Keys.ToHashSet();
        foreach (var c in substate)
            if (!openConnections.Contains(c))
                _subscribers.TryRemove(c, out _);
    }

    /// <summary>
    /// Closes all open connections, signalling the clients that they are no longer authenticated
    /// </summary>
    private Task CloseAllConnectionsAsync()
        => CloseConnectionsAsync(GetConnections().ToList());

    /// <inheritdoc />
    public Task CloseConnectionsForTokenFamilyAsync(string userId, string tokenFamilyId)
        => CloseTokenFamilyConnectionsAsync(x => x.UserId == userId && x.TokenFamilyId == tokenFamilyId);

    /// <inheritdoc />
    public Task CloseConnectionsForUserAsync(string userId)
        => CloseTokenFamilyConnectionsAsync(x => x.UserId == userId);

    /// <inheritdoc />
    public Task CloseConnectionsForAllTokenFamiliesAsync()
        => CloseTokenFamilyConnectionsAsync(_ => true);

    /// <summary>
    /// Closes the open connections that were authenticated with a matching token family
    /// </summary>
    /// <param name="isRevoked">Returns <c>true</c> for a token family that has been revoked</param>
    private Task CloseTokenFamilyConnectionsAsync(Func<IJWTTokenProvider.TokenFamilyReference, bool> isRevoked)
        => CloseConnectionsAsync(_tokenFamilies.Where(x => isRevoked(x.Value)).Select(x => x.Key).ToList());

    /// <summary>
    /// Closes the connections, signalling the clients that they are no longer authenticated
    /// </summary>
    /// <param name="connections">The connections to close</param>
    private async Task CloseConnectionsAsync(IReadOnlyList<WebSocket> connections)
    {
        foreach (var connection in connections)
        {
            if (connection.State != WebSocketState.Open)
                continue;

            try
            {
                // Only the close message is sent, as waiting for the reply would let a client
                // that does not answer hold up the caller, such as a logout request
                using var timeout = new CancellationTokenSource(CloseTimeout);
                await connection.CloseOutputAsync((WebSocketCloseStatus)4401, "Authentication was revoked", timeout.Token);
            }
            catch (Exception ex)
            {
                Log.WriteVerboseMessage(LOGTAG, "WebsocketCloseFailed", ex, "Failed to close websocket connection after authentication was revoked");
            }
        }

        ClearClosed();
    }

    /// <summary>
    /// Checks if a connection was made with the restricted login
    /// </summary>
    /// <param name="connection">The connection</param>
    /// <returns><c>true</c> if the connection is limited</returns>
    private bool IsRestricted(WebSocket connection)
        => _restricted.TryGetValue(connection, out _);

    private IEnumerable<WebSocket> GetConnections()
    {
        ClearClosed();
        return _connections;
    }

    private Dto.RemoteControlStatusOutput GetRemoteControlStatus()
    {
        var registrationTask = _remoteControllerRegistration.IsRegistering
            ? _remoteControllerRegistration.WaitForRegistrationAsync()
            : null;

        return new Dto.RemoteControlStatusOutput(
            CanEnable: _remoteController.CanEnable,
            IsEnabled: _remoteController.IsEnabled,
            IsConnected: _remoteController.Connected,
            PausedUntil: _remoteController.PausedUntil,
            IsRegistering: _remoteControllerRegistration.IsRegistering,
            IsRegisteringFaulted: registrationTask?.IsFaulted ?? false,
            IsRegisteringCompleted: registrationTask?.IsCompleted ?? false,
            RegistrationUrl: _remoteControllerRegistration.RegistrationUrl
        );
    }

    private bool HasSubscribers(SubscriptionService key)
        => _subscribers.Any(c => c.Value.ContainsKey(key));

    /// <summary>
    /// Starts the loop that sends system status snapshots, if it is not already running.
    /// The loop stops when there are no more subscribers.
    /// </summary>
    private void EnsureSystemStatusLoop()
    {
        if (Interlocked.CompareExchange(ref _systemStatusLoopRunning, 1, 0) != 0)
            return;

        Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(_systemStatusService.Interval).ConfigureAwait(false);
                    ClearClosed();
                    if (!HasSubscribers(SubscriptionService.SystemStatus))
                        break;

                    await SendAsync(SubscriptionService.SystemStatus).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "WebsocketSystemStatusLoopFailed", ex, "System status loop failed");
            }
            finally
            {
                Interlocked.Exchange(ref _systemStatusLoopRunning, 0);
            }

            // A subscriber may have been added after the last check, but before the flag was cleared
            if (HasSubscribers(SubscriptionService.SystemStatus))
                EnsureSystemStatusLoop();
        });
    }

    private ArraySegment<byte> GetBytes<T>(T Data)
    {
        return new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(Data, _jsonOptions));
    }

    private Task SendRequestReplyAsync<T>(WebSocket socket, string id, string? service, string message, bool success, T? data = default)
        => socket.SendAsync(GetBytes(new WebSocketReply(APIVersion, id, service, message, success, data)), WebSocketMessageType.Text, true, CancellationToken.None);

    private Task SendRequestSuccessReplyAsync(WebSocket socket, WebSocketRequest req, string message = "OK")
        => SendRequestSuccessReplyAsync<object?>(socket, req, message, null);

    private Task SendRequestSuccessReplyAsync<T>(WebSocket socket, WebSocketRequest req, string message = "OK", T? data = default)
        => socket.SendAsync(GetBytes(new WebSocketReply(APIVersion, req.Id, req.Service, message, true, data)), WebSocketMessageType.Text, true, CancellationToken.None);

    private Task SendRequestFailureReplyAsync(WebSocket socket, WebSocketRequest req, string message)
        => SendRequestFailureReplyAsync<object>(socket, req, message, null);

    private Task SendRequestFailureReplyAsync<T>(WebSocket socket, WebSocketRequest req, string message, T? data = default)
        => socket.SendAsync(GetBytes(new WebSocketReply(APIVersion, req.Id, req.Service, message, false, data)), WebSocketMessageType.Text, true, CancellationToken.None);

    private async Task SendTaskCompletedAsync(long taskId, IEnumerable<WebSocket> connections)
    {
        var task = _taskQueueService.GetTaskInfo(taskId);
        if (task == null)
        {
            Log.WriteWarningMessage(LOGTAG, "WebsocketTaskNotFound", null, $"Task with ID {taskId} not found for completion notification.");
            return;
        }
        await SendDataAsync(SubscriptionService.TaskCompleted, task, connections);
    }


    private async Task SendAsync(SubscriptionService key, IEnumerable<WebSocket> connections)
    {
        // Avoid generating data for subscriptions that are not active
        if (!_subscribers.Any(c => c.Value.ContainsKey(key)))
            return;

        switch (key)
        {
            case SubscriptionService.LegacyStatus:
                await SendDataAsync(SubscriptionService.LegacyStatus, _statusService.GetStatus(), connections);
                break;
            case SubscriptionService.ServerSettings:
                await SendDataAsync(SubscriptionService.ServerSettings, _settingsService.GetSettingsMasked(), connections);
                break;
            case SubscriptionService.BackupList:
                var targets = connections.ToHashSet();
                await Task.WhenAll(
                    _subscribers
                        .Where(c => targets.Contains(c.Key))
                        .Select(c =>
                        {
                            var found = c.Value.TryGetValue(SubscriptionService.BackupList, out var order);
                            return (c.Key, found, order);
                        })
                        .Where(c => c.found)
                        .GroupBy(c => (c.order, restricted: IsRestricted(c.Key)))
                        .Select(c =>
                        {
                            var list = _backupListService.List(c.Key.order);
                            return SendDataAsync(SubscriptionService.BackupList, c.Key.restricted ? RestrictedAccess.RedactAll(list) : list, c.Select(x => x.Key));
                        })
                );
                break;
            case SubscriptionService.Notifications:
                await SendDataAsync(SubscriptionService.Notifications, _notificationService.GetNotifications(), connections);
                break;
            case SubscriptionService.TaskQueue:
                await SendDataAsync(SubscriptionService.TaskQueue, _taskQueueService.GetTaskQueue(), connections);
                break;
            case SubscriptionService.TaskCompleted:
                // This event is sent when a task completes, so we do not send initial data
                break;
            case SubscriptionService.Progress:
                // Progress updates are sent via the event system, so we cannot send information in advance
                break;
            case SubscriptionService.RemoteControl:
                await SendDataAsync(SubscriptionService.RemoteControl, GetRemoteControlStatus(), connections);
                break;
            case SubscriptionService.SystemStatus:
                await SendDataAsync(SubscriptionService.SystemStatus, _systemStatusService.GetSystemStatus(), connections);
                break;
            default:
                Log.WriteWarningMessage(LOGTAG, "WebsocketUnknownSubscription", null, $"Unknown subscription service: {key}");
                break;
        }
    }

    private async Task SendDataAsync<T>(SubscriptionService key, T? data, IEnumerable<WebSocket> connections)
    {
        try
        {
            // Legacy clients expect the status to be sent as a simple string, not wrapped in an event message
            var bytes = key == SubscriptionService.LegacyStatus
                ? GetBytes(data)
                : GetBytes(new WebsocketEventMessage<T>(key.ToString().ToLowerInvariant(), APIVersion, data));

            await Task.WhenAll(
                connections
                    .Where(c => c.State == WebSocketState.Open)
                    .Where(c => _subscribers.TryGetValue(c, out var subscribed) && subscribed.ContainsKey(key))
                    .Select(c => c.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None))
            ).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.WriteErrorMessage(LOGTAG, "WebsockSendFailure", ex, $"Failed to send websocket message");
        }
    }

    public Task SendAsync(SubscriptionService key) => SendAsync(key, GetConnections());

    public async Task HandleClientMessageAsync(WebSocket socket, string messagestr)
    {
        WebSocketRequest? message;
        try
        {
            message = JsonSerializer.Deserialize<WebSocketRequest>(messagestr, _jsonOptions);
        }
        catch (Exception ex)
        {
            Log.WriteErrorMessage(LOGTAG, "WebsocketDeserializationError", ex, $"Failed to deserialize websocket message");
            await SendRequestReplyAsync<object>(socket, "", null, "Invalid message format", false);
            return;
        }

        if (message == null)
            return;

        if (message.Version != APIVersion)
        {
            await SendRequestFailureReplyAsync(socket, message, "Unsupported API version");
            return;
        }

        switch (message.Action)
        {
            case "status":
                await SendRequestReplyAsync(socket, message.Id, message.Service, "Status request received", true, _statusService.GetStatus());
                return;
            case "ping":
                await SendRequestSuccessReplyAsync(socket, message, "pong");
                return;
            case "auth":
                await SendRequestSuccessReplyAsync(socket, message, "Already authenticated");
                return;
            case "sub":
            case "unsub":
                {
                    if (!Enum.TryParse<SubscriptionService>(message.Service, true, out var serviceEnum))
                    {
                        await SendRequestFailureReplyAsync(socket, message, "Unknown subscription service");
                        return;
                    }

                    if (IsRestricted(socket) && !RestrictedServices.Contains(serviceEnum))
                    {
                        await SendRequestFailureReplyAsync(socket, message, "This login is not allowed to subscribe to this service");
                        return;
                    }

                    _subscribers.TryAdd(socket, new ConcurrentDictionary<SubscriptionService, string>());
                    if (_subscribers.TryGetValue(socket, out var subscribed))
                    {
                        if (message.Action == "sub")
                        {
                            var config = "";
                            try
                            {
                                var msg = JsonSerializer.Deserialize<WebSocketRequest<string>>(messagestr, _jsonOptions);
                                config = msg?.Data ?? "";
                            }
                            catch
                            {
                            }

                            subscribed.AddOrUpdate(serviceEnum, config, (key, oldValue) => config);
                            await SendRequestSuccessReplyAsync<object>(socket, message, "Subscribed successfully");
                            await SendAsync(serviceEnum, [socket]);
                            if (serviceEnum == SubscriptionService.SystemStatus)
                                EnsureSystemStatusLoop();
                        }
                        else if (message.Action == "unsub")
                        {
                            subscribed.TryRemove(serviceEnum, out _);
                            await SendRequestSuccessReplyAsync<object>(socket, message, "Unsubscribed successfully");
                        }
                    }

                    return;
                }

            default:
                {
                    Log.WriteWarningMessage(LOGTAG, "WebsocketUnknownAction", null, $"Unknown websocket action: {message.Action}");
                    await SendRequestFailureReplyAsync(socket, message, "Unknown action");
                    return;
                }
        }
    }
}