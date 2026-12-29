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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Backend.GoogleCloudStorage;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest;

/// <summary>
/// Listing a GCS bucket folder must send delimiter=/ so subfolders are not
/// flattened into the destination listing, and must ignore folder placeholder
/// objects or nested keys that do not belong directly to the destination folder.
/// </summary>
[TestFixture]
[Category("Backend")]
public class GoogleCloudStorageListTests
{
    private sealed record ListRequestInfo(string? Prefix, string? Delimiter, string? PageToken);

    private sealed class FakeGcsHandler : HttpMessageHandler
    {
        private readonly string[] _keys;
        private readonly bool _ignoreDelimiter;
        private readonly int _pageSize;

        public List<ListRequestInfo> Requests { get; } = [];

        public FakeGcsHandler(string[] keys, bool ignoreDelimiter = false, int pageSize = 100)
        {
            _keys = keys;
            _ignoreDelimiter = ignoreDelimiter;
            _pageSize = pageSize;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri?.Query ?? string.Empty);
            var prefix = query["prefix"];
            var delimiter = query["delimiter"];
            var pageToken = query["pageToken"];
            Requests.Add(new ListRequestInfo(prefix, delimiter, pageToken));

            var matched = new List<string>();
            foreach (var key in _keys)
            {
                if (!string.IsNullOrEmpty(prefix) && !key.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                if (!_ignoreDelimiter && !string.IsNullOrEmpty(delimiter))
                {
                    var rest = string.IsNullOrEmpty(prefix) ? key : key.Substring(prefix.Length);
                    if (rest.Contains(delimiter, StringComparison.Ordinal))
                        continue;
                }

                matched.Add(key);
            }

            var start = 0;
            if (!string.IsNullOrEmpty(pageToken) && int.TryParse(pageToken, out var parsed))
                start = parsed;

            var page = matched.Skip(start).Take(_pageSize).ToArray();
            var nextToken = start + _pageSize < matched.Count ? (start + _pageSize).ToString() : null;

            var payload = new
            {
                nextPageToken = nextToken,
                items = page.Select(k => new { name = k, size = "10", updated = "2026-01-01T00:00:00Z" }).ToArray()
            };

            var json = JsonSerializer.Serialize(payload);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private static GoogleCloudStorage CreateBackend(string url, HttpMessageHandler handler)
    {
        var options = new Dictionary<string, string?> { ["gcs-access-token"] = "test-token" };
        return new GoogleCloudStorage(url, options, new HttpClient(handler));
    }

    [Test]
    public async Task List_WithFolder_SetsDelimiterAndListsOnlyFolderFiles()
    {
        var handler = new FakeGcsHandler(["backup/a.zip", "backup/", "backup/sub/c.zip", "backup2/b.zip"]);
        var backend = CreateBackend("gcs://bucket/backup", handler);

        var names = (await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false))
            .Select(e => e.Name)
            .ToArray();

        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("backup/", handler.Requests[0].Prefix);
        Assert.AreEqual("/", handler.Requests[0].Delimiter);
        CollectionAssert.AreEqual(new[] { "a.zip" }, names);
    }

    [Test]
    public async Task List_WithoutFolder_SetsDelimiterAndListsOnlyRootFiles()
    {
        var handler = new FakeGcsHandler(["a.zip", "backup/b.zip"]);
        var backend = CreateBackend("gcs://bucket", handler);

        var names = (await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false))
            .Select(e => e.Name)
            .ToArray();

        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("/", handler.Requests[0].Delimiter);
        CollectionAssert.AreEqual(new[] { "a.zip" }, names);
    }

    [Test]
    public async Task List_SkipsNestedAndPlaceholderItemsReturnedByServer()
    {
        var handler = new FakeGcsHandler(["backup/a.zip", "backup/", "backup/sub/c.zip", "other/d.zip"], ignoreDelimiter: true);
        var backend = CreateBackend("gcs://bucket/backup", handler);

        var names = (await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false))
            .Select(e => e.Name)
            .ToArray();

        CollectionAssert.AreEqual(new[] { "a.zip" }, names);
    }

    [Test]
    public async Task List_Pagination_PreservesDelimiterOnSubsequentPages()
    {
        var handler = new FakeGcsHandler(["backup/a.zip", "backup/b.zip", "backup/sub/c.zip"], pageSize: 1);
        var backend = CreateBackend("gcs://bucket/backup", handler);

        var names = (await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false))
            .Select(e => e.Name)
            .ToArray();

        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("/", handler.Requests[0].Delimiter);
        Assert.AreEqual("/", handler.Requests[1].Delimiter);
        Assert.AreEqual("1", handler.Requests[1].PageToken);
        CollectionAssert.AreEqual(new[] { "a.zip", "b.zip" }, names);
    }
}
