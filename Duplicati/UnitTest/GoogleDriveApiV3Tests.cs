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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.GoogleDrive;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the requests that differ in version 3 of the Drive API (#4710): a file is named with
/// <c>name</c>, its parents are ids, an existing file is replaced with a PATCH that leaves the
/// parents out, the fields of a file are asked for, and the root folder is found with its alias
/// </summary>
[TestFixture]
public class GoogleDriveApiV3Tests
{
    /// <summary>
    /// A host that cannot be resolved, so a request that is not stubbed fails
    /// instead of reaching the real OAuth service
    /// </summary>
    private const string OAuthUrl = "http://oauth.invalid/token";

    /// <summary>The url handed out for the upload session</summary>
    private const string SessionUrl = "http://upload.invalid/session-1";

    private const string FileName = "duplicati-20230226T000000Z.dlist.zip.aes";

    /// <summary>A request the backend sent, with its body</summary>
    private sealed record SentRequest(HttpMethod Method, string Url, string? Body);

    /// <summary>
    /// Answers the Drive API with the folder "target" in the root, holding the files given,
    /// and records every request
    /// </summary>
    private sealed class StubHandler(string files) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (url.StartsWith(OAuthUrl, StringComparison.Ordinal))
                return Json("{\"access_token\":\"test-token\",\"expires\":3600}");

            var body = request.Content == null || url.StartsWith(SessionUrl, StringComparison.Ordinal)
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add(new SentRequest(request.Method, url, body));

            if (url.StartsWith(SessionUrl, StringComparison.Ordinal))
                return Json("{\"id\":\"new-id\",\"name\":\"uploaded\",\"mimeType\":\"application/octet-stream\",\"size\":\"3\"}");

            if (request.Headers.Contains("X-Upload-Content-Type"))
            {
                var resp = Json("{}");
                resp.Headers.Location = new Uri(SessionUrl);
                return resp;
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/drive/v3/files")
            {
                // The query is form encoded, so a space arrives as "+"
                var query = Uri.UnescapeDataString(request.RequestUri.Query).Replace('+', ' ');
                if (query.Contains("name = 'target'", StringComparison.Ordinal) && query.Contains("'root' in parents", StringComparison.Ordinal))
                    return Json("{\"files\":[{\"id\":\"folder-1\",\"name\":\"target\",\"mimeType\":\"application/vnd.google-apps.folder\"}]}");
                if (query.Contains("'folder-1' in parents", StringComparison.Ordinal))
                    return Json($"{{\"files\":[{files}]}}");
                return Json("{\"files\":[]}");
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/drive/v3/files")
                return Json("{\"id\":\"folder-1\",\"name\":\"target\",\"mimeType\":\"application/vnd.google-apps.folder\"}");

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body)
            => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>A file of version 3, which writes its size as a string</summary>
    private static string File(string id, string name, long size)
        => $"{{\"id\":\"{id}\",\"name\":\"{name}\",\"mimeType\":\"application/octet-stream\",\"size\":\"{size}\","
           + "\"createdTime\":\"2023-02-26T00:00:00.000Z\",\"modifiedTime\":\"2023-02-26T01:02:03.000Z\"}";

    private static (GoogleDrive Backend, StubHandler Handler) Create(string files = "")
    {
        var handler = new StubHandler(files);
        var backend = new GoogleDrive("googledrive://target", new Dictionary<string, string?>
        {
            ["authid"] = "test-authid",
            ["oauth-url"] = OAuthUrl
        }, new HttpClient(handler));
        return (backend, handler);
    }

    private static SentRequest UploadStart(StubHandler handler)
        => handler.Requests.Single(x => x.Url.StartsWith("https://www.googleapis.com/upload/drive/v3/files", StringComparison.Ordinal));

    [Test]
    [Category("Backend")]
    public async Task ANewFileIsCreatedInTheFolderByName()
    {
        var (backend, handler) = Create();
        using var _b = backend;

        await backend.PutAsync(FileName, new MemoryStream(new byte[3]), CancellationToken.None);

        var start = UploadStart(handler);
        Assert.AreEqual(HttpMethod.Post, start.Method);
        Assert.AreEqual("https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&supportsAllDrives=true&fields=id%2Cname%2CmimeType%2Csize%2CcreatedTime%2CmodifiedTime", start.Url);

        using var body = JsonDocument.Parse(start.Body!);
        Assert.AreEqual(FileName, body.RootElement.GetProperty("name").GetString());
        Assert.AreEqual("folder-1", body.RootElement.GetProperty("parents")[0].GetString());
        Assert.IsFalse(body.RootElement.TryGetProperty("title", out _), start.Body ?? "");
        Assert.IsFalse(body.RootElement.TryGetProperty("labels", out _), start.Body ?? "");
    }

    /// <summary>
    /// Drive refuses parents in an update, so a file that is replaced keeps its place
    /// and the request leaves them out
    /// </summary>
    [Test]
    [Category("Backend")]
    public async Task AnExistingFileIsReplacedWithAPatchWithoutParents()
    {
        var (backend, handler) = Create(File("file-1", FileName, 10));
        using var _b = backend;

        await backend.PutAsync(FileName, new MemoryStream(new byte[3]), CancellationToken.None);

        var start = UploadStart(handler);
        Assert.AreEqual(HttpMethod.Patch, start.Method);
        Assert.That(start.Url, Does.StartWith("https://www.googleapis.com/upload/drive/v3/files/file-1?"));

        using var body = JsonDocument.Parse(start.Body!);
        Assert.AreEqual(FileName, body.RootElement.GetProperty("name").GetString());
        Assert.IsFalse(body.RootElement.TryGetProperty("parents", out _), start.Body ?? "");
        Assert.IsFalse(body.RootElement.TryGetProperty("id", out _), start.Body ?? "");
    }

    /// <summary>
    /// The listing asks for the fields it reads, as version 3 leaves them out otherwise,
    /// and reads the size that is written as a string
    /// </summary>
    [Test]
    [Category("Backend")]
    public async Task AListingReadsTheFieldsItAsksFor()
    {
        var (backend, handler) = Create(File("file-1", FileName, 10));
        using var _b = backend;

        var entries = await backend.ListAsync(CancellationToken.None).ToListAsync();

        var entry = entries.Single();
        Assert.AreEqual(FileName, entry.Name);
        Assert.AreEqual(10, entry.Size);
        Assert.AreEqual(new DateTime(2023, 2, 26, 1, 2, 3, DateTimeKind.Utc), entry.LastModification.ToUniversalTime());

        var listing = handler.Requests.Last(x => x.Method == HttpMethod.Get);
        Assert.That(listing.Url, Does.Contain("fields=nextPageToken%2Cfiles%28id%2Cname%2CmimeType%2Csize%2CcreatedTime%2CmodifiedTime%29"));
    }

    /// <summary>
    /// The root folder is found with its alias, so no request asks the user's drive about itself
    /// </summary>
    [Test]
    [Category("Backend")]
    public async Task TheRootFolderIsFoundWithItsAlias()
    {
        var (backend, handler) = Create();
        using var _b = backend;

        await backend.ListAsync(CancellationToken.None).ToListAsync();

        Assert.IsFalse(handler.Requests.Any(x => x.Url.Contains("/about", StringComparison.Ordinal)), string.Join(", ", handler.Requests.Select(x => x.Url)));
        Assert.That(Uri.UnescapeDataString(handler.Requests.First().Url).Replace('+', ' '), Does.Contain("'root' in parents"));
    }

    [Test]
    [Category("Backend")]
    public async Task AFolderIsCreatedWithItsParentId()
    {
        var handler = new StubHandler("");
        using var backend = new GoogleDrive("googledrive://target/sub", new Dictionary<string, string?>
        {
            ["authid"] = "test-authid",
            ["oauth-url"] = OAuthUrl
        }, new HttpClient(handler));

        await backend.CreateFolderAsync(CancellationToken.None);

        var create = handler.Requests.Single(x => x.Method == HttpMethod.Post);
        Assert.AreEqual("https://www.googleapis.com/drive/v3/files?supportsAllDrives=true", create.Url);
        using var body = JsonDocument.Parse(create.Body!);
        Assert.AreEqual("sub", body.RootElement.GetProperty("name").GetString());
        Assert.AreEqual("application/vnd.google-apps.folder", body.RootElement.GetProperty("mimeType").GetString());
        Assert.AreEqual("folder-1", body.RootElement.GetProperty("parents")[0].GetString());
    }
}
