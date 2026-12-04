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
using Duplicati.Library.Backend.OpenStack;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The container listing is paged with a marker. When the objects fill the last page
/// exactly, the next request is answered with 204 and no body, and with the delimiter
/// a page can end with a folder row, which has a subdir and no name. These tests serve the listing from a stub that follows
/// the Object Storage API, so no network or credentials are needed.
/// </summary>
[TestFixture]
public class OpenStackListPagingTests
{
    private const string Container = "duplicati-container";
    private const string StorageEndpoint = "https://swift.invalid/v1/AUTH_test";
    private const string AuthUri = "https://keystone.invalid/v2.0";

    /// <summary>
    /// Serves a sorted list of rows, each either an object name or a folder ("name/").
    /// A page holds at most the requested limit, and a request past the last row is answered with 204 and no body.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string[] _rows;

        public int ListRequests { get; private set; }

        public StubHandler(IEnumerable<string> rows)
            => _rows = rows.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            if (url.StartsWith(AuthUri, StringComparison.Ordinal))
                return Task.FromResult(Json(
                    "{\"access\":{\"token\":{\"id\":\"test-token\"}," +
                    "\"serviceCatalog\":[{\"type\":\"object-store\",\"endpoints\":[{\"publicURL\":\"" + StorageEndpoint + "\"}]}]}}"));

            ListRequests++;
            if (ListRequests > 1000)
                throw new InvalidOperationException("The listing does not end");

            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var limit = int.Parse(query["limit"] ?? "10000");
            var marker = query["marker"];

            var page = _rows
                .Where(x => string.IsNullOrEmpty(marker) || string.CompareOrdinal(x, marker) > 0)
                .Take(limit)
                .Select(x => x.EndsWith('/')
                    ? $"{{\"subdir\":\"{x}\"}}"
                    : $"{{\"name\":\"{x}\",\"bytes\":1,\"last_modified\":\"2026-12-01T10:00:00.000000\"}}")
                .ToArray();

            if (page.Length == 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

            return Task.FromResult(Json($"[{string.Join(",", page)}]"));
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static string FileName(int i)
        => $"duplicati-b{i:D6}.dblock.zip.aes";

    private static async Task<List<string>> ListNamesAsync(IEnumerable<string> rows)
    {
        var options = new Dictionary<string, string?>
        {
            ["auth-username"] = "user",
            ["auth-password"] = "pass",
            ["openstack-tenant-name"] = "tenant",
            ["openstack-authuri"] = AuthUri
        };

        using var backend = new OpenStackStorage($"openstack://{Container}", options, new StubHandler(rows));
        var names = new List<string>();
        await foreach (var e in backend.ListAsync(CancellationToken.None))
            names.Add(e.Name);
        return names;
    }

    [Test]
    [Category("Backend")]
    public async Task AFullLastPageEndsWithoutAnError()
    {
        // With exactly one full page, the next page is answered with 204 and no body
        var files = Enumerable.Range(0, 500).Select(FileName).ToArray();

        var names = await ListNamesAsync(files);

        CollectionAssert.AreEquivalent(files, names, "Every object in the container should be listed");
    }

    [Test]
    [Category("Backend")]
    public async Task APageThatEndsWithAFolderIsFollowedByTheRest()
    {
        // The folder sorts right after file 498, so it is the last row of the first
        // full page of 500, and the next page must start after it, not from the beginning
        var files = Enumerable.Range(0, 600).Select(FileName).ToArray();
        var rows = files.Concat(new[] { "duplicati-b000498/" }).ToArray();

        var names = await ListNamesAsync(rows);

        CollectionAssert.AreEquivalent(files, names, "Every object should be listed once, and the folder row skipped");
    }
}
