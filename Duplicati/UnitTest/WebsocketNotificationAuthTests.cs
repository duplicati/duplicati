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
using Duplicati.WebserverCore.Mcp;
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
        public IJWTTokenProvider.TokenFamilyReference? LastTokenFamily { get; private set; }
        public Task AddConnectionAsync(WebSocket newConnection, bool subscribeToLegacyStatus, IJWTTokenProvider.TokenFamilyReference? tokenFamily)
        {
            AddedCount++;
            LastTokenFamily = tokenFamily;
            return Task.CompletedTask;
        }
        public Task CloseConnectionsForTokenFamilyAsync(string userId, string tokenFamilyId) => Task.CompletedTask;
        public Task CloseConnectionsForUserAsync(string userId) => Task.CompletedTask;
        public Task CloseConnectionsForAllTokenFamiliesAsync() => Task.CompletedTask;
    }

    private sealed class StubTokenFamilyStore(bool exists, bool throwWhenMissing) : ITokenFamilyStore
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
        var activeAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: true, throwWhenMissing: true), new PreAuthTokenConfig(new HashSet<string>()));
        var ws1 = new FakeWebSocket();

        await activeAuth.HandleClientMessageAsync(ws1, JsonConvert.SerializeObject(new { Version = 1, Token = activeToken }));
        Assert.That(ws1.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(1));
        // The connection is tied to the token family, so it can be closed when the family is revoked
        Assert.That(accessor.LastTokenFamily, Is.EqualTo(new IJWTTokenProvider.TokenFamilyReference("server", "family-active")));

        // TemporaryFamilyId bypasses store lookup (matching HTTP ValidateAccessTokenAsync)
        var tempToken = provider.CreateAccessToken("server", ((IJWTTokenProvider)provider).TemporaryFamilyId);
        var tempAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false, throwWhenMissing: true), new PreAuthTokenConfig(new HashSet<string>()));
        var ws2 = new FakeWebSocket();

        await tempAuth.HandleClientMessageAsync(ws2, JsonConvert.SerializeObject(new { Version = 1, Token = tempToken }));
        Assert.That(ws2.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(2));
        // A temporary token has no token family to revoke
        Assert.That(accessor.LastTokenFamily, Is.Null);
    }

    [Test]
    public async Task WebsocketTokenIsTiedToTheTokenFamilyItWasIssuedTo()
    {
        var provider = CreateTokenProvider();
        var accessor = new StubWebsocketAccessor();

        // A websocket token issued to a login ties the connection to the token family of that login
        var familyToken = provider.CreateSingleOperationToken("server", "websocket", null, "family-active");
        Assert.That(provider.ReadSingleOperationToken(familyToken).TokenFamilyId, Is.EqualTo("family-active"));
        var activeAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: true, throwWhenMissing: true), new PreAuthTokenConfig(new HashSet<string>()));
        var ws1 = new FakeWebSocket();
        await activeAuth.HandleClientMessageAsync(ws1, JsonConvert.SerializeObject(new { Version = 1, Token = familyToken }));
        Assert.That(ws1.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(1));
        Assert.That(accessor.LastTokenFamily, Is.EqualTo(new IJWTTokenProvider.TokenFamilyReference("server", "family-active")));

        // The token is refused once the login it was issued to has been revoked
        foreach (var throwWhenMissing in new[] { true, false })
        {
            var revokedAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false, throwWhenMissing: throwWhenMissing), new PreAuthTokenConfig(new HashSet<string>()));
            var wsRevoked = new FakeWebSocket();
            await revokedAuth.HandleClientMessageAsync(wsRevoked, JsonConvert.SerializeObject(new { Version = 1, Token = familyToken }));
            Assert.That(wsRevoked.ClosedStatus, Is.EqualTo((WebSocketCloseStatus)4401));
            Assert.That(accessor.AddedCount, Is.EqualTo(1));
        }

        // A websocket token that was not issued to a login with a token family is accepted without one
        var plainToken = provider.CreateSingleOperationToken("web-api", "websocket", null, null);
        Assert.That(provider.ReadSingleOperationToken(plainToken).TokenFamilyId, Is.Null);
        var plainAuth = new WebsocketAuthenticator(new JsonSerializerSettings(), accessor, provider, new StubTokenFamilyStore(exists: false, throwWhenMissing: true), new PreAuthTokenConfig(new HashSet<string>()));
        var ws2 = new FakeWebSocket();
        await plainAuth.HandleClientMessageAsync(ws2, JsonConvert.SerializeObject(new { Version = 1, Token = plainToken }));
        Assert.That(ws2.ClosedStatus, Is.Null);
        Assert.That(accessor.AddedCount, Is.EqualTo(2));
        Assert.That(accessor.LastTokenFamily, Is.Null);

        // A token for another operation does not open a websocket, with or without a token family
        var otherToken = provider.CreateSingleOperationToken("server", "bugreport", "1", "family-active");
        var ws3 = new FakeWebSocket();
        await activeAuth.HandleClientMessageAsync(ws3, JsonConvert.SerializeObject(new { Version = 1, Token = otherToken }));
        Assert.That(ws3.ClosedStatus, Is.EqualTo((WebSocketCloseStatus)4401));
        Assert.That(accessor.AddedCount, Is.EqualTo(2));
    }

    [Test]
    public void RequestGuardChecksHostnameOriginCorsPolicyAndOptionalPreSharedKey()
    {
        var validator = new StubHostnameValidator("localhost");

        // Non-browser client without Origin header is allowed on valid host
        var ctxNoOrigin = new DefaultHttpContext();
        ctxNoOrigin.Request.Host = new HostString("localhost", 8200);
        Assert.That(McpServerSetup.GetRejection(ctxNoOrigin.Request, validator, null, null), Is.Null);

        // Disallowed or empty Host is rejected
        var ctxBadHost = new DefaultHttpContext();
        ctxBadHost.Request.Host = new HostString("evil.example", 8200);
        Assert.That(McpServerSetup.GetRejection(ctxBadHost.Request, validator, null, null), Is.EqualTo("Invalid hostname"));

        var ctxEmptyHost = new DefaultHttpContext();
        ctxEmptyHost.Request.Host = new HostString("");
        Assert.That(McpServerSetup.GetRejection(ctxEmptyHost.Request, validator, null, null), Is.EqualTo("Invalid hostname"));

        // Disallowed Origin is rejected
        var ctxBadOrigin = new DefaultHttpContext();
        ctxBadOrigin.Request.Host = new HostString("localhost", 8200);
        ctxBadOrigin.Request.Headers["Origin"] = "https://evil.example";
        Assert.That(McpServerSetup.GetRejection(ctxBadOrigin.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        // Allowed Origin passes
        var ctxGoodOrigin = new DefaultHttpContext();
        ctxGoodOrigin.Request.Host = new HostString("localhost", 8200);
        ctxGoodOrigin.Request.Headers["Origin"] = "http://localhost:8200";
        Assert.That(McpServerSetup.GetRejection(ctxGoodOrigin.Request, validator, null, null), Is.Null);

        // Non-HTTP(S) schemes must be rejected even when their host is allowed
        var ctxFileLocalhostOrigin = new DefaultHttpContext();
        ctxFileLocalhostOrigin.Request.Host = new HostString("localhost", 8200);
        ctxFileLocalhostOrigin.Request.Headers["Origin"] = "file://localhost/etc/passwd";
        Assert.That(McpServerSetup.GetRejection(ctxFileLocalhostOrigin.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        // Empty, whitespace, "null", file://, and multiple Origin headers containing an evil origin must all be rejected
        var ctxEmptyOrigin = new DefaultHttpContext();
        ctxEmptyOrigin.Request.Host = new HostString("localhost", 8200);
        ctxEmptyOrigin.Request.Headers["Origin"] = "";
        Assert.That(McpServerSetup.GetRejection(ctxEmptyOrigin.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        var ctxWhitespaceOrigin = new DefaultHttpContext();
        ctxWhitespaceOrigin.Request.Host = new HostString("localhost", 8200);
        ctxWhitespaceOrigin.Request.Headers["Origin"] = "   ";
        Assert.That(McpServerSetup.GetRejection(ctxWhitespaceOrigin.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        // Wildcard CORS (--webservice-cors-origins=*) and AllowAnyOrigin() accept HTTP(S) origins,
        // while still rejecting "null" and non-HTTP(S) origins
        var allowAnyCorsPolicy = new CorsPolicyBuilder().AllowAnyOrigin().Build();
        var wildcardCorsPolicy = new CorsPolicyBuilder().WithOrigins("*").Build();

        var ctxAnyOrigin = new DefaultHttpContext();
        ctxAnyOrigin.Request.Host = new HostString("localhost", 8200);
        ctxAnyOrigin.Request.Headers["Origin"] = "https://any.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxAnyOrigin.Request, validator, null, allowAnyCorsPolicy), Is.Null);
        Assert.That(McpServerSetup.GetRejection(ctxAnyOrigin.Request, validator, null, wildcardCorsPolicy), Is.Null);

        var ctxNullOrigin = new DefaultHttpContext();
        ctxNullOrigin.Request.Host = new HostString("localhost", 8200);
        ctxNullOrigin.Request.Headers["Origin"] = "null";
        Assert.That(McpServerSetup.GetRejection(ctxNullOrigin.Request, validator, null, allowAnyCorsPolicy), Is.EqualTo("Invalid origin"));
        Assert.That(McpServerSetup.GetRejection(ctxNullOrigin.Request, validator, null, wildcardCorsPolicy), Is.EqualTo("Invalid origin"));

        var ctxFileOrigin = new DefaultHttpContext();
        ctxFileOrigin.Request.Host = new HostString("localhost", 8200);
        ctxFileOrigin.Request.Headers["Origin"] = "file:///etc/passwd";
        Assert.That(McpServerSetup.GetRejection(ctxFileOrigin.Request, validator, null, allowAnyCorsPolicy), Is.EqualTo("Invalid origin"));
        Assert.That(McpServerSetup.GetRejection(ctxFileOrigin.Request, validator, null, wildcardCorsPolicy), Is.EqualTo("Invalid origin"));
        Assert.That(McpServerSetup.GetRejection(ctxFileLocalhostOrigin.Request, validator, null, allowAnyCorsPolicy), Is.EqualTo("Invalid origin"));
        Assert.That(McpServerSetup.GetRejection(ctxFileLocalhostOrigin.Request, validator, null, wildcardCorsPolicy), Is.EqualTo("Invalid origin"));

        var ctxMultiOrigin = new DefaultHttpContext();
        ctxMultiOrigin.Request.Host = new HostString("localhost", 8200);
        ctxMultiOrigin.Request.Headers["Origin"] = new StringValues(["http://localhost:8200", "https://evil.example"]);
        Assert.That(McpServerSetup.GetRejection(ctxMultiOrigin.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        // Configured CORS origin (--webservice-cors-origins) is allowed even when its host is not in allowed hostnames
        var corsPolicy = new CorsPolicyBuilder().WithOrigins("https://ui.example.com").Build();
        var ctxCorsAllowed = new DefaultHttpContext();
        ctxCorsAllowed.Request.Host = new HostString("localhost", 8200);
        ctxCorsAllowed.Request.Headers["Origin"] = "https://ui.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxCorsAllowed.Request, validator, null, corsPolicy), Is.Null);
        Assert.That(McpServerSetup.GetRejection(ctxCorsAllowed.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        var ctxCorsDenied = new DefaultHttpContext();
        ctxCorsDenied.Request.Host = new HostString("localhost", 8200);
        ctxCorsDenied.Request.Headers["Origin"] = "https://other.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxCorsDenied.Request, validator, null, corsPolicy), Is.EqualTo("Invalid origin"));

        // A reverse proxy that replaces the Host header reports the public host name in X-Forwarded-Host,
        // and an Origin with that host name is accepted
        var ctxForwardedHost = new DefaultHttpContext();
        ctxForwardedHost.Request.Host = new HostString("localhost", 8200);
        ctxForwardedHost.Request.Headers["Origin"] = "https://backup.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.EqualTo("Invalid origin"));
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "backup.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.Null);
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "BACKUP.example.com:8443";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.Null);
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "outer.example.com, backup.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.Null);

        // The forwarded host only vouches for an Origin with the same host name and an HTTP(S) scheme
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "other.example.com";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.EqualTo("Invalid origin"));
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.EqualTo("Invalid origin"));
        ctxForwardedHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "backup.example.com";
        ctxForwardedHost.Request.Headers["Origin"] = "file://backup.example.com/etc/passwd";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedHost.Request, validator, null, null), Is.EqualTo("Invalid origin"));

        // The forwarded host does not replace the check of the Host header
        var ctxForwardedBadHost = new DefaultHttpContext();
        ctxForwardedBadHost.Request.Host = new HostString("evil.example", 8200);
        ctxForwardedBadHost.Request.Headers["Origin"] = "https://evil.example";
        ctxForwardedBadHost.Request.Headers[McpServerSetup.ForwardedHostHeader] = "evil.example";
        Assert.That(McpServerSetup.GetRejection(ctxForwardedBadHost.Request, validator, null, null), Is.EqualTo("Invalid hostname"));

        // When PreSharedKey is configured (Agent mode), missing/wrong key is rejected
        var ctxMissingPsk = new DefaultHttpContext();
        ctxMissingPsk.Request.Host = new HostString("localhost", 8200);
        Assert.That(McpServerSetup.GetRejection(ctxMissingPsk.Request, validator, "secret-psk", null), Is.EqualTo("Invalid PreSharedKey"));

        var ctxWrongPsk = new DefaultHttpContext();
        ctxWrongPsk.Request.Host = new HostString("localhost", 8200);
        ctxWrongPsk.Request.Headers[PreSharedKeyFilter.HeaderName] = "wrong-psk";
        Assert.That(McpServerSetup.GetRejection(ctxWrongPsk.Request, validator, "secret-psk", null), Is.EqualTo("Invalid PreSharedKey"));

        var ctxValidPsk = new DefaultHttpContext();
        ctxValidPsk.Request.Host = new HostString("localhost", 8200);
        ctxValidPsk.Request.Headers[PreSharedKeyFilter.HeaderName] = "secret-psk";
        Assert.That(McpServerSetup.GetRejection(ctxValidPsk.Request, validator, "secret-psk", null), Is.Null);
    }
}
