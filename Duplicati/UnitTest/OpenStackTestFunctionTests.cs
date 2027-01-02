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
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Backend.OpenStack;
using Duplicati.Library.Interface;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Swift reports a missing folder as a success with an empty listing, so the
/// test function must verify the folder's existence itself. These tests serve
/// the responses from a stub that follows the Object Storage API, so no
/// network or credentials are needed.
/// </summary>
[TestFixture]
public class OpenStackTestFunctionTests
{
    private const string Container = "duplicati-container";
    private const string StorageEndpoint = "https://swift.invalid/v1/AUTH_test";
    private const string AuthUri = "https://keystone.invalid/v2.0";

    /// <summary>
    /// Serves the auth response, a listing filtered by the request prefix, and
    /// an object store for uploads. A listing with no rows is answered with 204
    /// and no body, as Swift does for a missing folder. A put carrying
    /// If-None-Match is create-only: an object already at the key is answered
    /// with 412 and is not replaced.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly SortedDictionary<string, string> _objects;
        private readonly List<(string Method, string Url, string? ContentType, string? IfNoneMatch)> _requests = new();

        public StubHandler(IEnumerable<(string Name, string Content)> objects)
            => _objects = new SortedDictionary<string, string>(objects.ToDictionary(x => x.Name, x => x.Content), StringComparer.Ordinal);

        public IReadOnlyList<(string Method, string Url, string? ContentType, string? IfNoneMatch)> Requests => _requests;

        public IReadOnlyDictionary<string, string> Objects => _objects;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            if (url.StartsWith(AuthUri, StringComparison.Ordinal))
                return Task.FromResult(Json(
                    HttpStatusCode.OK,
                    "{\"access\":{\"token\":{\"id\":\"test-token\"}," +
                    "\"serviceCatalog\":[{\"type\":\"object-store\",\"endpoints\":[{\"publicURL\":\"" + StorageEndpoint + "\"}]}]}}"));

            var ifNoneMatch = request.Headers.TryGetValues("If-None-Match", out var values)
                ? values.FirstOrDefault()
                : null;
            _requests.Add((request.Method.ToString(), url, request.Content?.Headers.ContentType?.MediaType, ifNoneMatch));

            if (request.Method == HttpMethod.Put)
            {
                var body = request.Content == null ? "" : new StreamReader(request.Content.ReadAsStream(cancellationToken)).ReadToEnd();
                if (ifNoneMatch == "*" && _objects.ContainsKey(PathFromUrl(url)))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
                _objects[PathFromUrl(url)] = body;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            }

            if (request.Method == HttpMethod.Delete)
            {
                if (!_objects.Remove(PathFromUrl(url)))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.Query == "")
            {
                if (!_objects.TryGetValue(PathFromUrl(url), out var content))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(content, Encoding.UTF8, "application/octet-stream")
                });
            }

            // Listing request
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var limit = int.Parse(query["limit"] ?? "10000");
            var prefix = query["prefix"] ?? "";
            var marker = query["marker"];
            var withDelimiter = query["delimiter"] != null;

            var page = _objects.Keys
                .Where(x => x.StartsWith(prefix, StringComparison.Ordinal))
                .Where(x => string.IsNullOrEmpty(marker) || string.CompareOrdinal(x, marker) > 0)
                .Take(limit)
                // Swift only groups what has the delimiter after the prefix, so an object
                // that is named exactly like the prefix is listed as an object
                .Select(x => withDelimiter && x.Length > prefix.Length && x.EndsWith('/')
                    ? $"{{\"subdir\":\"{x}\"}}"
                    : $"{{\"name\":\"{x}\",\"bytes\":{(x.EndsWith('/') ? 0 : 1)},\"last_modified\":\"2026-12-01T10:00:00.000000\"}}")
                .ToArray();

            if (page.Length == 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

            return Task.FromResult(Json(HttpStatusCode.OK, $"[{string.Join(",", page)}]"));
        }

        /// <summary>
        /// Extracts the object name from a request to the storage endpoint.
        /// The container is not part of the object name: a request to
        /// "{StorageEndpoint}/{Container}/folder/" names the object "folder/",
        /// the same key the requests are seeded with.
        /// </summary>
        private static string PathFromUrl(string url)
        {
            var path = url.Substring(StorageEndpoint.Length + 1);
            var name = Uri.UnescapeDataString(path.Split('?')[0]);
            return name.StartsWith(Container + "/", StringComparison.Ordinal)
                ? name.Substring(Container.Length + 1)
                : name;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static Dictionary<string, string?> Options()
        => new()
        {
            ["auth-username"] = "user",
            ["auth-password"] = "pass",
            ["openstack-tenant-name"] = "tenant",
            ["openstack-authuri"] = AuthUri
        };

    [Test]
    [Category("Backend")]
    public void TestReportsMissingFolderWhenTheListingIsEmpty()
    {
        // Swift returns success for a listing of a missing folder, so the
        // test function must report the folder as missing itself
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), new StubHandler([]));

        Assert.ThrowsAsync<FolderMissingException>(() => backend.TestAsync(false, CancellationToken.None));
    }

    [Test]
    [Category("Backend")]
    public async Task TestPassesWhenTheFolderHasAMarkerObject()
    {
        // A folder that exists only as a zero-byte marker object named like
        // the folder path must be found as well
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), new StubHandler([("folder/", "")]));

        await backend.TestAsync(false, CancellationToken.None);
    }

    [Test]
    [Category("Backend")]
    public async Task TheFolderMarkerIsNotListedAsAFile()
    {
        // Swift lists the marker object "folder/" together with the objects of the folder.
        // Without its prefix the name is empty, and it must not be reported as a file.
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), new StubHandler([("folder/", ""), ("folder/file.txt", "data")]));

        var names = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            names.Add(entry.Name);

        Assert.AreEqual(new[] { "file.txt" }, names.ToArray());
    }

    [Test]
    [Category("Backend")]
    public async Task TheListingIsEmptyAfterTheFolderIsCreated()
    {
        var handler = new StubHandler([]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), handler);

        await backend.CreateFolderAsync(CancellationToken.None);
        Assert.IsTrue(handler.Objects.ContainsKey("folder/"), "The marker should be stored");

        var names = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            names.Add(entry.Name);

        Assert.IsEmpty(names);
    }

    [Test]
    [Category("Backend")]
    public async Task TestPassesWhenTheFolderHasContent()
    {
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), new StubHandler([("folder/file.txt", "data")]));

        await backend.TestAsync(false, CancellationToken.None);
    }

    [Test]
    [Category("Backend")]
    public async Task TestPassesForTheContainerRootWithoutAPrefix()
    {
        // Without a prefix, the container is the folder, and a missing
        // container makes the listing throw a FolderMissingException already
        using var backend = new OpenStackStorage($"openstack://{Container}", Options(), new StubHandler([]));

        await backend.TestAsync(false, CancellationToken.None);
    }

    [Test]
    [Category("Backend")]
    public void TestReportsMissingFolderInReadWriteMode()
    {
        // The write test succeeds because Swift creates folders implicitly,
        // so the folder check must run after the write test as well
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), new StubHandler([]));

        Assert.ThrowsAsync<FolderMissingException>(() => backend.TestAsync(true, CancellationToken.None));
    }

    [Test]
    [Category("Backend")]
    public async Task CreateFolderWritesTheContainerAndTheFolderMarker()
    {
        var handler = new StubHandler([]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), handler);

        await backend.CreateFolderAsync(CancellationToken.None);

        var puts = handler.Requests.Where(x => x.Method == "PUT").ToList();
        Assert.AreEqual(2, puts.Count, "The container and the folder marker should be created");
        Assert.AreEqual($"{StorageEndpoint}/{Container}", puts[0].Url, "The container should be created first");
        // The marker is an object named like the folder path, and object names are passed through UrlPathEncode
        Assert.AreEqual($"{StorageEndpoint}/{Container}/folder%2F", puts[1].Url, "The folder marker should be named like the folder path");
        Assert.AreEqual("application/directory", puts[1].ContentType, "The folder marker should use the directory content type");
        Assert.AreEqual("*", puts[1].IfNoneMatch, "The marker write must be create-only, so an object already at the key is not truncated");
    }

    [Test]
    [Category("Backend")]
    public async Task AMarkerPutDoesNotTruncateAnExistingObjectAtTheMarkerKey()
    {
        // An object can already sit at the marker key, with stored bytes. The
        // create-only write is refused with 412, and the call must treat that
        // as the marker being there already, not as an error.
        var handler = new StubHandler([("folder/", "pre-existing!")]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder", Options(), handler);

        await backend.CreateFolderAsync(CancellationToken.None);

        var marker = handler.Requests.Last(x => x.Method == "PUT");
        Assert.AreEqual($"{StorageEndpoint}/{Container}/folder%2F", marker.Url);
        Assert.AreEqual("*", marker.IfNoneMatch, "The marker write must be create-only");
        Assert.IsTrue(handler.Objects.TryGetValue("folder/", out var kept) && kept == "pre-existing!",
            "The object stored at the marker key must survive the call");
    }

    [Test]
    [Category("Backend")]
    public async Task RedundantTrailingSlashesInTheDestinationAreKept()
    {
        // Swift treats "folder//file" and "folder/file" as distinct keys, so
        // the configured spelling is kept: trimming it would move existing
        // destinations to a different prefix than their objects were stored
        // under, and the folder check would report them as missing.
        var handler = new StubHandler([]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder//", Options(), handler);

        await backend.CreateFolderAsync(CancellationToken.None);

        var marker = handler.Requests.Last(x => x.Method == "PUT");
        Assert.AreEqual($"{StorageEndpoint}/{Container}/folder%2F%2F", marker.Url, "The marker should be created for the configured prefix");
    }

    [Test]
    [Category("Backend")]
    public async Task ListingsKeepTheConfiguredPrefixForExistingDestinations()
    {
        var handler = new StubHandler([("folder//duplicati-b0.zip", "data")]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder//", Options(), handler);

        await backend.TestAsync(false, CancellationToken.None);

        var listing = handler.Requests.First(x => x.Method == "GET" && x.Url.Contains("format=json", StringComparison.Ordinal));
        Assert.AreEqual("folder//", HttpUtility.ParseQueryString(new Uri(listing.Url).Query)["prefix"],
            "The listing must look under the prefix the destination was created with");
    }

    [Test]
    [Category("Backend")]
    public async Task SlashOnlyPrefixDeletesTheConfiguredKeys()
    {
        // A path of only slashes is a prefix of leading slashes, not the
        // container root: "openstack://container//" addresses "/file", so a
        // delete of "file" must keep going to the same key an existing
        // destination stored its objects under.
        var handler = new StubHandler([("/file", "under the prefix"), ("file", "at the root")]);
        using var backend = new OpenStackStorage($"openstack://{Container}//", Options(), handler);

        await backend.DeleteAsync("file", CancellationToken.None);

        Assert.IsFalse(handler.Objects.ContainsKey("/file"), "The object under the configured prefix must be deleted");
        Assert.IsTrue(handler.Objects.TryGetValue("file", out var kept) && kept == "at the root",
            "The object without the leading slash is a different key and must survive");
    }
}
