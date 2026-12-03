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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Backend.Box;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Box rejects an offset above 9999 in offset paging, so a backup folder with
/// more than 10000 files could not be listed. These tests serve a large folder
/// from a stub that follows the documented paging rules, so no network or
/// credentials are needed.
/// </summary>
[TestFixture]
public class BoxLargeFolderListTests
{
    /// <summary>
    /// A host that cannot be resolved, so a request that is not stubbed fails
    /// instead of reaching the real OAuth service
    /// </summary>
    private const string OAuthUrl = "http://oauth.invalid/token";
    private const string ItemsUrlPrefix = "https://api.box.com/2.0/folders/";
    private const string TargetFolderId = "100";

    /// <summary>
    /// The largest offset Box accepts in offset paging
    /// </summary>
    private const int MaxOffset = 9999;

    /// <summary>
    /// Serves a root folder holding "target", and "target" holding the given number of files.
    /// Offset paging fails above <see cref="MaxOffset"/>, as Box documents it.
    /// Marker paging hands out the next position as an opaque marker.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly int _fileCount;

        public readonly List<Uri> ItemRequests = new();

        public StubHandler(int fileCount)
            => _fileCount = fileCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var url = uri.ToString();

            if (url.StartsWith(OAuthUrl, StringComparison.Ordinal))
                return Task.FromResult(Json("{\"access_token\":\"test-token\",\"expires\":3600}"));

            if (!url.StartsWith(ItemsUrlPrefix, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            ItemRequests.Add(uri);
            var id = url[ItemsUrlPrefix.Length..].Split('/')[0];
            var entries = id == "0"
                ? new[] { "{\"type\":\"folder\",\"id\":\"" + TargetFolderId + "\",\"name\":\"target\"}" }
                : id == TargetFolderId
                    ? Enumerable.Range(0, _fileCount).Select(i => $"{{\"type\":\"file\",\"id\":\"f{i}\",\"name\":\"{FileName(i)}\",\"size\":1}}").ToArray()
                    : [];

            var query = HttpUtility.ParseQueryString(uri.Query);
            var limit = int.Parse(query["limit"] ?? "100");

            if (query["usemarker"] == "true")
            {
                var start = string.IsNullOrEmpty(query["marker"]) ? 0 : int.Parse(query["marker"]!.Substring("pos-".Length));
                var page = entries.Skip(start).Take(limit).ToArray();
                var next = start + page.Length < entries.Length ? $"\"pos-{start + page.Length}\"" : "null";
                return Task.FromResult(Json($"{{\"entries\":[{string.Join(",", page)}],\"limit\":{limit},\"next_marker\":{next}}}"));
            }

            var offset = int.Parse(query["offset"] ?? "0");
            if (offset > MaxOffset)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"type\":\"error\",\"status\":400,\"code\":\"bad_request\",\"message\":\"offset too large\"}", Encoding.UTF8, "application/json")
                });

            var slice = entries.Skip(offset).Take(limit);
            return Task.FromResult(Json($"{{\"total_count\":{entries.Length},\"offset\":{offset},\"limit\":{limit},\"entries\":[{string.Join(",", slice)}]}}"));
        }

        private static HttpResponseMessage Json(string body)
            => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static string FileName(int i)
        => $"duplicati-b{i:D6}.dblock.zip.aes";

    private static BoxBackend CreateBackend(StubHandler handler)
        => new BoxBackend("box://target", new Dictionary<string, string?>
        {
            ["authid"] = "test-authid",
            ["oauth-url"] = OAuthUrl
        }, new HttpClient(handler));

    private static async Task<List<string>> ListNamesAsync(BoxBackend backend)
    {
        var names = new List<string>();
        await foreach (var e in backend.ListAsync(CancellationToken.None))
            names.Add(e.Name);
        return names;
    }

    [Test]
    [Category("Backend")]
    public async Task FolderWithMoreThanTenThousandFilesIsListedCompletely()
    {
        const int count = 10500;
        var handler = new StubHandler(count);
        using var backend = CreateBackend(handler);

        var names = await ListNamesAsync(backend);

        Assert.AreEqual(count, names.Count, "Every file in the folder should be listed");
        CollectionAssert.AreEquivalent(Enumerable.Range(0, count).Select(FileName), names);
        Assert.IsFalse(handler.ItemRequests.Any(u => HttpUtility.ParseQueryString(u.Query)["offset"] != null),
            "Listing should not use offset paging, which Box limits to offsets up to 9999");
    }
}
