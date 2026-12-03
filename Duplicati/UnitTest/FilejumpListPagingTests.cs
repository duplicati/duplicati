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
using Duplicati.Library.Backend;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The listing stopped on a page with fewer entries than "per_page", even when the
/// response named a next page. A server that sends fewer entries per page than asked
/// for, as DrimeCloud on the same API was seen to do, would then cut the listing short.
/// </summary>
[TestFixture]
[Category("Backend")]
public class FilejumpListPagingTests
{
    /// <summary>The folder the backend is configured for</summary>
    private const long FolderId = 7;

    /// <summary>
    /// Serves a folder "backup" in the root, holding the given files. Pages hold at most
    /// <see cref="ServerCap"/> entries, and "per_page" echoes what was asked for.
    /// </summary>
    private sealed class CappedDrive : HttpMessageHandler
    {
        public const int ServerCap = 100;

        private readonly string[] _files;
        private readonly int _otherRootFolders;

        public CappedDrive(string[] files, int otherRootFolders = 0)
        {
            _files = files;
            _otherRootFolders = otherRootFolders;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method != HttpMethod.Get || !uri.AbsolutePath.EndsWith("/drive/file-entries", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });

            var query = HttpUtility.ParseQueryString(uri.Query);
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["perPage"] ?? "50");
            var parent = query["parentIds"];

            var entries = string.IsNullOrEmpty(parent)
                ? Enumerable.Range(0, _otherRootFolders).Select(i => $"{{\"id\":{2000 + i},\"name\":\"other-{i}\",\"type\":\"folder\"}}")
                    .Append($"{{\"id\":{FolderId},\"name\":\"backup\",\"type\":\"folder\"}}").ToArray()
                : parent == FolderId.ToString()
                    ? _files.Select((name, i) => $"{{\"id\":{1000 + i},\"name\":\"{name}\",\"type\":\"file\",\"file_size\":1,\"parent_id\":{FolderId}}}").ToArray()
                    : [];

            var size = Math.Min(perPage, ServerCap);
            var slice = entries.Skip((page - 1) * size).Take(size).ToArray();
            var next = page * size < entries.Length ? (page + 1).ToString() : "null";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"data\":[{string.Join(",", slice)}],\"current_page\":{page},\"per_page\":{perPage},\"next_page\":{next}}}",
                    Encoding.UTF8, "application/json")
            });
        }
    }

    [Test]
    public async Task EveryFileIsListedWhenTheServerSendsShorterPagesThanAskedFor()
    {
        var files = Enumerable.Range(0, 350).Select(i => $"duplicati-b{i:D6}.dblock.zip.aes").ToArray();
        using var backend = new Filejump("filejump://backup", new Dictionary<string, string?> { ["api-token"] = "test-token" }, new CappedDrive(files));

        var names = new List<string>();
        await foreach (var e in backend.ListAsync(CancellationToken.None))
            names.Add(e.Name);

        Assert.That(names, Is.EquivalentTo(files), "Every file in the folder should be listed");
    }

    [Test]
    public async Task TheFolderIsFoundWhenTheServerSendsShorterPagesThanAskedFor()
    {
        // The folder comes after 250 other folders, so it is on the third page of 100
        var files = new[] { "duplicati-b000001.dblock.zip.aes" };
        using var backend = new Filejump("filejump://backup", new Dictionary<string, string?> { ["api-token"] = "test-token" }, new CappedDrive(files, otherRootFolders: 250));

        var names = new List<string>();
        await foreach (var e in backend.ListAsync(CancellationToken.None))
            names.Add(e.Name);

        Assert.That(names, Is.EquivalentTo(files), "The configured folder should be found and listed");
    }
}
