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

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.Backend;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A download from OneDrive that stopped in the middle, without the connection closing, left the
/// verification after a backup waiting forever (issue #4709). The Microsoft Graph backends must end
/// such a download with a timeout, so that it can be tried again.
/// </summary>
[Category("Targeted")]
public class MicrosoftGraphStalledDownloadTests
{
    private const string SiteId = "contoso-my.sharepoint.com,1111,2222";

    /// <summary>
    /// The longest the download may take, so that a download that hangs fails the test instead of hanging it
    /// </summary>
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A response body that gives some bytes and then waits until the read is cancelled
    /// </summary>
    private sealed class StallingStream(int bytes) : Stream
    {
        private int m_left = bytes;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (m_left == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

            var count = Math.Min(m_left, buffer.Length);
            buffer.Span[..count].Fill(7);
            m_left -= count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Answers the Graph requests for a personal site without a network or a token, and sends
    /// the start of a file before it stalls
    /// </summary>
    private sealed class StallingGraph() : OAuthHttpMessageHandler(new OAuthHelperHttpClient("test-authid", "sharepoint", "http://127.0.0.1:1/", new HttpClient()))
    {
        public List<string> Unanswered { get; } = [];
        public int Downloads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://graph.microsoft.com/v1.0/sites/contoso-my.sharepoint.com:", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, $$"""{"id":"{{SiteId}}"}"""));
            if (url == $"https://graph.microsoft.com/v1.0/sites/{SiteId}/drive")
                return Task.FromResult(Json(HttpStatusCode.OK, """{"id":"drive","webUrl":"https://contoso-my.sharepoint.com/personal/someone_contoso_com/Documents"}"""));

            if (request.Method == HttpMethod.Get && url.EndsWith("/content", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Downloads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(1000)) });
            }

            Unanswered.Add(url);
            return Task.FromResult(Json(HttpStatusCode.NotFound, """{"error":{"code":"itemNotFound","message":"stub"}}"""));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Test]
    public async Task ADownloadThatStallsEndsWithATimeoutAsync()
    {
        var graph = new StallingGraph();
        using var backend = new SharePointV2(
            "sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Backup",
            new Dictionary<string, string?> { ["authid"] = "test-authid", ["read-write-timeout"] = "2s" },
            graph);

        using var target = new MemoryStream();
        var download = backend.GetAsync("duplicati-20220418T000000Z.dlist.zip.aes", target, CancellationToken.None);
        if (await Task.WhenAny(download, Task.Delay(Guard)) != download)
            Assert.Fail($"The download did not end within {Guard.TotalSeconds} seconds");

        var ex = Assert.CatchAsync(() => download);
        Assert.That(ex, Is.InstanceOf<TimeoutException>(), ex?.ToString());
        Assert.That(graph.Downloads, Is.EqualTo(1));
        Assert.That(target.Length, Is.EqualTo(1000), "The start of the file was received before the stall");
        Assert.That(graph.Unanswered, Is.Empty);
    }
}
