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
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Abstractions.Notifications;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Middlewares;
using Duplicati.WebserverCore.Notifications;
using Duplicati.WebserverCore.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Websocket")]
public class WebsocketNotificationAuthTests
{
    private sealed class FakeWebSocket : WebSocket
    {
        public WebSocketCloseStatus? ClosedStatus { get; private set; }
        public string? ClosedDescription { get; private set; }
        public int SentMessages { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => ClosedStatus;
        public override string? CloseStatusDescription => ClosedDescription;
        public override WebSocketState State => ClosedStatus.HasValue ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            ClosedStatus = closeStatus;
            ClosedDescription = statusDescription;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentMessages++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubWebsocketAccessor : IWebsocketAccessor
    {
        public int AddedCount { get; private set; }
        public Task AddConnectionAsync(WebSocket newConnection, bool isAuthenticated)
        {
            AddedCount++;
            return Task.CompletedTask;
        }
        public Task ClearAllAsync() => Task.CompletedTask;
        public Task Send<T>(T data) => Task.CompletedTask;
        public void AddLegacyStatus(string message) { }
    }

    private sealed class StubTokenFamilyStore(bool exists, bool throwWhenMissing = true) : ITokenFamilyStore
    {
        public Task<ITokenFamilyStore.TokenFamily> CreateTokenFamilyAsync(string userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ITokenFamilyStore.TokenFamily> GetTokenFamilyAsync(string userId, string familyId, CancellationToken ct)
        {
            if (exists)
                return Task.FromResult(new ITokenFamilyStore.TokenFamily(familyId, userId, 1, DateTime.UtcNow));

            if (throwWhenMissing)
                throw new UnauthorizedException("Token family not found");

            return Task.FromResult<ITokenFamilyStore.TokenFamily>(null!);
        }
        public Task<ITokenFamilyStore.TokenFamily> IncrementTokenFamilyAsync(ITokenFamilyStore.TokenFamily tokenFamily, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateAllTokenFamiliesAsync(string userId, CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateAllTokensAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task InvalidateTokenFamilyAsync(string userId, string familyId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubHostnameValidator(string allowedHost) : IHostnameValidator
    {
        public bool IsValidHostname(string hostname)
            => string.Equals(hostname, allowedHost, StringComparison.OrdinalIgnoreCase);
    }

    private static JWTTokenProvider CreateTokenProvider()
    {
        var cfg = JWTConfig.Create();
        return new JWTTokenProvider(() => cfg);
    }

    [Test]
    public async Task RevokedAccessTokenIsRejectedByWebsocketAuthenticator()
    {
        var provider = CreateTokenProvider();
        var token = provider.CreateAccessToken("server", "family-1");
        var accessor = new StubWebsocketAccessor();

        // Real TokenFamilyStore throws UnauthorizedException when family is revoked/missing
        var authThrowing = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false, throwWhenMissing: true), new PreAuthTokenConfig(new HashSet<string>()));
        var wsThrowing = new FakeWebSocket();
        await authThrowing.HandleClientMessageAsync(wsThrowing, JsonConvert.SerializeObject(new { Version = 1, Token = token }));
        Assert.That(wsThrowing.ClosedStatus, Is.EqualTo((WebSocketCloseStatus)4401));
        Assert.That(accessor.AddedCount, Is.EqualTo(0));

        // Also handle a store returning null
        var authNull = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false, throwWhenMissing: false), new PreAuthTokenConfig(new HashSet<string>()));
        var wsNull = new FakeWebSocket();
        await authNull.HandleClientMessageAsync(wsNull, JsonConvert.SerializeObject(new { Version = 1, Token = token }));
        Assert.That(wsNull.ClosedStatus, Is.EqualTo((WebSocketCloseStatus)4401));
        Assert.That(accessor.AddedCount, Is.EqualTo(0));
    }

    [Test]
    public async Task ActiveAndTemporaryAccessTokensAreAcceptedByWebsocketAuthenticator()
    {
        var provider = CreateTokenProvider();
        var activeToken = provider.CreateAccessToken("server", "family-active");
        var accessor = new StubWebsocketAccessor();
        var activeAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: true), new PreAuthTokenConfig(new HashSet<string>()));
        var ws1 = new FakeWebSocket();

        await activeAuth.HandleClientMessageAsync(ws1, JsonConvert.SerializeObject(new { Version = 1, Token = activeToken }));
        Assert.That(ws1.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(1));

        // TemporaryFamilyId bypasses store lookup (matching HTTP ValidateAccessTokenAsync)
        var tempToken = provider.CreateAccessToken("server", ((IJWTTokenProvider)provider).TemporaryFamilyId);
        var tempAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false), new PreAuthTokenConfig(new HashSet<string>()));
        var ws2 = new FakeWebSocket();

        await tempAuth.HandleClientMessageAsync(ws2, JsonConvert.SerializeObject(new { Version = 1, Token = tempToken }));
        Assert.That(ws2.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(2));
    }

    [Test]
    public void WebsocketNotificationGuardChecksHostnameOriginAndOptionalPreSharedKey()
    {
        var validator = new StubHostnameValidator("localhost");
        var previousKey = PreSharedKeyFilter.PreSharedKey;
        try
        {
            PreSharedKeyFilter.PreSharedKey = null;

            // Non-browser client without Origin header is allowed on valid host
            var ctxNoOrigin = new DefaultHttpContext();
            ctxNoOrigin.Request.Host = new HostString("localhost", 8200);
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxNoOrigin, validator), Is.True);

            // Disallowed Host throws InvalidHostnameException
            var ctxBadHost = new DefaultHttpContext();
            ctxBadHost.Request.Host = new HostString("evil.example", 8200);
            Assert.Throws<InvalidHostnameException>(() => WebsocketExtensions.IsRequestAllowed(ctxBadHost, validator));

            // Disallowed Origin is rejected with 403
            var ctxBadOrigin = new DefaultHttpContext();
            ctxBadOrigin.Request.Host = new HostString("localhost", 8200);
            ctxBadOrigin.Request.Headers["Origin"] = "https://evil.example";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxBadOrigin, validator), Is.False);
            Assert.That(ctxBadOrigin.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            // Allowed Origin passes
            var ctxGoodOrigin = new DefaultHttpContext();
            ctxGoodOrigin.Request.Host = new HostString("localhost", 8200);
            ctxGoodOrigin.Request.Headers["Origin"] = "http://localhost:8200";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxGoodOrigin, validator), Is.True);

            // Empty Origin, "null" Origin, and multiple Origin headers containing an evil origin must all return 403
            var ctxEmptyOrigin = new DefaultHttpContext();
            ctxEmptyOrigin.Request.Host = new HostString("localhost", 8200);
            ctxEmptyOrigin.Request.Headers["Origin"] = "";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxEmptyOrigin, validator), Is.False);
            Assert.That(ctxEmptyOrigin.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            var ctxNullOrigin = new DefaultHttpContext();
            ctxNullOrigin.Request.Host = new HostString("localhost", 8200);
            ctxNullOrigin.Request.Headers["Origin"] = "null";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxNullOrigin, validator), Is.False);
            Assert.That(ctxNullOrigin.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            var ctxMultiOrigin = new DefaultHttpContext();
            ctxMultiOrigin.Request.Host = new HostString("localhost", 8200);
            ctxMultiOrigin.Request.Headers["Origin"] = new StringValues(["http://localhost:8200", "https://evil.example"]);
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxMultiOrigin, validator), Is.False);
            Assert.That(ctxMultiOrigin.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            // Configured CORS origin (--webservice-cors-origins) is allowed even when its host is not in allowed hostnames
            var corsPolicy = new CorsPolicyBuilder().WithOrigins("https://ui.example.com").Build();
            var ctxCorsAllowed = new DefaultHttpContext();
            ctxCorsAllowed.Request.Host = new HostString("localhost", 8200);
            ctxCorsAllowed.Request.Headers["Origin"] = "https://ui.example.com";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxCorsAllowed, validator, corsPolicy), Is.True);

            var ctxCorsDenied = new DefaultHttpContext();
            ctxCorsDenied.Request.Host = new HostString("localhost", 8200);
            ctxCorsDenied.Request.Headers["Origin"] = "https://other.example.com";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxCorsDenied, validator, corsPolicy), Is.False);
            Assert.That(ctxCorsDenied.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            // When PreSharedKey is configured (Agent mode), missing/wrong key returns 403
            PreSharedKeyFilter.PreSharedKey = "secret-psk";
            var ctxMissingPsk = new DefaultHttpContext();
            ctxMissingPsk.Request.Host = new HostString("localhost", 8200);
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxMissingPsk, validator), Is.False);
            Assert.That(ctxMissingPsk.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

            var ctxValidPsk = new DefaultHttpContext();
            ctxValidPsk.Request.Host = new HostString("localhost", 8200);
            ctxValidPsk.Request.Headers[PreSharedKeyFilter.HeaderName] = "secret-psk";
            Assert.That(WebsocketExtensions.IsRequestAllowed(ctxValidPsk, validator), Is.True);
        }
        finally
        {
            PreSharedKeyFilter.PreSharedKey = previousKey;
        }
    }
}
