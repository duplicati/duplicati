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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A volume that takes longer to upload than the timeouts, on a connection that is slow but
/// keeps moving, must arrive. The timeout of an upload was once for the whole request, so
/// the default volume size failed on a slow connection (issue #3819). The upload code is the
/// one OneDrive, SharePoint and Microsoft Groups share.
/// </summary>
[TestFixture]
[Category("Backend")]
public class MicrosoftGraphSlowUploadTests
{
    private const int KiB = 1024;

    /// <summary>
    /// Every timeout of the backend, shorter than the time a slow request takes
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The wait between two reads of a slow request, far shorter than <see cref="Timeout"/> so
    /// a busy test run that delays a wait does not make it look like a stall
    /// </summary>
    private static readonly TimeSpan ReadDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The number of reads a slow request is received in
    /// </summary>
    private const int SlowReads = 30;

    /// <summary>
    /// Answers the Microsoft Graph requests of a SharePoint site, and receives the first
    /// request of an upload as slowly as a narrow connection sends it
    /// </summary>
    private sealed class SlowGraph : OAuthHttpMessageHandler
    {
        private const string SiteId = "contoso-my.sharepoint.com,1111,2222";
        private const string SessionUrl = "https://upload.invalid/session-1";

        /// <summary>The number of bytes received</summary>
        public long Received;

        /// <summary>The time the slowest request took</summary>
        public TimeSpan Slowest;

        private readonly HttpClient m_tokenClient;

        public SlowGraph()
            : this(new HttpClient())
        {
        }

        private SlowGraph(HttpClient tokenClient)
            : base(new OAuthHelperHttpClient("test-authid", "sharepoint", "http://127.0.0.1:1/", tokenClient))
        {
            m_tokenClient = tokenClient;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                m_tokenClient.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>
        /// Reads the body of a request, with a wait between the reads when it is a slow one
        /// </summary>
        private async Task ReceiveAsync(HttpContent content, bool slow, CancellationToken cancellationToken)
        {
            var started = DateTime.UtcNow;
            var length = content.Headers.ContentLength ?? throw new InvalidOperationException("The upload has no length");
            var buffer = new byte[slow ? Math.Max(1, length / SlowReads) : 64 * KiB];
            await using var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (slow)
                    await Task.Delay(ReadDelay, cancellationToken).ConfigureAwait(false);
                var read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                Received += read;
            }

            var taken = DateTime.UtcNow - started;
            if (taken > Slowest)
                Slowest = taken;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://graph.microsoft.com/v1.0/sites/contoso-my.sharepoint.com:", StringComparison.Ordinal))
                return JsonAnswer($$"""{"id":"{{SiteId}}"}""");
            if (url == $"https://graph.microsoft.com/v1.0/sites/{SiteId}/drive")
                return JsonAnswer("""{"id":"drive","webUrl":"https://contoso-my.sharepoint.com/personal/someone_contoso_com/Documents"}""");
            if (url.EndsWith(":/createUploadSession", StringComparison.Ordinal))
                return JsonAnswer($$"""{"uploadUrl":"{{SessionUrl}}"}""");
            if (url.EndsWith(":/content", StringComparison.Ordinal) && request.Method == HttpMethod.Put)
            {
                await ReceiveAsync(request.Content!, true, cancellationToken).ConfigureAwait(false);
                return JsonAnswer("""{"id":"item","name":"a.txt","size":0}""");
            }
            if (url == SessionUrl && request.Method == HttpMethod.Put)
            {
                var range = request.Content!.Headers.ContentRange!;
                await ReceiveAsync(request.Content, range.From == 0, cancellationToken).ConfigureAwait(false);
                return range.To!.Value + 1 == range.Length
                    ? JsonAnswer("""{"id":"item","name":"a.txt","size":0}""")
                    : JsonAnswer($$"""{"uploadUrl":"{{SessionUrl}}","nextExpectedRanges":["{{range.To.Value + 1}}-"]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"code":"itemNotFound","message":"stub"}}""", Encoding.UTF8, "application/json") };
        }

        private static HttpResponseMessage JsonAnswer(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// The first size is sent in one request, the second in an upload session of several fragments
    /// </summary>
    [Test]
    [TestCase(1024 * KiB)]
    [TestCase(5 * 1024 * KiB)]
    public async Task AnUploadThatIsSlowerThanTheTimeoutsArrives(int size)
    {
        var options = new Dictionary<string, string?>
        {
            ["authid"] = "test-authid",
            ["fragment-size"] = "960KB",
            ["fragment-retry-count"] = "1",
            ["short-timeout"] = $"{Timeout.TotalSeconds}s",
            ["list-timeout"] = $"{Timeout.TotalSeconds}s",
            ["read-write-timeout"] = $"{Timeout.TotalSeconds}s"
        };

        using var graph = new SlowGraph();
        using var backend = new SharePointV2("sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Vhds", options, graph);
        using var data = new System.IO.MemoryStream(new byte[size]);
        await backend.PutAsync("a.txt", data, CancellationToken.None);

        Assert.That(graph.Received, Is.EqualTo(size));
        Assert.That(graph.Slowest, Is.GreaterThan(Timeout), "A request took longer than the timeouts, or the test shows nothing");
    }
}
