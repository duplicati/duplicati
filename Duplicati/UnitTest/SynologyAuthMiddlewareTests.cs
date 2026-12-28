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
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the Synology DSM authentication middleware against scripts that stand in for the DSM CGI programs
/// </summary>
[TestFixture]
[Category("Authentication")]
[Platform(Exclude = "Win", Reason = "The DSM CGI programs are replaced by shell scripts")]
public class SynologyAuthMiddlewareTests
{
    /// <summary>The login id cookie the scripts accept</summary>
    private const string LoginId = "session-1";
    /// <summary>The XSRF token the scripts hand out and accept</summary>
    private const string ValidToken = "token-1";

    /// <summary>The folder holding the scripts</summary>
    private string m_folder = null!;
    /// <summary>The file the authenticate script adds a line to on each call</summary>
    private string m_authenticateCalls = null!;
    /// <summary>The cache of the middleware</summary>
    private MemoryCache m_cache = null!;
    /// <summary>The middleware being tested</summary>
    private SynologyDsmAuthMiddleware m_middleware = null!;

    [SetUp]
    public void SetUp()
    {
        m_folder = Path.Combine(Path.GetTempPath(), "duplicati-syno-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(m_folder);
        m_authenticateCalls = Path.Combine(m_folder, "authenticate-calls");

        // Like DSM, the login program gives the token of the session to whoever holds the cookie
        var loginCgi = WriteScript("login.cgi",
            $"[ \"$HTTP_COOKIE\" = \"id={LoginId}\" ] || exit 1\n" +
            $"echo '{{\"SynoToken\":\"{ValidToken}\"}}'\n");

        // Like DSM, the authenticate program wants both the cookie and the token
        var authenticateCgi = WriteScript("authenticate.cgi",
            $"echo call >> '{m_authenticateCalls}'\n" +
            $"[ \"$HTTP_COOKIE\" = \"id={LoginId}\" ] || exit 1\n" +
            $"[ \"$HTTP_X_SYNO_TOKEN\" = \"{ValidToken}\" ] || exit 1\n" +
            "echo admin\n");

        m_cache = new MemoryCache(new MemoryCacheOptions());
        m_middleware = new SynologyDsmAuthMiddleware(
            ctx =>
            {
                ctx.Items["reached"] = true;
                return Task.CompletedTask;
            },
            m_cache,
            new SynologyDsmAuthOptions
            {
                LoginCgi = loginCgi,
                AuthenticateCgi = authenticateCgi,
                ForcedUsername = null,
                AdminOnly = false,
                TrustXRealHeaders = false
            });
    }

    [TearDown]
    public void TearDown()
    {
        m_cache.Dispose();
        try { Directory.Delete(m_folder, true); }
        catch { }
    }

    /// <summary>
    /// Writes an executable shell script to the test folder
    /// </summary>
    /// <param name="name">The name of the script</param>
    /// <param name="body">The commands of the script</param>
    /// <returns>The path of the script</returns>
    private string WriteScript(string name, string body)
    {
        var path = Path.Combine(m_folder, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// Sends a request through the middleware. All requests come from the same address and port,
    /// which is the case the login cache is keyed on.
    /// </summary>
    /// <param name="method">The HTTP method</param>
    /// <param name="path">The request path</param>
    /// <param name="loginId">The login id cookie, or <c>null</c> to send none</param>
    /// <param name="headerToken">The XSRF token to send as a header, or <c>null</c> to send none</param>
    /// <param name="queryToken">The XSRF token to send in the query, or <c>null</c> to send none</param>
    /// <returns>Whether the request got past the middleware, and the status code</returns>
    private async Task<(bool Reached, int Status)> SendAsync(string method, string path, string? loginId, string? headerToken, string? queryToken)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        ctx.Connection.RemotePort = 50000;
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.Host = new HostString("nas.example");
        if (loginId != null)
            ctx.Request.Headers.Cookie = "id=" + loginId;
        if (headerToken != null)
            ctx.Request.Headers["X-Syno-Token"] = headerToken;
        if (queryToken != null)
            ctx.Request.QueryString = new QueryString("?SynoToken=" + Uri.EscapeDataString(queryToken));

        await m_middleware.InvokeAsync(ctx).ConfigureAwait(false);
        return (ctx.Items.ContainsKey("reached"), ctx.Response.StatusCode);
    }

    /// <summary>
    /// Gets the number of times the authenticate script has run
    /// </summary>
    private int AuthenticateCalls
        => File.Exists(m_authenticateCalls) ? File.ReadAllLines(m_authenticateCalls).Length : 0;

    [Test]
    public void DefaultProtectedPrefixesCoverApiNotificationsAndMcp()
    {
        Assert.That(
            SynologyDsmAuthOptions.DefaultProtectedPathPrefixes.Split(','),
            Is.EquivalentTo(new[] { "/api", "/notifications", "/mcp" }));

        if (Environment.GetEnvironmentVariable("SYNO_PROTECT_PREFIXES") == null)
            Assert.That(new SynologyDsmAuthOptions().ProtectedPathPrefixes, Does.Contain("/mcp"));
    }

    [Test]
    public async Task StaticContentIsServedWithTheCookieAlone()
    {
        var first = await SendAsync("GET", "/index.html", LoginId, null, null);
        Assert.That(first.Reached, Is.True, "Static content with a valid cookie must be served");

        // The second request is answered from the cache of the login id
        var calls = AuthenticateCalls;
        var second = await SendAsync("GET", "/main.js", LoginId, null, null);
        Assert.That(second.Reached, Is.True);
        Assert.That(AuthenticateCalls, Is.EqualTo(calls));

        var noCookie = await SendAsync("GET", "/index.html", null, null, null);
        Assert.That(noCookie.Reached, Is.False, "Static content without a cookie must be refused");
        var wrongCookie = await SendAsync("GET", "/index.html", "other-session", null, null);
        Assert.That(wrongCookie.Reached, Is.False, "Static content with an unknown cookie must be refused");
    }

    [TestCase("POST", "/api/v1/backups")]
    [TestCase("GET", "/api/v1/backups")]
    [TestCase("GET", "/notifications")]
    [TestCase("GET", "/mcp")]
    [TestCase("POST", "/mcp")]
    public async Task ProtectedPathWithoutTokenIsRefusedAfterStaticContent(string method, string path)
    {
        // Loading static content authenticates the cookie with a token the caller never saw
        var page = await SendAsync("GET", "/index.html", LoginId, null, null);
        Assert.That(page.Reached, Is.True);

        var result = await SendAsync(method, path, LoginId, null, null);
        Assert.That(result.Reached, Is.False, $"{method} {path} without a token must not get past the XSRF check");
        Assert.That(result.Status, Is.EqualTo(StatusCodes.Status401Unauthorized));
    }

    [Test]
    public async Task ProtectedPathWithoutTokenIsRefusedOnAnEmptyCache()
    {
        foreach (var path in new[] { "/api/v1/backups", "/notifications", "/mcp" })
        {
            var result = await SendAsync("GET", path, LoginId, null, null);
            Assert.That(result.Reached, Is.False, $"GET {path} without a token must be refused");
        }
    }

    [Test]
    public async Task ProtectedPathWithTokenIsAcceptedAndCached()
    {
        var first = await SendAsync("POST", "/api/v1/backups", LoginId, ValidToken, null);
        Assert.That(first.Reached, Is.True, "A valid token in the header must be accepted");
        Assert.That(AuthenticateCalls, Is.EqualTo(1));

        var second = await SendAsync("POST", "/api/v1/backups", LoginId, ValidToken, null);
        Assert.That(second.Reached, Is.True);
        Assert.That(AuthenticateCalls, Is.EqualTo(1), "The second request must be answered from the cache");

        var query = await SendAsync("GET", "/notifications", LoginId, null, ValidToken);
        Assert.That(query.Reached, Is.True, "A valid token in the query must be accepted");

        // The cached login is for that token only
        var wrongToken = await SendAsync("POST", "/api/v1/backups", LoginId, "token-2", null);
        Assert.That(wrongToken.Reached, Is.False, "Another token must not be accepted");
        var noToken = await SendAsync("POST", "/api/v1/backups", LoginId, null, null);
        Assert.That(noToken.Reached, Is.False, "A request without a token must not be accepted");
    }
}
