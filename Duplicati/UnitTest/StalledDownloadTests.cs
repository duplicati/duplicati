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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Models;
using Duplicati.Library.Backend;
using Duplicati.Library.Backend.AzureBlob;
using Duplicati.Library.Backend.Filen;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A download that stops in the middle, without the connection closing, must end with a timeout
/// after --read-write-timeout, so that it is tried again instead of waiting forever.
/// </summary>
[TestFixture]
[Category("Targeted")]
public class StalledDownloadTests
{
    /// <summary>
    /// The longest a test waits, so that a download that never ends fails the test instead of hanging it
    /// </summary>
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The number of bytes that arrive before the download stalls
    /// </summary>
    internal const int Received = 1000;

    /// <summary>
    /// A response body that gives some bytes and then waits until the read is cancelled
    /// </summary>
    internal sealed class StallingStream(int bytes) : Stream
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
    /// Waits for a download and checks that it ended with a timeout after the start of the file arrived
    /// </summary>
    internal static async Task AssertDownloadTimesOutAsync(Func<Stream, Task> download)
    {
        using var target = new MemoryStream();
        var task = download(target);
        if (await Task.WhenAny(task, Task.Delay(Guard)) != task)
            Assert.Fail($"The download did not end within {Guard.TotalSeconds} seconds, after {target.Length} bytes");

        var ex = Assert.CatchAsync(() => task);
        Assert.That(ex, Is.InstanceOf<TimeoutException>(), ex?.ToString());
    }

    /// <summary>
    /// The time a download can go without writing before it is stopped
    /// </summary>
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(1);

    private static async Task<Exception?> WaitGuardedAsync(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(Guard)) != task)
            Assert.Fail($"The download did not end within {Guard.TotalSeconds} seconds");

        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// A download that writes some bytes to the target, and then waits until it is cancelled
    /// </summary>
    private static async Task StallAfterAsync(Stream target, int count, CancellationToken token)
    {
        await target.WriteAsync(new byte[count], token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    [Test]
    [TestCase(0)]
    [TestCase(500)]
    public async Task ADownloadThatStopsWritingTimesOut(int written)
    {
        using var target = new MemoryStream();
        var ex = await WaitGuardedAsync(Utility.WithDownloadTimeout(target, Idle, CancellationToken.None, (s, ct) => StallAfterAsync(s, written, ct)));
        Assert.That(ex, Is.InstanceOf<TimeoutException>());
        Assert.That(target.Length, Is.EqualTo(written));
        Assert.That(target.CanWrite, Is.True, "The target belongs to the caller");
    }

    /// <summary>
    /// The writes take longer than the timeout in all, while each wait is far shorter than it, so
    /// a busy test run that delays a wait by seconds does not make the gap look like a stall
    /// </summary>
    [Test]
    public async Task ADownloadThatWritesSlowlyIsNotCutOff()
    {
        var idle = TimeSpan.FromSeconds(5);
        const int Writes = 60;
        using var target = new MemoryStream();
        var ex = await WaitGuardedAsync(Utility.WithDownloadTimeout(target, idle, CancellationToken.None, async (s, ct) =>
        {
            for (var i = 0; i < Writes; i++)
            {
                await Task.Delay(100, ct);
                await s.WriteAsync(new byte[1], ct);
            }
        }));
        Assert.That(ex, Is.Null);
        Assert.That(target.Length, Is.EqualTo(Writes));
    }

    [Test]
    public async Task ACancelledDownloadIsNotATimeout()
    {
        using var target = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var ex = await WaitGuardedAsync(Utility.WithDownloadTimeout(target, Idle, cts.Token, (s, ct) => StallAfterAsync(s, 500, ct)));
        Assert.That(ex, Is.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task ADownloadThatFailsPassesItsErrorOn()
    {
        using var target = new MemoryStream();
        var ex = await WaitGuardedAsync(Utility.WithDownloadTimeout(target, Idle, CancellationToken.None, (_, _) => throw new InvalidOperationException("failed")));
        Assert.That(ex, Is.InstanceOf<InvalidOperationException>());
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }

    private static HttpResponseMessage JsonAnswer(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage StallingAnswer()
        => new(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(Received)) };

    [Test]
    public async Task APCloudDownloadThatStallsTimesOut()
    {
        // The API paths start with two slashes
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.TrimStart('/') switch
        {
            "listfolder" => JsonAnswer("{\"result\":0,\"metadata\":{\"contents\":[{\"name\":\"a.txt\",\"isfolder\":false,\"fileid\":5,\"size\":2000}]}}"),
            "getfilelink" => JsonAnswer("{\"result\":0,\"hosts\":[\"download.pcloud.invalid\"],\"path\":\"/file/a.txt\"}"),
            "file/a.txt" => StallingAnswer(),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var backend = new pCloudBackend("pcloud://api.pcloud.com/", new() { ["authid"] = "test-token", ["read-write-timeout"] = "2s" }, handler);
        await AssertDownloadTimesOutAsync(target => backend.GetAsync("a.txt", target, CancellationToken.None));
    }

    [Test]
    public async Task AnAzureBlobDownloadThatStallsTimesOut()
    {
        var handler = new Handler(_ =>
        {
            var response = StallingAnswer();
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentLength = 2 * Received;
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 2 * Received - 1, 2 * Received);
            response.Content.Headers.LastModified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"0x1\"");
            response.Headers.Add("x-ms-blob-type", "BlockBlob");
            return response;
        });
        var wrapper = new AzureBlobWrapper("account", null, "sv=2020-08-04&sig=test", "container", "", null, new HashSet<AccessTier>(),
            TimeoutOptionsHelper.Parse(new Dictionary<string, string?> { ["read-write-timeout"] = "2s" }), 0, 4 * 1024 * 1024, handler, null);
        await AssertDownloadTimesOutAsync(target => wrapper.GetFileStreamAsync("a.txt", target, CancellationToken.None));
    }

    /// <summary>
    /// The Filen backend has no way to take a handler, so the download is started here as the backend starts it
    /// </summary>
    [Test]
    public async Task AFilenDownloadThatStallsTimesOut()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/v3/auth/info", StringComparison.Ordinal) => JsonAnswer("{\"status\":true,\"data\":{\"authVersion\":2,\"salt\":\"736f6d6573616c74\"}}"),
            var path when path.EndsWith("/v3/user/masterKeys", StringComparison.Ordinal) => JsonAnswer("{\"status\":true,\"data\":{\"masterKeys\":\"\"}}"),
            _ => StallingAnswer()
        });
        using var client = await FilenClient.CreateClientAsync(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, "user@example.com", "password", null, "test-api-key", CancellationToken.None);
        var file = new FilenFileEntry
        {
            Uuid = "11111111-2222-3333-4444-555555555555",
            Name = "duplicati-b0123456789.dblock.zip.aes",
            IsFolder = false,
            Size = 2 * Received,
            LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            CreatedTimestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Region = "de-1",
            Bucket = "filen-1",
            Chunks = 1,
            FileKey = "0123456789abcdef0123456789abcdef",
            Version = 2,
            MimeType = "application/octet-stream"
        };

        using var target = new MemoryStream();
        var ex = await WaitGuardedAsync(Utility.WithDownloadTimeout(target, TimeSpan.FromSeconds(2), CancellationToken.None,
            (timeoutStream, ct) => client.DownloadAndDecryptToStreamAsync(file, timeoutStream, ct)));
        Assert.That(ex, Is.InstanceOf<TimeoutException>(), ex?.ToString());
    }
}
