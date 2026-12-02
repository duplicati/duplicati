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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Utility.Options;
using Duplicati.Proprietary.Office365;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests how mail is created when it is restored to a mailbox
/// </summary>
[TestFixture]
public class Office365MailRestoreTests
{
    private const string GRAPH = "https://graph.test";

    /// <summary>
    /// A fake Graph that records the requests it receives and answers each with a new message id
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        /// <summary>
        /// The requests received, in order
        /// </summary>
        public List<(string Method, string Path, string? ContentType, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            int number;
            lock (Requests)
            {
                Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, request.Content?.Headers.ContentType?.MediaType, body));
                number = Requests.Count;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"id\":\"id-{number}\"}}", Encoding.UTF8, "application/json") };
        }
    }

    private const string PlainMail =
        "From: Alice <alice@example.com>\r\n" +
        "To: Bob <bob@example.com>\r\n" +
        "Reply-To: replies@example.com\r\n" +
        "Subject: Hello\r\n" +
        "Date: Tue, 1 Dec 2026 10:00:00 +0100\r\n" +
        "Message-ID: <m1@example.com>\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: multipart/mixed; boundary=\"b\"\r\n" +
        "\r\n" +
        "--b\r\n" +
        "Content-Type: text/plain; charset=utf-8\r\n" +
        "\r\n" +
        "Hi there\r\n" +
        "--b\r\n" +
        "Content-Type: application/octet-stream\r\n" +
        "Content-Disposition: attachment; filename=\"a.bin\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n" +
        "\r\n" +
        "AQID\r\n" +
        "--b--\r\n";

    private const string MeetingRequest =
        "From: Alice <alice@example.com>\r\n" +
        "To: Bob <bob@example.com>\r\n" +
        "Subject: Meeting\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: text/calendar; method=REQUEST; charset=utf-8\r\n" +
        "\r\n" +
        "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n";

    private const string ReceivedMetadata =
        "{\"isRead\":false,\"isDraft\":false,\"internetMessageId\":\"<m1@example.com>\"," +
        "\"receivedDateTime\":\"2026-12-01T09:00:05Z\",\"sentDateTime\":\"2026-12-01T09:00:00Z\"," +
        "\"from\":{\"emailAddress\":{\"name\":\"Alice\",\"address\":\"alice@example.com\"}}}";

    private static async Task<RecordingHandler> RestoreAsync(string mime, string metadata)
    {
        var handler = new RecordingHandler();
        using var api = Office365TestSupport.CreateApiHelper(handler, GRAPH, new TimeoutOptionsHelper.Timeouts(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10)));
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(mime));
        using var metadataStream = new MemoryStream(Encoding.UTF8.GetBytes(metadata));
        await new RestoreProvider.EmailApiImpl(api).RestoreEmailToFolderAsync("u1", "f1", content, metadataStream, CancellationToken.None);
        return handler;
    }

    [Test]
    [Category("Office365")]
    public async Task MailThatWasNotADraftIsCreatedWithoutTheDraftFlagAsync()
    {
        var handler = await RestoreAsync(PlainMail, ReceivedMetadata);

        // Created in the folder in one request, with nothing moved afterwards
        Assert.That(handler.Requests.Select(x => (x.Method, x.Path)), Is.EqualTo(new[]
        {
            ("POST", "/v1.0/users/u1/mailFolders/f1/messages"),
            ("PATCH", "/v1.0/users/u1/messages/id-1"),
        }));

        Assert.That(handler.Requests[0].ContentType, Is.EqualTo("application/json"));
        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        var root = doc.RootElement;

        var properties = root.GetProperty("singleValueExtendedProperties").EnumerateArray()
            .ToDictionary(x => x.GetProperty("id").GetString()!, x => x.GetProperty("value").GetString());
        Assert.That(properties["Integer 0x0E07"], Is.EqualTo("1"), "the message flags say it is not a draft");
        Assert.That(properties["SystemTime 0x0E06"], Is.EqualTo("2026-12-01T09:00:05Z"));
        Assert.That(properties["SystemTime 0x0039"], Is.EqualTo("2026-12-01T09:00:00Z"));

        Assert.That(root.GetProperty("subject").GetString(), Is.EqualTo("Hello"));
        Assert.That(root.GetProperty("internetMessageId").GetString(), Is.EqualTo("<m1@example.com>"));
        Assert.That(root.GetProperty("from").GetProperty("emailAddress").GetProperty("address").GetString(), Is.EqualTo("alice@example.com"));
        Assert.That(root.GetProperty("replyTo")[0].GetProperty("emailAddress").GetProperty("address").GetString(), Is.EqualTo("replies@example.com"));
        Assert.That(root.GetProperty("body").GetProperty("content").GetString(), Does.Contain("Hi there"));

        var attachment = root.GetProperty("attachments").EnumerateArray().Single();
        Assert.That(attachment.GetProperty("name").GetString(), Is.EqualTo("a.bin"));
        Assert.That(attachment.GetProperty("contentBytes").GetString(), Is.EqualTo("AQID"));

        // The read state is set afterwards
        using var patch = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.That(patch.RootElement.GetProperty("isRead").GetBoolean(), Is.False);
    }

    [Test]
    [Category("Office365")]
    public async Task DraftIsUploadedAsMimeAndStaysADraftAsync()
    {
        var handler = await RestoreAsync(PlainMail, "{\"isRead\":true,\"isDraft\":true}");

        Assert.That(handler.Requests.Select(x => (x.Method, x.Path)), Is.EqualTo(new[]
        {
            ("POST", "/v1.0/users/u1/messages"),
            ("POST", "/v1.0/users/u1/messages/id-1/move"),
            ("PATCH", "/v1.0/users/u1/messages/id-2"),
        }));
        Assert.That(handler.Requests[0].ContentType, Is.EqualTo("text/plain"));
        Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(handler.Requests[0].Body)), Is.EqualTo(PlainMail));
    }

    [Test]
    [Category("Office365")]
    public async Task MeetingRequestKeepsItsMimeAsync()
    {
        var handler = await RestoreAsync(MeetingRequest, ReceivedMetadata);

        // Only the MIME upload keeps the invitation, so it is used although it gives a draft
        Assert.That(handler.Requests[0].Path, Is.EqualTo("/v1.0/users/u1/messages"));
        Assert.That(handler.Requests[0].ContentType, Is.EqualTo("text/plain"));
    }

    [Test]
    [Category("Office365")]
    public void BackupWithoutTheDraftFlagIsJudgedByTheSender()
    {
        var withSender = JsonSerializer.Deserialize<GraphEmailMessageMetadata>("{\"from\":{\"emailAddress\":{\"address\":\"alice@example.com\"}}}")!;
        var withoutSender = JsonSerializer.Deserialize<GraphEmailMessageMetadata>("{\"isRead\":false}")!;

        Assert.That(RestoreProvider.EmailApiImpl.WasDraft(withSender), Is.False);
        Assert.That(RestoreProvider.EmailApiImpl.WasDraft(withoutSender), Is.True);
    }
}
