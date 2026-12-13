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
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// An upload sends one checksum, Content-MD5. Cloudflare R2 rejects a request that has Content-MD5 and an
    /// x-amz-checksum-* header with "You can only specify one non-default checksum at a time" (#8137).
    /// The requests go to a local stand-in for the S3 server, which records their headers.
    /// </summary>
    [TestFixture]
    [Category("Backend")]
    public class S3UploadChecksumTests
    {
        [Test]
        public async Task AnUploadSendsOnlyContentMd5([Values(false, true)] bool disableChunkEncoding)
        {
            using var server = new RecordingS3Server();
            var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("duplicati-volume-content ", 4000)));

            using (var client = new S3AwsClient("AKIDEXAMPLE", "secretexample", null, $"127.0.0.1:{server.Port}", null,
                useSSL: false, disableChunkEncoding: disableChunkEncoding, disablePayloadSigning: false,
                TimeoutOptionsHelper.Parse(new Dictionary<string, string?>()),
                new Dictionary<string, string?> { ["s3-ext-forcepathstyle"] = "true" }, "governance", null))
            using (var source = new MemoryStream(data))
                await client.AddFileStreamAsync("bucket", "folder/file.zip", source, CancellationToken.None);

            var put = server.Requests.Single(x => x.Method == "PUT");
            Assert.AreEqual(Convert.ToBase64String(MD5.HashData(data)), put.Headers.GetValueOrDefault("content-md5"), "the upload sends Content-MD5");

            var checksums = put.Headers.Keys.Where(x => x.StartsWith("x-amz-checksum-") || x == "x-amz-sdk-checksum-algorithm" || x == "x-amz-trailer").ToList();
            Assert.That(checksums, Is.Empty, "no other checksum is sent next to Content-MD5");
            Assert.That(Encoding.ASCII.GetString(put.Body), Does.Not.Contain("x-amz-checksum-"), "no checksum is sent as a trailer");
        }

        /// <summary>
        /// Without chunk encoding the AWS SDK reads the content once to sign it and then again to send it.
        /// The upload progress must still end at the size of the file, not twice the size (#8449).
        /// </summary>
        [Test]
        public async Task AnUploadReportsProgressUpToTheSize([Values(false, true)] bool disableChunkEncoding)
        {
            using var server = new RecordingS3Server();
            var data = new byte[1024 * 1024];
            var progress = new List<long>();

            using (var client = new S3AwsClient("AKIDEXAMPLE", "secretexample", null, $"127.0.0.1:{server.Port}", null,
                useSSL: false, disableChunkEncoding: disableChunkEncoding, disablePayloadSigning: false,
                TimeoutOptionsHelper.Parse(new Dictionary<string, string?>()),
                new Dictionary<string, string?> { ["s3-ext-forcepathstyle"] = "true" }, "governance", null))
            using (var source = new Library.Utility.ProgressReportingStream(new MemoryStream(data), x => { lock (progress) progress.Add(x); }))
                await client.AddFileStreamAsync("bucket", "folder/file.zip", source, CancellationToken.None);

            Assert.AreEqual(1, server.Requests.Count(x => x.Method == "PUT"), "the file is sent once");
            Assert.AreEqual(data.Length, progress.Max(), "the progress does not pass the size");
            Assert.AreEqual(data.Length, progress.Last(), "the progress ends at the size");
        }

        /// <summary>
        /// A minimal HTTP server that answers every request with 200 and records the request
        /// </summary>
        private sealed class RecordingS3Server : IDisposable
        {
            public sealed record Request(string Method, Dictionary<string, string?> Headers, byte[] Body);

            private readonly TcpListener m_listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource m_cancel = new CancellationTokenSource();
            private readonly Task m_loop;
            private readonly List<Request> m_requests = new List<Request>();

            public int Port => ((IPEndPoint)m_listener.LocalEndpoint).Port;

            public IReadOnlyList<Request> Requests
            {
                get { lock (m_requests) return m_requests.ToList(); }
            }

            public RecordingS3Server()
            {
                m_listener.Start();
                m_loop = Task.Run(AcceptAsync);
            }

            private async Task AcceptAsync()
            {
                while (!m_cancel.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await m_listener.AcceptTcpClientAsync(m_cancel.Token); }
                    catch { return; }
                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using var _ = client;
                var stream = client.GetStream();
                while (true)
                {
                    var head = await ReadHeadAsync(stream);
                    if (head == null)
                        return;

                    var lines = head.Split("\r\n");
                    var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1))
                    {
                        var sep = line.IndexOf(':');
                        if (sep > 0)
                            headers[line[..sep].Trim().ToLowerInvariant()] = line[(sep + 1)..].Trim();
                    }

                    var body = new byte[int.Parse(headers.GetValueOrDefault("content-length") ?? "0")];
                    var read = 0;
                    while (read < body.Length)
                    {
                        var n = await stream.ReadAsync(body.AsMemory(read));
                        if (n == 0)
                            return;
                        read += n;
                    }

                    lock (m_requests)
                        m_requests.Add(new Request(lines[0].Split(' ')[0], headers, body));

                    var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nETag: \"etag\"\r\nContent-Length: 0\r\n\r\n");
                    await stream.WriteAsync(response);
                }
            }

            private static async Task<string?> ReadHeadAsync(NetworkStream stream)
            {
                var head = new List<byte>();
                var one = new byte[1];
                while (true)
                {
                    if (await stream.ReadAsync(one) == 0)
                        return null;
                    head.Add(one[0]);
                    if (head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n')
                        return Encoding.ASCII.GetString(head.ToArray(), 0, head.Count - 4);
                }
            }

            public void Dispose()
            {
                m_cancel.Cancel();
                m_listener.Stop();
                try { m_loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
                m_cancel.Dispose();
            }
        }
    }
}
