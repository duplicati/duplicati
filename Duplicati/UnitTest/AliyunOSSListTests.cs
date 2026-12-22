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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.AliyunOSS;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A folder path is a prefix of every key that starts with that name. Listing it has to
/// stop at the folder boundary, or a destination "backup" also returns "backup2" and the
/// files stored under a subfolder. The requests go to a local server.
/// </summary>
[TestFixture]
[Category("Backend")]
public class AliyunOSSListTests
{
    private sealed record ListCall(string RawUrl, string? Prefix, string? Delimiter);

    /// <summary>
    /// Answers ListObjects the way OSS does: a key is returned only when it starts with
    /// the requested prefix and, if a delimiter is set, has nothing after that prefix.
    /// </summary>
    private sealed class FakeOss : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private readonly string[] _keys;

        public int Port { get; }
        public ConcurrentQueue<ListCall> Lists { get; } = new();

        public FakeOss(string[] keys)
        {
            _keys = keys;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public string Describe()
            => string.Join(Environment.NewLine, Lists.Select(x => x.RawUrl));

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

                var query = context.Request.QueryString;
                var prefix = query["prefix"];
                var delimiter = query["delimiter"];
                Lists.Enqueue(new ListCall(context.Request.RawUrl ?? "", prefix, delimiter));

                var body = Listing(prefix, delimiter);
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/xml";
                await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                context.Response.Close();
            }
        }

        private string Listing(string? prefix, string? delimiter)
        {
            prefix ??= "";
            var matched = _keys.Where(key =>
            {
                if (prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.Ordinal))
                    return false;
                if (!string.IsNullOrEmpty(delimiter))
                {
                    var rest = key.Substring(prefix.Length);
                    if (rest.Contains(delimiter, StringComparison.Ordinal))
                        return false;
                }
                return true;
            }).ToArray();

            var contents = string.Concat(matched.Select(key =>
                "<Contents><Key>" + key + "</Key>" +
                "<LastModified>2026-01-01T00:00:00.000Z</LastModified>" +
                "<ETag>\"d41d8cd98f00b204e9800998ecf8427e\"</ETag>" +
                "<Type>Normal</Type><Size>1</Size><StorageClass>Standard</StorageClass></Contents>"));

            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<ListBucketResult>" +
                "<Name>bucket</Name>" +
                "<Prefix>" + prefix + "</Prefix>" +
                "<Marker></Marker><MaxKeys>1000</MaxKeys>" +
                "<Delimiter>" + (delimiter ?? "") + "</Delimiter>" +
                "<IsTruncated>false</IsTruncated>" +
                contents +
                "</ListBucketResult>";
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static OSS CreateBackend(int port, string url)
        => new(url, new Dictionary<string, string?>
        {
            ["oss-bucket-name"] = "bucket",
            ["oss-endpoint"] = $"http://127.0.0.1:{port}",
            ["oss-access-key-id"] = "test-id",
            ["oss-access-key-secret"] = "test-secret",
            ["list-timeout"] = "30s",
        });

    private static async Task<List<string>> Names(OSS backend)
    {
        var names = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None).ConfigureAwait(false))
            names.Add(entry.Name);
        return names;
    }

    [Test]
    public async Task AFolderDoesNotListASiblingPrefixOrANestedObject()
    {
        using var server = new FakeOss(new[] { "backup/a", "backup2/b", "backup/sub/c" });
        var backend = CreateBackend(server.Port, "aliyunoss://backup");

        var names = await Names(backend).ConfigureAwait(false);

        Assert.That(server.Lists, Is.Not.Empty, server.Describe());
        var list = server.Lists.Last();
        Assert.That(list.Prefix, Is.EqualTo("backup/"), server.Describe());
        Assert.That(list.Delimiter, Is.EqualTo("/"), server.Describe());
        Assert.That(names, Is.EqualTo(new[] { "a" }), server.Describe());
    }

    [Test]
    public async Task AnEmptyPathListsWithoutAPrefix()
    {
        using var server = new FakeOss(new[] { "a", "backup/b" });
        var backend = CreateBackend(server.Port, "aliyunoss://");

        var names = await Names(backend).ConfigureAwait(false);

        Assert.That(server.Lists, Is.Not.Empty, server.Describe());
        var list = server.Lists.Last();
        Assert.That(list.Prefix, Is.Null.Or.Empty, server.Describe());
        Assert.That(list.Delimiter, Is.EqualTo("/"), server.Describe());
        Assert.That(names, Is.EqualTo(new[] { "a" }), server.Describe());
    }
}
