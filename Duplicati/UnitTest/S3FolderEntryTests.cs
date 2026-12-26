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
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A folder in S3 is only a prefix of other keys, so a lookup of its key finds nothing.
/// The requests go to a local server.
/// </summary>
[TestFixture]
[Category("Backend")]
public class S3FolderEntryTests
{
    /// <summary>
    /// A bucket with the single key pfx/folder/file.txt
    /// </summary>
    private sealed class FakeS3 : IDisposable
    {
        private const string Key = "pfx/folder/file.txt";
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public int Port { get; }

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

                var response = context.Response;
                if (context.Request.HttpMethod == "HEAD")
                {
                    response.StatusCode = context.Request.Url!.AbsolutePath == "/test-bucket/" + Key ? 200 : 404;
                    response.Headers["Last-Modified"] = "Thu, 01 Jan 2026 00:00:00 GMT";
                }
                else
                {
                    var prefix = context.Request.QueryString["prefix"] ?? "";
                    var contents = Key.StartsWith(prefix, StringComparison.Ordinal)
                        ? $"<Contents><Key>{Key}</Key><LastModified>2026-01-01T00:00:00.000Z</LastModified><Size>1</Size></Contents>"
                        : "";
                    response.ContentType = "application/xml";
                    await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
                        $"<Name>test-bucket</Name><Prefix>{prefix}</Prefix><IsTruncated>false</IsTruncated>{contents}</ListBucketResult>")).ConfigureAwait(false);
                }
                response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    [Test]
    public async Task AFolderIsFoundByTheKeysBelowIt([Values("v1", "v2")] string listVersion)
    {
        using var server = new FakeS3();
        using var backend = new S3("s3://test-bucket/pfx", new Dictionary<string, string?>
        {
            ["aws-access-key-id"] = "test-access-key",
            ["aws-secret-access-key"] = "test-secret-key",
            ["s3-server-name"] = $"localhost:{server.Port}",
            ["use-ssl"] = "false",
            ["s3-client"] = "aws",
            ["s3-list-api-version"] = listVersion
        });

        Assert.That((await backend.GetEntryAsync("folder", CancellationToken.None))?.IsFolder, Is.True);
        Assert.That((await backend.GetEntryAsync("folder/file.txt", CancellationToken.None))?.IsFolder, Is.False);

        // The start of a name is not a folder
        Assert.That(await backend.GetEntryAsync("fold", CancellationToken.None), Is.Null);
        Assert.That(await backend.GetEntryAsync("missing", CancellationToken.None), Is.Null);
    }
}
