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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Models;
using Duplicati.Library.Backend.AzureBlob;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

[TestFixture]
public class AzureBlobListTests
{
    /// <summary>
    /// Simulates the Azure Blob Storage List Blobs REST API, applying prefix and delimiter
    /// the same way the service does, and records each request query string.
    /// </summary>
    private sealed class ListBlobsHandler : HttpMessageHandler
    {
        private readonly string[] _blobs;
        public readonly List<string> Queries = new();

        public ListBlobsHandler(params string[] blobs)
        {
            _blobs = blobs;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            lock (Queries)
                Queries.Add(query);

            var queryParams = ParseQuery(query);
            queryParams.TryGetValue("prefix", out var prefix);
            queryParams.TryGetValue("delimiter", out var delimiter);
            prefix ??= string.Empty;

            var directBlobs = new List<string>();
            var prefixes = new HashSet<string>(StringComparer.Ordinal);

            foreach (var name in _blobs)
            {
                if (prefix.Length > 0 && !name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                if (!string.IsNullOrEmpty(delimiter))
                {
                    var idx = name.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        prefixes.Add(name.Substring(0, idx + delimiter.Length));
                        continue;
                    }
                }

                directBlobs.Add(name);
            }

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.Append("<EnumerationResults ServiceEndpoint=\"https://account.blob.core.windows.net/\" ContainerName=\"container\">");
            sb.Append("<Blobs>");
            foreach (var b in directBlobs)
            {
                sb.Append("<Blob><Name>");
                sb.Append(SecurityElement.Escape(b));
                sb.Append("</Name><Properties><Last-Modified>Thu, 01 Jan 2026 00:00:00 GMT</Last-Modified><Content-Length>12</Content-Length></Properties></Blob>");
            }
            foreach (var p in prefixes)
            {
                sb.Append("<BlobPrefix><Name>");
                sb.Append(SecurityElement.Escape(p));
                sb.Append("</Name></BlobPrefix>");
            }
            sb.Append("</Blobs><NextMarker /></EnumerationResults>");

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8, "application/xml")
            };
            return Task.FromResult(response);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                    result[Uri.UnescapeDataString(part)] = string.Empty;
                else
                    result[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return result;
        }
    }

    private static async Task<(List<string> Names, List<string> Queries)> ListAsync(string prefix, params string[] blobs)
    {
        var handler = new ListBlobsHandler(blobs);
        var wrapper = new AzureBlobWrapper(
            "account",
            null,
            "sv=2020-08-04&sig=test",
            "container",
            prefix,
            null,
            new HashSet<AccessTier>(),
            TimeoutOptionsHelper.Parse(new Dictionary<string, string?>()),
            0,
            4 * 1024 * 1024,
            handler,
            null);

        var names = new List<string>();
        await foreach (var entry in wrapper.ListContainerEntriesAsync(CancellationToken.None))
            names.Add(entry.Name);

        return (names, handler.Queries);
    }

    [Test]
    public async Task ListWithPrefix_ListsOnlyDirectChildren_Async()
    {
        var (names, queries) = await ListAsync("backup/", "backup/a", "backup2/b", "backup/sub/c", "backup/");

        Assert.That(names, Is.EqualTo(new[] { "a" }));
        Assert.That(queries, Has.Count.EqualTo(1));
        Assert.That(queries[0], Does.Contain("delimiter=%2F"));
        Assert.That(queries[0], Does.Contain("prefix=backup%2F"));
    }

    [Test]
    public async Task ListAtRoot_ListsOnlyRootBlobs_Async()
    {
        var (names, queries) = await ListAsync("", "a", "backup/b");

        Assert.That(names, Is.EqualTo(new[] { "a" }));
        Assert.That(queries, Has.Count.EqualTo(1));
        Assert.That(queries[0], Does.Contain("delimiter=%2F"));
        Assert.That(queries[0], Does.Not.Contain("prefix="));
    }
}
