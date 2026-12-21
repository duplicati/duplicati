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
    /// and no body, as Swift does for a missing folder.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly SortedDictionary<string, string> _objects;
        private readonly List<(string Method, string Url, string? ContentType)> _requests = new();

        public StubHandler(IEnumerable<(string Name, string Content)> objects)
            => _objects = new SortedDictionary<string, string>(objects.ToDictionary(x => x.Name, x => x.Content), StringComparer.Ordinal);

        public IReadOnlyList<(string Method, string Url, string? ContentType)> Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            if (url.StartsWith(AuthUri, StringComparison.Ordinal))
                return Task.FromResult(Json(
                    HttpStatusCode.OK,
                    "{\"access\":{\"token\":{\"id\":\"test-token\"}," +
                    "\"serviceCatalog\":[{\"type\":\"object-store\",\"endpoints\":[{\"publicURL\":\"" + StorageEndpoint + "\"}]}]}}"));

            _requests.Add((request.Method.ToString(), url, request.Content?.Headers.ContentType?.MediaType));

            if (request.Method == HttpMethod.Put)
            {
                var body = request.Content == null ? "" : new StreamReader(request.Content.ReadAsStream(cancellationToken)).ReadToEnd();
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
                .Select(x => withDelimiter && x.EndsWith('/')
                    ? $"{{\"subdir\":\"{x}\"}}"
                    : $"{{\"name\":\"{x}\",\"bytes\":{(x.EndsWith('/') ? 0 : 1)},\"last_modified\":\"2026-12-01T10:00:00.000000\"}}")
                .ToArray();

            if (page.Length == 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

            return Task.FromResult(Json(HttpStatusCode.OK, $"[{string.Join(",", page)}]"));
        }

        /// <summary>
        /// Extracts the object name from a request to the storage endpoint
        /// </summary>
        private static string PathFromUrl(string url)
        {
            var path = url.Substring(StorageEndpoint.Length + 1);
            return Uri.UnescapeDataString(path.Split('?')[0]);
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
    }

    [Test]
    [Category("Backend")]
    public async Task RedundantTrailingSlashesInThePathAreNormalized()
    {
        // Redundant trailing slashes would otherwise produce empty segments,
        // so the marker must go to the folder path with a single slash
        var handler = new StubHandler([]);
        using var backend = new OpenStackStorage($"openstack://{Container}/folder//", Options(), handler);

        await backend.CreateFolderAsync(CancellationToken.None);

        var marker = handler.Requests.Last(x => x.Method == "PUT");
        Assert.AreEqual($"{StorageEndpoint}/{Container}/folder%2F", marker.Url, "The marker should be created for the normalized folder path");
    }
}
