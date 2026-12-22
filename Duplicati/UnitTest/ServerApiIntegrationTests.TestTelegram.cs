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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Utility;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Endpoints.V2;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The user interface can send a test Telegram message with the Telegram report settings,
/// before a backup sends a real report.
/// </summary>
public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// Answers the requests to the Telegram Bot API without a network, and keeps the ones it got
    /// </summary>
    private sealed class StubTelegramApi : HttpMessageHandler, IHttpClientFactory
    {
        /// <summary>The request URLs and the form fields of the messages Telegram got</summary>
        public ConcurrentQueue<(Uri Uri, Dictionary<string, string> Form)> Messages { get; } = new();
        /// <summary>The answer Telegram gives</summary>
        public string Response { get; set; } = "{\"ok\":true}";

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host != "api.telegram.org")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var form = body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split('=', 2))
                .ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x.Length > 1 ? x[1] : string.Empty));
            Messages.Enqueue((request.RequestUri, form));

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response) };
        }
    }

    private static async Task<TestTelegramResponseDto> SendTestTelegramAsync(HttpClient httpClient, TestTelegramRequestDto request)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/v2/report/test-telegram", request, JsonOptions).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TestTelegramResponseDto>(JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The test Telegram response was empty");
    }

    /// <summary>
    /// Runs the test against a server with the stub in place of Telegram.
    /// The server sets its own client factory when it starts, so the stub is set after that.
    /// </summary>
    private Task WithStubTelegramAsync(Func<StubTelegramApi, HttpClient, Task> testBody)
        => WithAuthenticatedServerAsync(async httpClient =>
        {
            using var telegram = new StubTelegramApi();
            HttpClientHelper.Configure(telegram);
            try
            {
                await testBody(telegram, httpClient).ConfigureAwait(false);
            }
            finally
            {
                HttpClientHelper.Unconfigure(telegram);
            }
        });

    [Test]
    [Category("Integration")]
    public Task TestTelegramIsSentWithTheGivenSettings_Async()
        => WithStubTelegramAsync(async (telegram, httpClient) =>
        {
            var systemInfo = JsonNode.Parse(await httpClient.GetStringAsync("/api/v1/systeminfo").ConfigureAwait(false));
            Assert.That(systemInfo?["APIExtensions"]?.AsArray().Select(x => x?.ToString()), Does.Contain(TestTelegram.ApiExtension));

            var result = await SendTestTelegramAsync(httpClient, new TestTelegramRequestDto
            {
                Options = new()
                {
                    ["--send-telegram-bot-id"] = "123456",
                    ["send-telegram-api-key"] = "typed-key",
                    ["send-telegram-channel-id"] = "-100123",
                    ["send-telegram-topid-id"] = "7",
                    // Not a Telegram option, so it is ignored
                    ["send-mail-to"] = "someone@example.com",
                }
            }).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, result.Error);
            var (uri, form) = telegram.Messages.Single();
            Assert.Multiple(() =>
            {
                Assert.That(uri.ToString(), Is.EqualTo("https://api.telegram.org/bot123456:typed-key/sendMessage"));
                Assert.That(form["chat_id"], Is.EqualTo("-100123"));
                Assert.That(form["message_thread_id"], Is.EqualTo("7"));
                Assert.That(form["text"], Does.Contain("Duplicati"));
            });
        });

    [Test]
    [Category("Integration")]
    public Task TestTelegramUsesTheStoredKeyForAMaskedValue_Async()
        => WithStubTelegramAsync(async (telegram, httpClient) =>
        {
            Directory.CreateDirectory(this.DATAFOLDER);
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase", extraSettings:
            [
                new() { Name = "--send-telegram-api-key", Value = "stored-backup-key" },
            ]).ConfigureAwait(false);
            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string?>
            {
                ["--send-telegram-bot-id"] = "123456",
                ["--send-telegram-channel-id"] = "-100123",
            }).ConfigureAwait(false)).EnsureSuccessStatusCode();

            // A backup inherits the global settings, and the key is the masked one the client got
            var result = await SendTestTelegramAsync(httpClient, new TestTelegramRequestDto
            {
                BackupId = backupId,
                IncludeGlobalOptions = true,
                Options = new() { ["send-telegram-api-key"] = Connection.PASSWORD_PLACEHOLDER }
            }).ConfigureAwait(false);
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(telegram.Messages.Single().Uri.ToString(), Is.EqualTo("https://api.telegram.org/bot123456:stored-backup-key/sendMessage"));

            // Without the global settings there is no bot
            var withoutGlobal = await SendTestTelegramAsync(httpClient, new TestTelegramRequestDto
            {
                BackupId = backupId,
                Options = new() { ["send-telegram-api-key"] = Connection.PASSWORD_PLACEHOLDER }
            }).ConfigureAwait(false);
            Assert.That(withoutGlobal.Success, Is.False);
            Assert.That(withoutGlobal.StatusCode, Is.EqualTo("missing-bot-id"));
            Assert.That(telegram.Messages, Has.Count.EqualTo(1), "Nothing should be sent without a bot");
        });

    [Test]
    [Category("Integration")]
    public Task TestTelegramReportsWhyTelegramRefused_Async()
        => WithStubTelegramAsync(async (telegram, httpClient) =>
        {
            telegram.Response = "{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: chat not found\"}";

            var result = await SendTestTelegramAsync(httpClient, new TestTelegramRequestDto
            {
                Options = new()
                {
                    ["send-telegram-bot-id"] = "123456",
                    ["send-telegram-api-key"] = "typed-key",
                    ["send-telegram-channel-id"] = "-100999",
                }
            }).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo("send-failed"));
            Assert.That(result.Error, Does.Contain("chat not found"));
        });
}
