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
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Credentials are not taken from the address of a request, where they end up in logs and the browser history
/// </summary>
public partial class ServerApiIntegrationTests
{
    private const string PreAuthToken = "integration-pre-auth-token";

    private static readonly string[] PreAuthServerArgs = [$"--{WebServerLoader.OPTION_WEBSERVICE_PRE_AUTH_TOKENS}={PreAuthToken}"];

    [Test]
    [Category("Integration")]
    public async Task PreAuthTokenIsOnlyAcceptedInTheHeader_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var anonymous = new HttpClient { BaseAddress = httpClient.BaseAddress };

            using var inAddress = await anonymous.GetAsync($"/api/v1/systeminfo?token={PreAuthToken}").ConfigureAwait(false);
            Assert.That(inAddress.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/systeminfo");
            request.Headers.Authorization = new AuthenticationHeaderValue("PreAuth", PreAuthToken);
            using var inHeader = await anonymous.SendAsync(request).ConfigureAwait(false);
            Assert.That(inHeader.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }, null, "127.0.0.1", PreAuthServerArgs).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task AccessTokenInTheAddressIsNotAccepted_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var accessToken = httpClient.DefaultRequestHeaders.Authorization!.Parameter!;
            using var anonymous = new HttpClient { BaseAddress = httpClient.BaseAddress };

            // A request that is not a websocket is refused as a bad request once it is authenticated,
            // so an unauthenticated one is told apart by the websocket test below
            using var response = await anonymous.GetAsync($"/api/v1/systeminfo?token={Uri.EscapeDataString(accessToken)}").ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }).ConfigureAwait(false);
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    [Category("Integration")]
    public async Task WebsocketTakesTheTokenAsAMessage_Async(bool usePreAuthToken, bool tokenAlsoInAddress)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var token = usePreAuthToken ? PreAuthToken : httpClient.DefaultRequestHeaders.Authorization!.Parameter!;
            var address = new UriBuilder(new Uri(httpClient.BaseAddress!, "/notifications")) { Scheme = "ws" };
            if (tokenAlsoInAddress)
                address.Query = "token=" + Uri.EscapeDataString(token);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // A token in the address does not authenticate the websocket: the server still waits for the message,
            // which a wrong token in the message shows
            if (tokenAlsoInAddress)
            {
                using var refused = new ClientWebSocket();
                await refused.ConnectAsync(address.Uri, timeout.Token).ConfigureAwait(false);
                using var refusedReply = await SendWebsocketTokenAsync(refused, "not-a-token", timeout.Token).ConfigureAwait(false);
                Assert.That(refusedReply, Is.Null, "The server should close the websocket for a wrong token");
                Assert.That((int?)refused.CloseStatus, Is.EqualTo(4401));
            }

            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(address.Uri, timeout.Token).ConfigureAwait(false);
            using var reply = await SendWebsocketTokenAsync(socket, token, timeout.Token).ConfigureAwait(false);
            Assert.That(reply, Is.Not.Null);
            Assert.That(WebsocketProperty(reply!, "Type").GetString(), Is.EqualTo("auth"));
            Assert.That(WebsocketProperty(reply!, "Success").GetBoolean(), Is.True);
        }, null, "127.0.0.1", PreAuthServerArgs).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the token as the first message on the websocket, and returns the answer, or null if the server closed the websocket
    /// </summary>
    private static async Task<JsonDocument?> SendWebsocketTokenAsync(ClientWebSocket socket, string token, CancellationToken cancellationToken)
    {
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Token = token }), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);

        var buffer = new byte[16 * 1024];
        var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        return result.MessageType == WebSocketMessageType.Close
            ? null
            : JsonDocument.Parse(buffer.AsMemory(0, result.Count));
    }

    private static JsonElement WebsocketProperty(JsonDocument document, string name)
        => document.RootElement.EnumerateObject().First(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    [Test]
    [Category("Integration")]
    public async Task ResponsesAskTheBrowserNotToSendTheAddressOn_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var api = await httpClient.GetAsync("/api/v1/systeminfo").ConfigureAwait(false);
            Assert.That(api.Headers.GetValues("Referrer-Policy"), Is.EqualTo(new[] { "no-referrer" }));

            using var anonymous = new HttpClient { BaseAddress = httpClient.BaseAddress };
            using var refused = await anonymous.GetAsync("/api/v1/systeminfo").ConfigureAwait(false);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(refused.Headers.GetValues("Referrer-Policy"), Is.EqualTo(new[] { "no-referrer" }));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ExportTakesThePassphraseInTheRequestBody_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // A client uses the request when the server lists it; a server that does not list it only has the earlier GET request
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(Duplicati.WebserverCore.Services.SystemInfoProvider.ExportPostExtension));

            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            using var plain = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/export", new { ExportPasswords = true, Passphrase = (string?)null }).ConfigureAwait(false);
            plain.EnsureSuccessStatusCode();
            Assert.That(plain.Content.Headers.ContentDisposition!.FileName, Does.EndWith("-duplicati-config.json"));
            using (var document = JsonDocument.Parse(await plain.Content.ReadAsByteArrayAsync().ConfigureAwait(false)))
                Assert.That(document.RootElement.TryGetProperty("Backup", out _), Is.True);

            using var encrypted = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/export", new { ExportPasswords = true, Passphrase = "export secret&+" }).ConfigureAwait(false);
            encrypted.EnsureSuccessStatusCode();
            Assert.That(encrypted.Content.Headers.ContentDisposition!.FileName, Does.EndWith("-duplicati-config.json.aes"));
            var data = await encrypted.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Assert.That(System.Text.Encoding.ASCII.GetString(data, 0, 3), Is.EqualTo("AES"));

            // The file opens with the passphrase from the request body
            using var decrypted = new System.IO.MemoryStream();
            using (var source = new System.IO.MemoryStream(data))
                await SharpAESCrypt.AESCrypt.DecryptAsync("export secret&+", source, decrypted, SharpAESCrypt.DecryptionOptions.Default with { LeaveOpen = true }, CancellationToken.None).ConfigureAwait(false);
            using (var document = JsonDocument.Parse(decrypted.ToArray()))
                Assert.That(document.RootElement.TryGetProperty("Backup", out _), Is.True);

            // The earlier GET request, with the token and the passphrase in the address, is gone, and so is its token
            using var tokenResponse = await httpClient.PostAsync("/api/v1/auth/issuetoken/export", null).ConfigureAwait(false);
            Assert.That(tokenResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            using var earlier = await httpClient.GetAsync($"/api/v1/backup/{backupId}/export?export-passwords=true&passphrase=secret").ConfigureAwait(false);
            Assert.That(earlier.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));

            using var anonymous = new HttpClient { BaseAddress = httpClient.BaseAddress };
            using var refused = await anonymous.PostAsJsonAsync($"/api/v1/backup/{backupId}/export", new { ExportPasswords = true, Passphrase = (string?)null }).ConfigureAwait(false);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }).ConfigureAwait(false);
    }
}
