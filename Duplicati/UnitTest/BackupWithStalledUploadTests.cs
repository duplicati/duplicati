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
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A destination that takes the start of an upload and then stops reading, without closing the
/// connection, left the backup waiting forever in the upload (issue #3683). The backup runs here
/// against a WebDAV server that does that, and must end with an error.
/// </summary>
[TestFixture]
[Category("Targeted")]
public class BackupWithStalledUploadTests : BasicSetupHelper
{
    /// <summary>
    /// The longest the backup may take, so that a backup that hangs fails the test instead of hanging it
    /// </summary>
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    /// <summary>
    /// A WebDAV server with an empty folder that stops reading an uploaded file after the headers
    /// </summary>
    private sealed class StallingWebDav : IDisposable
    {
        private readonly TcpListener m_listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource m_stop = new();
        private int m_uploads;

        /// <summary>
        /// The number of uploads that reached the server
        /// </summary>
        public int Uploads => Volatile.Read(ref m_uploads);

        public StallingWebDav()
        {
            m_listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var client = await m_listener.AcceptTcpClientAsync(m_stop.Token).ConfigureAwait(false);
                    _ = Task.Run(() => ServeAsync(client));
                }
            });
        }

        public int Port => ((IPEndPoint)m_listener.LocalEndpoint).Port;

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var headers = new StringBuilder();
                var one = new byte[1];
                while (!headers.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, m_stop.Token).ConfigureAwait(false) == 0)
                        return;
                    headers.Append((char)one[0]);
                }

                var text = headers.ToString();
                if (text.StartsWith("PUT", StringComparison.Ordinal))
                {
                    if (text.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), m_stop.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref m_uploads);
                    await Task.Delay(Timeout.InfiniteTimeSpan, m_stop.Token).ConfigureAwait(false);
                }

                var response = text.StartsWith("PROPFIND", StringComparison.Ordinal)
                    ? ("207 Multi-Status", "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>/backup/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>")
                    : ("200 OK", "");
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {response.Item1}\r\nContent-Type: application/xml\r\nConnection: close\r\nContent-Length: {response.Item2.Length}\r\n\r\n{response.Item2}"), m_stop.Token).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            m_stop.Cancel();
            m_listener.Stop();
        }
    }

    [Test]
    public async Task ABackupWhoseUploadStallsEndsWithAnError()
    {
        // The volume must be more than the socket buffers hold, or the whole upload is sent before the stall is seen
        var data = new byte[64 * 1024 * 1024];
        new Random(3683).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "data.bin"), data);

        using var server = new StallingWebDav();
        var options = new Dictionary<string, string>(TestOptions)
        {
            ["read-write-timeout"] = "2s",
            ["number-of-retries"] = "1",
            ["retry-delay"] = "1s"
        };

        using var c = new Controller($"webdav://127.0.0.1:{server.Port}/backup?auth-username=user&auth-password=password", options, null);
        var backup = Task.Run(() => c.BackupAsync([DATAFOLDER]));
        if (await Task.WhenAny(backup, Task.Delay(Guard)) != backup)
        {
            _ = c.StopAsync();
            Assert.Fail($"The backup did not end within {Guard.TotalSeconds} seconds, after {server.Uploads} uploads reached the server");
        }

        var ex = Assert.CatchAsync(() => backup);
        Assert.That(ex, Is.InstanceOf<TimeoutException>(), ex?.ToString());
        Assert.That(server.Uploads, Is.GreaterThan(0), "No upload reached the server");
    }
}
