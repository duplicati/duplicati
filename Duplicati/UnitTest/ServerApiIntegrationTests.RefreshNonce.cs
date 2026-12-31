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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// A browser stores the cookie of a refresh even when the page that asked is gone before it
    /// read the answer, such as when the page is reloaded while it loads. The next page then has
    /// the new token and the nonce from before. The server refused that pair, and the user was
    /// back on the login page after pressing reload twice. It is the same lost answer as a token
    /// that is one step behind, so it is accepted for as long.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ARefreshCookieThatArrivedWithoutItsNonceIsAccepted_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };

            static string RefreshCookie(HttpResponseMessage response)
                => response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("RefreshToken_", StringComparison.Ordinal) && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)).Split(';')[0];

            async Task<HttpResponseMessage> RefreshAsync(string cookie, string? nonce)
            {
                using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { nonce }) };
                refresh.Headers.Add("Cookie", cookie);
                return await client.SendAsync(refresh).ConfigureAwait(false);
            }

            var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var firstCookie = RefreshCookie(login);
            var firstNonce = (await login.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false))!.RefreshNonce;

            // The page asks for a new token and is closed: the cookie is stored, the nonce is not
            var lost = await RefreshAsync(firstCookie, firstNonce).ConfigureAwait(false);
            lost.EnsureSuccessStatusCode();
            var secondCookie = RefreshCookie(lost);
            Assert.That(secondCookie, Is.Not.EqualTo(firstCookie));

            // A nonce the client never had does not work with the new cookie, and does not end the login
            Assert.That((await RefreshAsync(secondCookie, "not-the-nonce").ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            // The next page has the new cookie and the nonce from before
            var recovered = await RefreshAsync(secondCookie, firstNonce).ConfigureAwait(false);
            Assert.That(recovered.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The new cookie with the nonce from before should be accepted");

            // The same can happen again before the page gets a nonce
            var thirdCookie = RefreshCookie(recovered);
            var recoveredAgain = await RefreshAsync(thirdCookie, firstNonce).ConfigureAwait(false);
            Assert.That(recoveredAgain.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The nonce the client still has should be accepted until it gets a new one");

            // From then on the pair the client was given is the one that works
            var lastCookie = RefreshCookie(recoveredAgain);
            var lastNonce = (await recoveredAgain.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false))!.RefreshNonce;
            Assert.That((await RefreshAsync(lastCookie, lastNonce).ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }).ConfigureAwait(false);
    }
}
