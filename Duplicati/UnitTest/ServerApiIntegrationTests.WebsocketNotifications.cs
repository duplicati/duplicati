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
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Server;
using NUnit.Framework;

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
}
