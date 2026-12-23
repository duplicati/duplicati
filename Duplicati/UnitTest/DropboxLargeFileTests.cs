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
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The position in the file was a 32-bit number, so a file of 2 GiB or more could not be uploaded
/// </summary>
[TestFixture]
public class DropboxLargeFileTests
{
    private const long ChunkSize = 10 * 1024 * 1024;

    /// <summary>
    /// Keeps the offset of each request, and does not read the content
    /// </summary>
    private sealed class OffsetHandler : HttpMessageHandler
    {
        public List<long> Appended { get; } = [];
        public long? Finished { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            long Offset() => JsonNode.Parse(request.Headers.GetValues("DROPBOX-API-arg").Single())!["cursor"]!["offset"]!.GetValue<long>();

            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("append"))
                Appended.Add(Offset());
            else if (path.Contains("finish"))
                Finished = Offset();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"session_id\":\"session\"}", Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// A stream with a length and a position, but no content
    /// </summary>
    private sealed class EmptyStream(long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override long Seek(long offset, SeekOrigin origin)
            => Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => length + offset
            };
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
    }

    [Test]
    public async Task AFileOfMoreThan2GiBIsUploadedToTheEndAsync()
    {
        const long length = 2L * 1024 * 1024 * 1024 + 1;
        var handler = new OffsetHandler();
        using var backend = new Dropbox("dropbox://folder", new Dictionary<string, string?>
        {
            // No colon, so the token is used directly and no OAuth call is made
            ["authid"] = "test-authid",
            ["oauth-url"] = "http://oauth.invalid/token"
        }, new HttpClient(handler));

        await backend.PutAsync("file", new EmptyStream(length), CancellationToken.None);

        Assert.That(handler.Appended, Is.EqualTo(Enumerable.Range(1, (int)(length / ChunkSize)).Select(x => x * ChunkSize)));
        Assert.That(handler.Finished, Is.EqualTo(length));
    }
}
