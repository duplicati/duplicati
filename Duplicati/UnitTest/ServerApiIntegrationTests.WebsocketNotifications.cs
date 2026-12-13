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
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Server;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;
using ServerProgram = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// Integration tests verifying that the <c>/notifications</c> WebSocket middleware enforces
/// hostname and origin checks on live upgrade requests.
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    [Category("Websocket")]
    public async Task NotificationsWebsocketEnforcesOriginAndHostnameGuards_Async()
    {
        const string allowedCorsOrigin = "https://ui.example.com";

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var address = httpClient.BaseAddress!;
            var wsUri = new Uri($"ws://{address.Authority}/notifications");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // Foreign origin is refused at handshake with 403 Forbidden even when authenticated
            using (var badOriginWs = new ClientWebSocket())
            {
                badOriginWs.Options.CollectHttpResponseDetails = true;
                badOriginWs.Options.SetRequestHeader("Authorization", httpClient.DefaultRequestHeaders.Authorization!.ToString());
                badOriginWs.Options.SetRequestHeader("Origin", "https://evil.example.com");
                Assert.ThrowsAsync<WebSocketException>(() => badOriginWs.ConnectAsync(wsUri, cts.Token));
                Assert.That(badOriginWs.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // Disallowed Host header is refused at handshake with 403 Forbidden
            using (var badHostWs = new ClientWebSocket())
            {
                badHostWs.Options.CollectHttpResponseDetails = true;
                badHostWs.Options.SetRequestHeader("Host", "evil.example.com");
                Assert.ThrowsAsync<WebSocketException>(() => badHostWs.ConnectAsync(wsUri, cts.Token));
                Assert.That(badHostWs.HttpStatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // An origin behind a reverse proxy that replaces the Host header and reports the public host name is accepted
            using (var forwardedHostWs = new ClientWebSocket())
            {
                forwardedHostWs.Options.SetRequestHeader("Origin", "https://backup.example.com");
                forwardedHostWs.Options.SetRequestHeader("X-Forwarded-Host", "backup.example.com");
                await forwardedHostWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
                Assert.That(forwardedHostWs.State, Is.EqualTo(WebSocketState.Open));
                await forwardedHostWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }

            // Same-host origin is accepted
            using (var sameOriginWs = new ClientWebSocket())
            {
                sameOriginWs.Options.SetRequestHeader("Origin", $"http://{address.Authority}");
                await sameOriginWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
                Assert.That(sameOriginWs.State, Is.EqualTo(WebSocketState.Open));
                await sameOriginWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }

            // Configured CORS origin (--webservice-cors-origins) is accepted
            using (var corsOriginWs = new ClientWebSocket())
            {
                corsOriginWs.Options.SetRequestHeader("Origin", allowedCorsOrigin);
                await corsOriginWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
                Assert.That(corsOriginWs.State, Is.EqualTo(WebSocketState.Open));
                await corsOriginWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }

            // Non-browser client without Origin header is accepted
            using (var noOriginWs = new ClientWebSocket())
            {
                await noOriginWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
                Assert.That(noOriginWs.State, Is.EqualTo(WebSocketState.Open));
                await noOriginWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }
        }, null, "127.0.0.1", [$"--{WebServerLoader.OPTION_WEBSERVICE_CORS_ORIGINS}={allowedCorsOrigin}"]).ConfigureAwait(false);
    }

    /// <summary>
    /// Logging out revokes the token family of the login, which closes the websockets that were
    /// opened with that login, but not the websockets of another login
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("Websocket")]
    public async Task NotificationsWebsocketIsClosedWhenItsLoginIsRevoked_Async()
    {
        await WithAuthenticatedServerAsync(async otherLoginClient =>
        {
            var address = otherLoginClient.BaseAddress!;
            var wsUri = new Uri($"ws://{address.Authority}/notifications");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // The login that is revoked; the client keeps the refresh token cookie that the logout needs
            using var httpClient = new HttpClient { BaseAddress = address };
            var login = await httpClient.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions, cts.Token).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var tokens = (await login.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions, cts.Token).ConfigureAwait(false))!;
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);

            // A websocket that is authenticated by the upgrade request, as a client that is not a browser does
            using var headerWs = new ClientWebSocket();
            headerWs.Options.SetRequestHeader("Authorization", $"Bearer {tokens.AccessToken}");
            await headerWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);

            // A websocket that is authenticated with a websocket token, as a browser does
            var issued = await httpClient.PostAsync("/api/v1/auth/issuetoken/websocket", null, cts.Token).ConfigureAwait(false);
            issued.EnsureSuccessStatusCode();
            var socketToken = (await issued.Content.ReadFromJsonAsync<SingleOperationTokenOutputDto>(JsonOptions, cts.Token).ConfigureAwait(false))!.Token;
            using var tokenWs = new ClientWebSocket();
            await tokenWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
            await AuthenticateWebsocketAsync(tokenWs, socketToken, cts.Token).ConfigureAwait(false);

            // A websocket that is authenticated with the access token itself
            using var accessTokenWs = new ClientWebSocket();
            await accessTokenWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
            await AuthenticateWebsocketAsync(accessTokenWs, tokens.AccessToken, cts.Token).ConfigureAwait(false);

            // A websocket of another login, which is not revoked
            var otherIssued = await otherLoginClient.PostAsync("/api/v1/auth/issuetoken/websocket", null, cts.Token).ConfigureAwait(false);
            otherIssued.EnsureSuccessStatusCode();
            var otherSocketToken = (await otherIssued.Content.ReadFromJsonAsync<SingleOperationTokenOutputDto>(JsonOptions, cts.Token).ConfigureAwait(false))!.Token;
            using var otherWs = new ClientWebSocket();
            await otherWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
            await AuthenticateWebsocketAsync(otherWs, otherSocketToken, cts.Token).ConfigureAwait(false);

            var logout = await httpClient.PostAsJsonAsync("/api/v1/auth/refresh/logout", new { nonce = tokens.RefreshNonce }, JsonOptions, cts.Token).ConfigureAwait(false);
            logout.EnsureSuccessStatusCode();

            foreach (var revokedWs in new[] { headerWs, tokenWs, accessTokenWs })
                Assert.That(await ReadWebsocketCloseStatusAsync(revokedWs, cts.Token).ConfigureAwait(false), Is.EqualTo((WebSocketCloseStatus)4401));

            // The websocket token issued before the logout no longer opens a websocket
            using var lateWs = new ClientWebSocket();
            await lateWs.ConnectAsync(wsUri, cts.Token).ConfigureAwait(false);
            await SendWebsocketTextAsync(lateWs, JsonSerializer.Serialize(new { Version = 1, Token = socketToken }), cts.Token).ConfigureAwait(false);
            Assert.That(await ReadWebsocketCloseStatusAsync(lateWs, cts.Token).ConfigureAwait(false), Is.EqualTo((WebSocketCloseStatus)4401));

            // The websocket of the other login still answers
            await SendWebsocketTextAsync(otherWs, JsonSerializer.Serialize(new { Version = 1, Id = "after-logout", Action = "ping" }), cts.Token).ConfigureAwait(false);
            using var pong = await ReadWebsocketReplyAsync(otherWs, cts.Token).ConfigureAwait(false);
            Assert.That(GetWebsocketProperty(pong.RootElement, "Id")?.GetString(), Is.EqualTo("after-logout"));
            Assert.That(GetWebsocketProperty(pong.RootElement, "Success")?.GetBoolean(), Is.True);
            Assert.That(otherWs.State, Is.EqualTo(WebSocketState.Open));
            await otherWs.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// An open websocket does not hold up the server when it stops, also if the client has not
    /// authenticated yet, or does not answer the close message
    /// </summary>
    /// <param name="authenticated">Whether the websocket is authenticated</param>
    /// <param name="answersClose">Whether the client answers the close message of the server</param>
    [Test]
    [Category("Integration")]
    [Category("Websocket")]
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public async Task AnOpenWebsocketDoesNotHoldUpTheServerStop_Async(bool authenticated, bool answersClose)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var socket = new ClientWebSocket();
            if (authenticated)
                socket.Options.SetRequestHeader("Authorization", httpClient.DefaultRequestHeaders.Authorization!.ToString());
            await socket.ConnectAsync(new Uri($"ws://{httpClient.BaseAddress!.Authority}/notifications"), cts.Token).ConfigureAwait(false);

            // The server waits for the messages of the client after the first status is sent
            if (authenticated)
                await socket.ReceiveAsync(new ArraySegment<byte>(new byte[64 * 1024]), cts.Token).ConfigureAwait(false);

            // Without this limit, the web server waits 30 seconds for the open connections
            var stopped = ServerProgram.DuplicatiWebserver!.StopAsync().WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            if (answersClose)
            {
                Assert.That(await ReadWebsocketCloseStatusAsync(socket, cts.Token).ConfigureAwait(false), Is.EqualTo(WebSocketCloseStatus.EndpointUnavailable));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token).ConfigureAwait(false);
            }

            await stopped.ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Authenticates a websocket by sending a token as the first message
    /// </summary>
    private static async Task AuthenticateWebsocketAsync(ClientWebSocket socket, string token, CancellationToken cancellationToken)
    {
        await SendWebsocketTextAsync(socket, JsonSerializer.Serialize(new { Version = 1, Token = token }), cancellationToken).ConfigureAwait(false);
        using var reply = await ReadWebsocketReplyAsync(socket, cancellationToken).ConfigureAwait(false);
        Assert.That(GetWebsocketProperty(reply.RootElement, "Success")?.GetBoolean(), Is.True, reply.RootElement.GetRawText());
    }

    /// <summary>
    /// Gets a property of a websocket message, regardless of the casing the server writes it with
    /// </summary>
    private static JsonElement? GetWebsocketProperty(JsonElement message, string name)
    {
        if (message.ValueKind == JsonValueKind.Object)
            foreach (var property in message.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;

        return null;
    }

    private static Task SendWebsocketTextAsync(ClientWebSocket socket, string message, CancellationToken cancellationToken)
        => socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancellationToken);

    /// <summary>
    /// Reads websocket messages until a reply to a request arrives, skipping events
    /// </summary>
    private static async Task<JsonDocument> ReadWebsocketReplyAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var count = 0;
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    Assert.Fail($"The websocket was closed with {(int?)result.CloseStatus}: {result.CloseStatusDescription}");
                count += result.Count;
            } while (!result.EndOfMessage);

            var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (GetWebsocketProperty(document.RootElement, "Success") != null)
                return document;

            document.Dispose();
        }
    }

    /// <summary>
    /// Reads websocket messages until the server closes the websocket
    /// </summary>
    private static async Task<WebSocketCloseStatus?> ReadWebsocketCloseStatusAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return result.CloseStatus;
        }
    }
}
