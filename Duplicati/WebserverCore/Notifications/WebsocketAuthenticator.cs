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
using Duplicati.Library.Logging;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Abstractions.Notifications;
using Duplicati.WebserverCore.Services;
using Newtonsoft.Json;

namespace Duplicati.WebserverCore.Notifications;

public class WebsocketAuthenticator(
    JsonSerializerSettings jsonSettings,
    IWebsocketAccessor websocketAccessor,
    IJWTTokenProvider jWTTokenProvider,
    ITokenFamilyStore tokenFamilyStore,
    PreAuthTokenConfig config) : IWebsocketAuthenticator
{
    private const int APIVersion = 1;
    /// <summary>
    /// The maximum time a client has to authenticate before the connection is closed.
    /// </summary>
    private static readonly TimeSpan MaxAuthTime = TimeSpan.FromMinutes(1);
    private static readonly string LOGTAG = Log.LogTagFromType<WebsocketAuthenticator>();
    private readonly ConcurrentDictionary<WebSocket, DateTime> _connections = new();
    private record WebSocketAuthRequest(int Version, string Token);
    private record WebSocketAuthReply(int Version, string Message, bool Success)
    {
        // For type detection on the client
        public string Type => "auth";
    }

    public async Task AddConnectionAsync(WebSocket newConnection)
    {
        _connections.TryAdd(newConnection, DateTime.UtcNow);
        // Set up a task to clear closed connections after the maximum authentication time plus a small buffer
        var _ = Task.Run(async () =>
        {
            await Task.Delay(MaxAuthTime.Add(TimeSpan.FromSeconds(5)));
            await ClearClosedAsync();
        });

        await HandleClientDataAsync(newConnection);
    }

    private async Task HandleClientDataAsync(WebSocket webSocket, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[1024 * 4];
        var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
        if (result is not null && result.CloseStatus is null)
        {
            var message = Encoding.UTF8.GetString(buffer[..result.Count]);
            await HandleClientMessageAsync(webSocket, message);
        }
    }

    private async Task ClearClosedAsync()
    {
        // Snapshot the connections to avoid modifying the collection while iterating
        var connections = _connections.ToList();

        foreach (var connection in connections)
        {
            if (connection.Key.State != WebSocketState.Open)
            {
                _connections.TryRemove(connection.Key, out _);
                continue;
            }

            if (connection.Value + MaxAuthTime < DateTime.UtcNow)
            {
                Log.WriteVerboseMessage(LOGTAG, "WebsocketConnectionTimeout", $"WebSocket connection timed out after {MaxAuthTime.TotalSeconds} seconds.");
                await connection.Key.CloseAsync((WebSocketCloseStatus)4401, "User is not authenticated!", CancellationToken.None);
                _connections.TryRemove(connection.Key, out _);
                continue;
            }
        }
    }

    private ArraySegment<byte> GetBytes<T>(T Data)
    {
        var json = JsonConvert.SerializeObject(Data, jsonSettings);
        var bytes = Encoding.UTF8.GetBytes(json);
        return new ArraySegment<byte>(bytes);
    }
    private async Task SendRequestReplyAsync(WebSocket socket, string message, bool success)
    {
        var reply = new WebSocketAuthReply(APIVersion, message, success);
        var bytes = GetBytes(reply);
        if (!success)
            await socket.CloseAsync((WebSocketCloseStatus)4401, message, CancellationToken.None);
        else
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);

        _connections.TryRemove(socket, out _);
    }

    public async Task HandleClientMessageAsync(WebSocket socket, string messagestr)
    {
        WebSocketAuthRequest? message = null;
        try
        {
            message = JsonConvert.DeserializeObject<WebSocketAuthRequest>(messagestr, jsonSettings);
        }
        catch (Exception ex)
        {
            Log.WriteVerboseMessage(LOGTAG, "WebsocketDeserializationError", ex, $"Failed to deserialize websocket message");
        }

        if (message == null)
        {
            await SendRequestReplyAsync(socket, "Invalid message format", false);
            return;
        }

        if (message.Version != APIVersion)
        {
            await SendRequestReplyAsync(socket, "Unsupported API version", false);
            return;
        }

        var isValid = false;
        // The token family of the login the connection belongs to, if any,
        // so the connection can be closed when that login is revoked
        IJWTTokenProvider.TokenFamilyReference? tokenFamily = null;
        Exception? exception = null;
        try
        {
            IJWTTokenProvider.SingleOperationToken? singleOperationToken = null;
            try
            {
                singleOperationToken = jWTTokenProvider.ReadSingleOperationToken(message.Token);
            }
            catch
            {
            }

            if (singleOperationToken != null && singleOperationToken.Operation == "websocket")
            {
                // A token issued to a login is only valid while that login is
                if (singleOperationToken.TokenFamilyId == null)
                    isValid = true;
                else
                    tokenFamily = await GetActiveTokenFamilyAsync(singleOperationToken.UserId, singleOperationToken.TokenFamilyId);
            }

            // Validate the token against the allowed tokens
            isValid = isValid || tokenFamily != null || config.AllowedTokens.Contains(message.Token);
            if (!isValid)
            {
                var accessToken = jWTTokenProvider.ReadAccessToken(message.Token);
                if (accessToken != null)
                {
                    if (accessToken.TokenFamilyId == jWTTokenProvider.TemporaryFamilyId)
                        isValid = true;
                    else
                        tokenFamily = await GetActiveTokenFamilyAsync(accessToken.UserId, accessToken.TokenFamilyId);

                    isValid = isValid || tokenFamily != null;
                }
            }
        }
        catch (Exception ex)
        {
            exception = ex;
        }

        if (!isValid)
        {
            Log.WriteVerboseMessage(LOGTAG, "WebsocketInvalidToken", exception, $"WebSocket connection with invalid token");
            await SendRequestReplyAsync(socket, "Invalid token", false);
            return;
        }

        Log.WriteVerboseMessage(LOGTAG, "WebsocketAuthenticated", $"WebSocket connection authenticated with token");
        await SendRequestReplyAsync(socket, "Authenticated successfully", true);
        await websocketAccessor.AddConnectionAsync(socket, false, tokenFamily);
    }

    /// <summary>
    /// Looks up a token family that has not been revoked
    /// </summary>
    /// <param name="userId">The user ID the token family belongs to</param>
    /// <param name="tokenFamilyId">The token family ID</param>
    /// <returns>The token family, or <c>null</c> if it has been revoked</returns>
    private async Task<IJWTTokenProvider.TokenFamilyReference?> GetActiveTokenFamilyAsync(string userId, string tokenFamilyId)
        => await tokenFamilyStore.GetTokenFamilyAsync(userId, tokenFamilyId, CancellationToken.None) != null
            ? new IJWTTokenProvider.TokenFamilyReference(userId, tokenFamilyId)
            : null;
}