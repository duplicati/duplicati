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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.RemoteControl;
using Duplicati.WebserverCore.Middlewares;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the checks on values that come from outside the server: the path prefix from a reverse proxy,
/// the endpoints of the remote control, and repeated remote control commands
/// </summary>
[TestFixture]
[Category("RemoteControl")]
public class SecurityHardeningTests
{
    private const string IndexPage = "<html><head><base href=\"/ngclient/\"></head><body></body></html>";

    [TestCase("/duplicati", "/duplicati")]
    [TestCase("/apps/duplicati/", "/apps/duplicati/")]
    [TestCase(" /a-b/c_d.e~f ", "/a-b/c_d.e~f")]
    [TestCase(null, "")]
    [TestCase("", "")]
    [TestCase("duplicati", "")]
    [TestCase("//attacker.example/x/", "")]
    [TestCase("/\\attacker.example/x/", "")]
    [TestCase("https://attacker.example/x/", "")]
    [TestCase("\"><script>alert(1)</script>/x/", "")]
    [TestCase("/x\"><script>alert(1)</script>", "")]
    [TestCase("/x y", "")]
    [TestCase("/x?y=z", "")]
    [TestCase("/x;Domain=example.com", "")]
    public void ForwardedPrefixIsAPlainAbsolutePath(string? prefix, string expected)
    {
        Assert.That(StaticFilesExtensions.SanitizeForwardedPrefix(prefix), Is.EqualTo(expected));
    }

    [Test]
    public void IndexPageGetsThePrefix()
    {
        var result = StaticFilesExtensions.PatchIndexContent(IndexPage, "/duplicati", "", false, null);

        Assert.That(result, Does.Contain("<meta name=\"duplicati-proxy-config\" content=\"/duplicati/\"/>"));
        Assert.That(result, Does.Contain("<base href=\"/duplicati/ngclient/\">"));
    }

    [Test]
    public void IndexPageEncodesTheValuesItIsGiven()
    {
        // The values are sanitized before they get here; the encoding is the second line of defense
        var result = StaticFilesExtensions.PatchIndexContent(IndexPage, "/x\"><script>alert(1)</script>", "/y\"><script>alert(2)</script>", false, ("a\"b", "c<d"));

        Assert.That(result, Does.Not.Contain("<script>"));
        Assert.That(result, Does.Contain("&lt;script&gt;alert(1)"));
        Assert.That(result, Does.Contain("&lt;script&gt;alert(2)"));
        Assert.That(result, Does.Contain("data-header-name=\"a&quot;b\""));
        Assert.That(result, Does.Contain("data-query-name=\"c&lt;d\""));
    }

    [TestCase("https://example.com/register", true)]
    [TestCase("wss://example.com/ws", true)]
    [TestCase("http://localhost:8080/register", true)]
    [TestCase("ws://127.0.0.1:8080/ws", true)]
    [TestCase("http://[::1]:8080/register", true)]
    [TestCase("http://example.com/register", false)]
    [TestCase("ws://example.com/ws", false)]
    [TestCase("http://localhost.example.com/register", false)]
    [TestCase("ftp://example.com/x", false)]
    [TestCase("file:///etc/passwd", false)]
    [TestCase("/register", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void RemoteEndpointsNeedTls(string? url, bool expected)
    {
        Assert.That(RemoteEndpointValidator.IsSecure(url), Is.EqualTo(expected));
    }

    [Test]
    public void ClaimedDataWithUnprotectedEndpointIsRefused()
    {
        var good = new ClaimedClientData("jwt", "wss://example.com/ws", "https://example.com/certs", [], null, null, null);
        Assert.DoesNotThrow(() => RemoteEndpointValidator.RequireSecure(good));

        Assert.Throws<InvalidOperationException>(() => RemoteEndpointValidator.RequireSecure(good with { ServerUrl = "ws://example.com/ws" }));
        Assert.Throws<InvalidOperationException>(() => RemoteEndpointValidator.RequireSecure(good with { CertificateUrl = "http://example.com/certs" }));
    }

    [Test]
    public void RegistrationWithUnprotectedUrlMakesNoRequest()
    {
        var handler = new CountingHandler();
        using var registration = new RegisterForRemote("http://example.com/register", new HttpClient(handler), null, CancellationToken.None);

        Assert.ThrowsAsync<InvalidOperationException>(() => registration.RegisterAsync(1, TimeSpan.FromMilliseconds(1)));
        Assert.That(handler.Requests, Is.EqualTo(0));
    }

    [Test]
    public void RepeatedMessageIdIsRefused()
    {
        var tracker = new SeenMessageTracker(2);

        Assert.That(tracker.TryAdd("a"), Is.True);
        Assert.That(tracker.TryAdd("a"), Is.False);
        Assert.That(tracker.TryAdd("b"), Is.True);
        Assert.That(tracker.TryAdd("a"), Is.False, "Still among the remembered ids");

        // The oldest id is forgotten when the capacity is exceeded
        Assert.That(tracker.TryAdd("c"), Is.True);
        Assert.That(tracker.TryAdd("a"), Is.True);
        Assert.That(tracker.TryAdd("c"), Is.False);
    }

    /// <summary>
    /// A handler that counts the requests and answers none of them
    /// </summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
        }
    }
}
