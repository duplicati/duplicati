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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Backblaze;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// With --b2-download-url, files are downloaded from that address instead of
/// the download URL that B2 gives for the account, for example through a custom domain.
/// </summary>
[TestFixture]
[Category("Backend")]
public class B2DownloadUrlTests
{
    private const string Content = "file content";

    /// <summary>
    /// Answers the B2 API for one bucket holding one file, and serves that file from any host
    /// </summary>
    private sealed class StubB2 : HttpMessageHandler
    {
        public List<string> Downloads { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            return Task.FromResult(uri.AbsolutePath.Split('/').Last() switch
            {
                "b2_authorize_account" => Json("{\"accountId\":\"acc\",\"apiUrl\":\"https://api.b2.invalid\",\"authorizationToken\":\"token\",\"downloadUrl\":\"https://f000.b2.invalid\"}"),
                "b2_list_buckets" => Json("{\"buckets\":[{\"accountId\":\"acc\",\"bucketId\":\"b1\",\"bucketName\":\"mybucket\",\"bucketType\":\"allPrivate\"}]}"),
                "b2_list_file_versions" => Json("{\"files\":[{\"fileId\":\"id1\",\"fileName\":\"backup/listed.zip\",\"action\":\"upload\",\"size\":12,\"uploadTimestamp\":1}],\"nextFileName\":null,\"nextFileId\":null}"),
                _ => Download(uri)
            });
        }

        private HttpResponseMessage Download(System.Uri uri)
        {
            Downloads.Add(uri.AbsoluteUri);
            return uri.AbsoluteUri.EndsWith("fileId=id1") || uri.AbsolutePath.EndsWith("/backup/unlisted.zip")
                ? new(HttpStatusCode.OK) { Content = new StringContent(Content) }
                : new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static B2 CreateBackend(StubB2 stub, string? downloadUrl)
    {
        var options = new Dictionary<string, string?> { ["b2-accountid"] = "acc", ["b2-applicationkey"] = "key" };
        if (downloadUrl != null)
            options["b2-download-url"] = downloadUrl;
        return new B2("b2://mybucket/backup", options, stub);
    }

    private static async Task<string> GetAsync(B2 backend, string name)
    {
        using var stream = new MemoryStream();
        await backend.GetAsync(name, stream, CancellationToken.None);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [TestCase(null, "https://f000.b2.invalid/b2api/v1/b2_download_file_by_id?fileId=id1")]
    [TestCase("", "https://f000.b2.invalid/b2api/v1/b2_download_file_by_id?fileId=id1")]
    [TestCase("https://files.example.invalid", "https://files.example.invalid/b2api/v1/b2_download_file_by_id?fileId=id1")]
    [TestCase("https://files.example.invalid/", "https://files.example.invalid/b2api/v1/b2_download_file_by_id?fileId=id1")]
    public async Task AListedFileIsDownloadedFromTheDownloadUrl(string? option, string expected)
    {
        var stub = new StubB2();
        using var backend = CreateBackend(stub, option);

        Assert.That(await GetAsync(backend, "listed.zip"), Is.EqualTo(Content));
        Assert.That(stub.Downloads, Is.EqualTo(new[] { expected }));
    }

    [TestCase(null, "https://f000.b2.invalid/backup/unlisted.zip")]
    [TestCase("https://files.example.invalid/", "https://files.example.invalid/backup/unlisted.zip")]
    public async Task AFileThatIsNotListedIsDownloadedByNameFromTheDownloadUrl(string? option, string expected)
    {
        var stub = new StubB2();
        using var backend = CreateBackend(stub, option);

        Assert.That(await GetAsync(backend, "unlisted.zip"), Is.EqualTo(Content));
        Assert.That(stub.Downloads, Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void AMissingFileIsReportedAsMissingWithTheDownloadUrl()
    {
        var stub = new StubB2();
        using var backend = CreateBackend(stub, "https://files.example.invalid");

        Assert.ThrowsAsync<FileMissingException>(() => GetAsync(backend, "missing.zip"));
        Assert.That(stub.Downloads, Is.EqualTo(new[] { "https://files.example.invalid/backup/missing.zip" }));
    }
}
