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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Backblaze;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// B2 lists all versions of a file, including the markers that hide it and large files that are not finished.
/// These have no content, but were taken as the newest version, so a hidden file was listed with a size of zero.
/// </summary>
[TestFixture]
[Category("Backend")]
public class B2HiddenFileTests
{
    /// <summary>
    /// Answers the B2 API for one bucket holding the given versions, one per page, and serves the content of the uploaded ones
    /// </summary>
    private sealed class StubB2(params (string Name, string Action, long Timestamp)[] versions) : HttpMessageHandler
    {
        public List<string> Copied { get; } = [];
        public List<string> Deleted { get; } = [];
        public List<string> Downloads { get; } = [];
        public Dictionary<string, string> CachedByName { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            async Task<JsonNode> Body() => JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;

            var uri = request.RequestUri!;
            switch (uri.AbsolutePath.Split('/').Last())
            {
                case "b2_authorize_account":
                    return Json("{\"accountId\":\"acc\",\"apiUrl\":\"https://api.b2.invalid\",\"authorizationToken\":\"token\",\"downloadUrl\":\"https://f000.b2.invalid\"}");
                case "b2_list_buckets":
                    return Json("{\"buckets\":[{\"accountId\":\"acc\",\"bucketId\":\"b1\",\"bucketName\":\"mybucket\",\"bucketType\":\"allPrivate\"}]}");
                case "b2_list_file_versions":
                    return Json(Page((await Body())["startFileId"]?.GetValue<string>()));
                case "b2_get_upload_url":
                    return Json("{\"bucketId\":\"b1\",\"uploadUrl\":\"https://upload.b2.invalid/upload\",\"authorizationToken\":\"token\"}");
                case "upload":
                    return Json("{\"fileId\":\"new\",\"fileName\":\"backup/a.zip\",\"contentLength\":3}");
                case "b2_copy_file":
                    Copied.Add((await Body())["sourceFileId"]!.GetValue<string>());
                    return Json("{}");
                case "b2_delete_file_version":
                    Deleted.Add((await Body())["fileId"]!.GetValue<string>());
                    return Json("{}");
                case "b2_download_file_by_id":
                    Downloads.Add(uri.AbsoluteUri);
                    return versions.Any(x => x.Action == "upload" && uri.Query == $"?fileId={Id(x)}")
                        ? new(HttpStatusCode.OK) { Content = new StringContent(uri.Query) }
                        : new(HttpStatusCode.BadRequest);
                default:
                    Downloads.Add(uri.AbsoluteUri);
                    return CachedByName.TryGetValue(uri.AbsolutePath, out var content)
                        ? new(HttpStatusCode.OK) { Content = new StringContent(content) }
                        : new(HttpStatusCode.NotFound);
            }
        }

        private static string Id((string Name, string Action, long Timestamp) version)
            => $"{version.Name}-{version.Action}-{version.Timestamp}";

        private string Page(string? startId)
        {
            var index = startId == null ? 0 : versions.ToList().FindIndex(x => Id(x) == startId);
            var file = versions[index];
            var size = file.Action == "upload" ? 10 * file.Timestamp : 0;
            var next = index + 1 < versions.Length
                ? $"\"nextFileName\":\"backup/{versions[index + 1].Name}\",\"nextFileId\":\"{Id(versions[index + 1])}\""
                : "\"nextFileName\":null,\"nextFileId\":null";
            return $"{{\"files\":[{{\"fileId\":\"{Id(file)}\",\"fileName\":\"backup/{file.Name}\",\"action\":\"{file.Action}\",\"size\":{size},\"uploadTimestamp\":{file.Timestamp}}}],{next}}}";
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static B2 CreateBackend(StubB2 stub)
        => CreateBackend(stub, null);

    private static B2 CreateBackend(StubB2 stub, string? downloadUrl)
    {
        var options = new Dictionary<string, string?> { ["b2-accountid"] = "acc", ["b2-applicationkey"] = "key" };
        if (downloadUrl != null)
            options["b2-download-url"] = downloadUrl;
        return new B2("b2://mybucket/backup", options, stub);
    }

    private static async Task<string[]> ListAsync(StubB2 stub)
    {
        using var backend = CreateBackend(stub);
        return await backend.ListAsync(CancellationToken.None).Select(x => $"{x.Name}:{x.Size}").ToArrayAsync();
    }

    private static async Task<string> GetAsync(B2 backend, string name)
    {
        using var stream = new MemoryStream();
        await backend.GetAsync(name, stream, CancellationToken.None);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<string> GetAsync(StubB2 stub, string name)
    {
        using var backend = CreateBackend(stub);
        return await GetAsync(backend, name);
    }

    private static StubB2 HiddenFile()
        => new(("a.zip", "hide", 2), ("a.zip", "upload", 1), ("b.zip", "upload", 1));

    [Test]
    public async Task AHiddenFileIsNotListedAsync()
        => Assert.That(await ListAsync(HiddenFile()), Is.EqualTo(new[] { "b.zip:10" }));

    [Test]
    public async Task AFileUploadedAgainAfterItWasHiddenIsListedAsync()
    {
        var stub = new StubB2(("a.zip", "upload", 3), ("a.zip", "hide", 2), ("a.zip", "upload", 1));

        Assert.That(await ListAsync(stub), Is.EqualTo(new[] { "a.zip:30" }));
        Assert.That(await GetAsync(stub, "a.zip"), Is.EqualTo("?fileId=a.zip-upload-3"));
    }

    [Test]
    public async Task AnUnfinishedLargeFileIsNotListedAsync()
        => Assert.That(await ListAsync(new(("a.zip", "start", 1), ("b.zip", "upload", 1))), Is.EqualTo(new[] { "b.zip:10" }));

    [Test]
    public async Task AnUnfinishedLargeFileDoesNotReplaceTheFileAsync()
    {
        var stub = new StubB2(("a.zip", "start", 2), ("a.zip", "upload", 1));

        Assert.That(await ListAsync(stub), Is.EqualTo(new[] { "a.zip:10" }));
        Assert.That(await GetAsync(stub, "a.zip"), Is.EqualTo("?fileId=a.zip-upload-1"));
    }

    [Test]
    public void AHiddenFileIsReportedAsMissing()
    {
        Assert.ThrowsAsync<FileMissingException>(() => GetAsync(HiddenFile(), "a.zip"));

        using var backend = CreateBackend(HiddenFile());
        Assert.ThrowsAsync<FileMissingException>(() => backend.GetObjectLockUntilAsync("a.zip", CancellationToken.None));
        Assert.ThrowsAsync<FileMissingException>(() => backend.RenameAsync("a.zip", "c.zip", CancellationToken.None));
    }

    [Test]
    public async Task UploadingAHiddenFileRemovesItsOldVersionsAsync()
    {
        var stub = HiddenFile();
        using var backend = CreateBackend(stub);
        using var stream = new MemoryStream([1, 2, 3]);

        await backend.PutAsync("a.zip", stream, CancellationToken.None);

        Assert.That(stub.Deleted, Is.EqualTo(new[] { "a.zip-upload-1", "a.zip-hide-2" }));
    }

    [Test]
    public async Task RenamingPreservesUnfinishedLargeFileAsync()
    {
        var stub = new StubB2(("a.zip", "start", 2), ("a.zip", "upload", 1));
        using var backend = CreateBackend(stub);

        await backend.RenameAsync("a.zip", "c.zip", CancellationToken.None);

        Assert.That(stub.Copied, Is.EqualTo(new[] { "a.zip-upload-1" }));
        Assert.That(stub.Deleted, Is.EqualTo(new[] { "a.zip-upload-1" }));
    }

    [Test]
    public async Task RenamingRemovesOlderVersionsWithoutCancellingUnfinishedLargeFileAsync()
    {
        var stub = new StubB2(("a.zip", "start", 4), ("a.zip", "upload", 3), ("a.zip", "hide", 2), ("a.zip", "upload", 1));
        using var backend = CreateBackend(stub);

        await backend.RenameAsync("a.zip", "c.zip", CancellationToken.None);

        Assert.That(stub.Copied, Is.EqualTo(new[] { "a.zip-upload-3" }));
        Assert.That(stub.Deleted, Is.EqualTo(new[] { "a.zip-upload-1", "a.zip-hide-2", "a.zip-upload-3" }));
    }

    [TestCase(null)]
    [TestCase("https://files.example.invalid")]
    public void AHiddenFileDoesNotFallBackToNameDownload(string? downloadUrl)
    {
        var stub = HiddenFile();
        stub.CachedByName["/backup/a.zip"] = "old content";
        using var backend = CreateBackend(stub, downloadUrl);

        Assert.ThrowsAsync<FileMissingException>(() => GetAsync(backend, "a.zip"));
        Assert.That(stub.Downloads, Is.Empty);
    }

    [Test]
    public void AnUnfinishedLargeFileWithoutUploadDoesNotFallBackToNameDownload()
    {
        var stub = new StubB2(("a.zip", "start", 1), ("b.zip", "upload", 1));
        stub.CachedByName["/backup/a.zip"] = "old content";
        using var backend = CreateBackend(stub, "https://files.example.invalid");

        Assert.ThrowsAsync<FileMissingException>(() => GetAsync(backend, "a.zip"));
        Assert.That(stub.Downloads, Is.Empty);
    }

    [TestCase(null, "https://f000.b2.invalid/backup/unlisted.zip")]
    [TestCase("https://files.example.invalid", "https://files.example.invalid/backup/unlisted.zip")]
    public async Task AnUnlistedFileStillFallsBackToNameDownloadAsync(string? downloadUrl, string expectedUrl)
    {
        var stub = HiddenFile();
        stub.CachedByName["/backup/unlisted.zip"] = "unlisted content";
        using var backend = CreateBackend(stub, downloadUrl);

        Assert.That(await GetAsync(backend, "unlisted.zip"), Is.EqualTo("unlisted content"));
        Assert.That(stub.Downloads, Is.EqualTo(new[] { expectedUrl }));
    }
}
