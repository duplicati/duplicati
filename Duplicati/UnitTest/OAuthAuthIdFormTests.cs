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

using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The AuthID is sent to the OAuth server as form data as well as in the header, as some firewalls
/// strip the header (#2072)
/// </summary>
[TestFixture]
public class OAuthAuthIdFormTests
{
    /// <summary>
    /// The request the OAuth server got
    /// </summary>
    private sealed record Received(HttpMethod Method, string Url, string? Header, string? Body, string? ContentType);

    /// <summary>
    /// An OAuth server that records the requests and answers with an access token,
    /// or refuses a request without the AuthID in the form when told to, as one behind such a firewall does
    /// </summary>
    private sealed class StubOAuthServer(bool needsForm) : HttpMessageHandler
    {
        public ConcurrentQueue<Received> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue(new Received(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.TryGetValues("X-AuthID", out var values) ? values.First() : null,
                body,
                request.Content?.Headers.ContentType?.MediaType));

            if (needsForm && body?.Contains("authid=") != true)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"No authid in query"}""") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"the-token","expires":3600}""", Encoding.UTF8, "application/json")
            };
        }
    }

    [Test]
    public async Task TheAuthIdIsSentInTheFormAndTheHeaderAsync()
    {
        const string authid = "v2:onedrive:a+b/c=";
        var server = new StubOAuthServer(needsForm: false);
        var client = new OAuthHelperHttpClient(authid, "onedrive", "https://oauth.example.invalid/refresh", new HttpClient(server));

        Assert.That(await client.GetAccessTokenAsync(CancellationToken.None), Is.EqualTo("the-token"));

        var received = server.Requests.Single();
        Assert.Multiple(() =>
        {
            Assert.That(received.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(received.Url, Is.EqualTo("https://oauth.example.invalid/refresh"), "the AuthID is not put in the URL");
            Assert.That(received.ContentType, Is.EqualTo("application/x-www-form-urlencoded"));
            Assert.That(received.Body, Is.EqualTo("authid=" + WebUtility.UrlEncode(authid)));
            Assert.That(received.Header, Is.EqualTo(authid), "the header is still sent, for a server that reads only it");
        });
    }

    [Test]
    public async Task AServerThatDoesNotGetTheHeaderStillGetsTheAuthIdAsync()
    {
        var server = new StubOAuthServer(needsForm: true);
        var client = new OAuthHelperHttpClient("key:secret", "box", "https://oauth.example.invalid/refresh", new HttpClient(server));

        Assert.That(await client.GetAccessTokenAsync(CancellationToken.None), Is.EqualTo("the-token"));
    }
}
