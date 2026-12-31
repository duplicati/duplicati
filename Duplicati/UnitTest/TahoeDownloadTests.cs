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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that a download from Tahoe-LAFS can take longer than the time to wait for the response
/// </summary>
[TestFixture]
[Category("Backend")]
public class TahoeDownloadTests
{
    /// <summary>
    /// Sends one byte at a time, with a pause before each
    /// </summary>
    private sealed class SlowContent(byte[] data, TimeSpan pause) : HttpContent
    {
        private sealed class SlowStream(byte[] data, TimeSpan pause) : MemoryStream(data)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(pause, cancellationToken);
                return Read(buffer.Span[..1]);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new SlowStream(data, pause));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = new SlowStream(data, pause);
            await source.CopyToAsync(stream, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(cancellationToken);
    }

    private static async Task<byte[]> GetAsync(Dictionary<string, string?> options, Func<CancellationToken, Task<HttpResponseMessage>> respond)
    {
        using var backend = new TahoeBackend("tahoe://example.invalid/uri/URI:DIR2:aaa:bbb/", options, new StubHandler(respond));
        using var target = new MemoryStream();
        await backend.GetAsync("file", target, CancellationToken.None);
        return target.ToArray();
    }

    [Test]
    public async Task ADownloadTakesLongerThanTheListTimeoutAsync()
    {
        var data = Enumerable.Range(1, 8).Select(x => (byte)x).ToArray();
        var result = await GetAsync(new() { ["list-timeout"] = "1s" },
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new SlowContent(data, TimeSpan.FromMilliseconds(300)) }));
        Assert.That(result, Is.EqualTo(data));
    }

    [Test]
    public void AServerThatDoesNotRespondTimesOut()
        => Assert.ThrowsAsync<TimeoutException>(() => GetAsync(new() { ["list-timeout"] = "1s" }, async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }));

    [Test]
    public void ADownloadThatStopsTimesOut()
        => Assert.ThrowsAsync<TimeoutException>(() => GetAsync(new() { ["read-write-timeout"] = "1s" },
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new SlowContent([1], TimeSpan.FromMinutes(5)) })));
}
