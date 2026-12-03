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
using System.Collections.Concurrent;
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
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Many S3-compatible providers reject chunked (streaming) uploads, so the AWS client
/// sends plain signed uploads to servers other than Amazon S3 unless told otherwise.
/// A local stand-in records the upload the real client sends.
/// </summary>
[TestFixture]
[Category("Backend")]
public class S3ChunkEncodingDefaultTests
{
    /// <summary>
    /// Records the headers and body of each request and answers 200 with an ETag
    /// </summary>
    private sealed class FakeS3 : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public int Port { get; }
        public ConcurrentQueue<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)> Requests { get; } = new();

        public FakeS3()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (!_listener.IsListening)
                {
                    return;
                }

                var request = context.Request;
                var headers = request.Headers.AllKeys
                    .Where(x => x != null)
                    .ToDictionary(x => x!.ToLowerInvariant(), x => request.Headers[x] ?? "");
                using var body = new MemoryStream();
                await request.InputStream.CopyToAsync(body).ConfigureAwait(false);
                Requests.Enqueue((request.HttpMethod, request.Url?.AbsolutePath ?? "", headers, body.ToArray()));

                context.Response.StatusCode = 200;
                context.Response.AddHeader("ETag", "\"" + Convert.ToHexString(MD5.HashData(body.ToArray())).ToLowerInvariant() + "\"");
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static readonly byte[] Contents = Encoding.UTF8.GetBytes("contents of the volume");

    /// <summary>
    /// Uploads a.txt with the AWS client and returns the upload request
    /// </summary>
    private static async Task<(Dictionary<string, string> Headers, byte[] Body)> UploadAsync(Dictionary<string, string?> extra)
    {
        using var server = new FakeS3();
        var options = new Dictionary<string, string?>
        {
            ["aws-access-key-id"] = "test-access-key",
            ["aws-secret-access-key"] = "test-secret-key",
            ["s3-server-name"] = $"localhost:{server.Port}",
            ["use-ssl"] = "false",
            ["s3-client"] = "aws",
        };
        foreach (var kv in extra)
            options[kv.Key] = kv.Value;

        using (var backend = new S3("s3://test-bucket/pfx", options))
        using (var data = new MemoryStream(Contents))
            await backend.PutAsync("a.txt", data, CancellationToken.None).ConfigureAwait(false);

        var upload = server.Requests.SingleOrDefault(x => x.Method == "PUT" && x.Path.EndsWith("/a.txt", StringComparison.Ordinal));
        Assert.That(upload.Headers, Is.Not.Null, "No upload of a.txt was made");
        return (upload.Headers, upload.Body);
    }

    [Test]
    public async Task AServerOtherThanAmazonGetsAPlainSignedUpload()
    {
        var (headers, body) = await UploadAsync(new());

        Assert.That(headers.GetValueOrDefault("x-amz-content-sha256"),
            Is.EqualTo(Convert.ToHexString(SHA256.HashData(Contents)).ToLowerInvariant()),
            "The upload should be signed with the hash of the contents, not as a stream of chunks");
        Assert.That(headers.GetValueOrDefault("content-encoding") ?? "", Does.Not.Contain("aws-chunked"));
        Assert.That(body, Is.EqualTo(Contents), "The body should be the contents as they are");
    }

    [Test]
    public async Task ChunkEncodingCanStillBeChosen()
    {
        var (headers, _) = await UploadAsync(new() { ["s3-disable-chunk-encoding"] = "false" });

        Assert.That(headers.GetValueOrDefault("x-amz-content-sha256"), Does.StartWith("STREAMING-"),
            "With the option set to false, the upload should be sent as a stream of chunks");
    }

    [Test]
    [TestCase("s3.amazonaws.com", true)]
    [TestCase("s3.eu-west-1.amazonaws.com", true)]
    [TestCase("s3.us-east-2.amazonaws.com:443", true)]
    [TestCase("s3.cn-north-1.amazonaws.com.cn", true)]
    [TestCase("S3.AMAZONAWS.COM", true)]
    [TestCase("s3.wasabisys.com", false)]
    [TestCase("account.r2.cloudflarestorage.com", false)]
    [TestCase("localhost:9000", false)]
    [TestCase("amazonaws.com.example.org", false)]
    public void AmazonHostsAreRecognized(string hostname, bool expected)
        => Assert.That(S3.IsAwsHost(hostname), Is.EqualTo(expected));
}
