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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.Backend;
using Duplicati.Library.Backend.Box;
using Duplicati.Library.Backend.MicrosoftGraph;
using Duplicati.Library.Backend.OpenStack;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the JSON that the backends send, and how they read the replies
/// </summary>
[TestFixture]
[Category("Backend")]
public class BackendJsonTests
{
    private const string FileName = "日本語 & <old> \"1\"+.zip";
    private const string OAuthUrl = "http://oauth.invalid/token";
    private const string SiteId = "contoso-my.sharepoint.com,1111,2222";
    private const string DriveUrl = $"https://graph.microsoft.com/v1.0/sites/{SiteId}/drive";

    /// <summary>
    /// The replies for the start of a request, as the method and the url. The first match is used.
    /// </summary>
    private sealed class Server(params (string Request, string Reply)[] replies)
    {
        /// <summary>The requests with JSON, and their body</summary>
        public List<(string Request, string Body)> Json { get; } = [];

        public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = $"{request.Method} {request.RequestUri!.AbsoluteUri}";
            var content = request.Content is MultipartFormDataContent form ? form.First() : request.Content;
            if (content?.Headers.ContentType?.MediaType == "application/json")
                Json.Add((name, await content.ReadAsStringAsync(cancellationToken)));

            foreach (var (start, reply) in replies)
                if (name.StartsWith(start, StringComparison.Ordinal))
                    return Reply(HttpStatusCode.OK, reply);

            return name.StartsWith("POST " + OAuthUrl, StringComparison.Ordinal)
                ? Reply(HttpStatusCode.OK, """{"access_token":"test-token","expires":3600,"v2_authid":null}""")
                : Reply(HttpStatusCode.NotFound, """{"error":{"code":"itemNotFound","message":"見つかりません <a>","innerError":{}}}""");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        public void AssertJson(params (string Request, string Body)[] expected)
        {
            Assert.That(Json.Select(x => x.Request), Is.EqualTo(expected.Select(x => x.Request)));
            foreach (var (actual, body) in Json.Zip(expected))
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(actual.Body), JsonNode.Parse(body.Body)), $"{actual.Request}: {actual.Body}");
        }
    }

    private sealed class Handler(Server server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => server.AnswerAsync(request, cancellationToken);
    }

    private sealed class GraphHandler(Server server) : OAuthHttpMessageHandler(new OAuthHelperHttpClient("test-authid", "sharepoint", "http://127.0.0.1:1/", new HttpClient()))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => server.AnswerAsync(request, cancellationToken);
    }

    private static readonly Dictionary<string, string?> Options = new() { ["authid"] = "test-authid", ["oauth-url"] = OAuthUrl };

    private static BoxBackend CreateBox(Server server, string url)
        => new(url, Options, new HttpClient(new Handler(server)));

    private static SharePointV2 CreateGraph(Server server)
        => new("sharepoint://backup", new Dictionary<string, string?> { ["authid"] = "test-authid", ["site-id"] = SiteId }, new GraphHandler(server));

    private static string Quote(string value) => JsonValue.Create(value).ToJsonString();

    private static async Task<List<IFileEntry>> ListAsync(IBackend backend)
    {
        var result = new List<IFileEntry>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            result.Add(entry);
        return result;
    }

    #region Box

    private const string BoxItems = "GET https://api.box.com/2.0/folders/0/items";

    /// <summary>A folder as Box returns it, with properties that Duplicati does not use</summary>
    private const string BoxFolder = """
        {"type":"folder","id":"100","sequence_id":"0","etag":"0","name":"a & <b>","created_at":"2026-01-02T03:04:05-08:00","modified_at":"2026-01-02T03:04:05-08:00",
        "description":"","size":0,"path_collection":{"total_count":1,"entries":[{"type":"folder","id":"0","sequence_id":null,"etag":null,"name":"All Files"}]},
        "created_by":{"type":"user","id":"1","name":"x","login":"x@example.com"},"modified_by":{"type":"user","id":"1","name":"x","login":"x@example.com"},"trashed_at":null,"purged_at":null,
        "owned_by":{"type":"user","id":"1","name":"x","login":"x@example.com"},"shared_link":null,"folder_upload_email":null,"parent":{"type":"folder","id":"0","sequence_id":null,"etag":null,"name":"All Files"},
        "item_status":"active","item_collection":{"total_count":0,"entries":[],"offset":0,"limit":100,"order":[{"by":"type","direction":"ASC"}]}}
        """;

    [Test]
    public async Task BoxCreatesAFolder()
    {
        var server = new Server((BoxItems, """{"total_count":0,"entries":[]}"""), ("POST https://api.box.com/2.0/folders", BoxFolder));
        using var backend = CreateBox(server, "box://a & <b>");

        await backend.CreateFolderAsync(CancellationToken.None);

        server.AssertJson(("POST https://api.box.com/2.0/folders", $$"""{"name":{{Quote("a & <b>")}},"parent":{"id":"0"} }"""));
    }

    [Test]
    public async Task BoxListsFilesWithMissingOrUnusualValues()
    {
        var server = new Server((BoxItems, """
            {"entries":[
              {"type":"file","id":"1","sequence_id":3,"etag":7,"sha1":"x","name":"a.zip","size":5000000000,"modified_at":"2026-01-02T03:04:05-08:00"},
              {"type":"file","id":"2","name":"b.zip","size":null,"modified_at":null},
              {"type":"file","id":3,"name":"c.zip","size":"12"},
              {"type":"folder","id":"4","name":"d","size":0}
            ],"limit":200,"next_marker":""}
            """));
        using var backend = CreateBox(server, "box://");

        var files = await ListAsync(backend);

        Assert.That(files.Select(x => (x.Name, x.Size, x.IsFolder)), Is.EqualTo(new[] { ("a.zip", 5000000000L, false), ("b.zip", -1L, false), ("c.zip", 12L, false), ("d/", -1L, true) }));
        Assert.That(files[0].LastModification, Is.EqualTo(new DateTime(2026, 1, 2, 11, 4, 5, DateTimeKind.Utc)));
        Assert.That(files[1].LastModification, Is.EqualTo(new DateTime()));
    }

    [Test]
    public async Task BoxUploadsAndRenames()
    {
        // A quote cannot be in the header with the file name
        const string name = "日本語 & <old>.zip";
        var server = new Server((BoxItems, """{"entries":[]}"""),
            ("POST https://upload.box.com/api/2.0/files/content", $$"""{"total_count":1,"entries":[{"type":"file","id":"55","name":{{Quote(name)}},"size":3,"modified_at":"2026-01-02T03:04:05-08:00"}]}"""),
            ("PUT https://api.box.com/2.0/files/55", """{"type":"file","id":"55","name":"new.zip","size":3,"modified_at":"2026-01-02T03:04:05-08:00"}"""));
        using var backend = CreateBox(server, "box://");

        await backend.PutAsync(name, new MemoryStream([1, 2, 3]), CancellationToken.None);
        await backend.RenameAsync(name, "new & <n>.zip", CancellationToken.None);

        server.AssertJson(
            ("POST https://upload.box.com/api/2.0/files/content", $$"""{"name":{{Quote(name)}},"parent":{"id":"0"} }"""),
            ("PUT https://api.box.com/2.0/files/55", $$"""{"name":{{Quote("new & <n>.zip")}},"parent":null}"""));
    }

    #endregion

    #region Microsoft Graph

    private const string GraphItems = $"GET {DriveUrl}/root:/backup:/children";

    [Test]
    public async Task GraphListsAllPages()
    {
        var server = new Server(
            (GraphItems + "?next", """{"value":[{"id":"3","name":"c.zip","size":null,"file":{"hashes":null}}]}"""),
            (GraphItems, $$"""
            {"@odata.context":"x","@odata.nextLink":"{{DriveUrl}}/root:/backup:/children?next","value":[
              {"@microsoft.graph.downloadUrl":"https://x.invalid/","createdBy":{"user":{"id":"1","displayName":"x","email":"x@example.com"},"application":{"id":"1"} },"createdDateTime":"2026-01-02T03:04:05Z","eTag":"x","id":"1","name":"a.zip","size":5000000000,
               "lastModifiedDateTime":"2026-01-02T03:04:05Z","parentReference":{"driveId":"d","driveType":"documentLibrary","id":"p","path":"/drive/root:"},
               "file":{"mimeType":"application/zip","hashes":{"quickXorHash":"x"} },"fileSystemInfo":{"createdDateTime":"2026-01-02T03:04:05Z","lastModifiedDateTime":"2026-02-03T04:05:06.7Z"} },
              {"id":"2","name":"b","size":0,"lastModifiedDateTime":"2026-01-02T03:04:05Z","parentReference":{"driveType":"personal"},"folder":{"childCount":2,"view":{"viewType":"thumbnails","sortBy":"takenOrCreatedDateTime","sortOrder":"descending"} },"specialFolder":{"name":"documents"} }
            ]}
            """));
        using var backend = CreateGraph(server);

        var files = await ListAsync(backend);

        Assert.That(files.Select(x => (x.Name, x.Size, x.IsFolder)), Is.EqualTo(new[] { ("a.zip", 5000000000L, false), ("b/", 0L, true), ("c.zip", 0L, false) }));
        Assert.That(files.Select(x => x.LastModification), Is.EqualTo(new[] { new DateTime(2026, 2, 3, 4, 5, 6, 700, DateTimeKind.Utc), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime() }));
    }

    [Test]
    public async Task GraphCreatesAndRenames()
    {
        var server = new Server(($"POST {DriveUrl}/items/root/children", """{"id":"9","name":"backup","folder":{"childCount":0}}"""), ("PATCH ", """{"id":"9","name":"x"}"""));
        using var backend = CreateGraph(server);

        await backend.CreateFolderAsync(CancellationToken.None);
        await backend.RenameAsync("old.zip", FileName, CancellationToken.None);

        server.AssertJson(($"POST {DriveUrl}/items/root/children", """{"name":"backup","folder":{}}"""),
            ($"PATCH {DriveUrl}/root:/backup/old.zip", $$"""{"name":{{Quote(FileName)}} }"""));
    }

    [Test]
    public async Task GraphStartsAnUploadSession()
    {
        var server = new Server(($"POST {DriveUrl}/root:/backup/DNSNameTest-", """{"uploadUrl":"https://upload.invalid/1","expirationDateTime":"2026-01-02T03:04:05.123Z","nextExpectedRanges":["0-"]}"""), ("DELETE https://upload.invalid/1", ""));
        using var backend = CreateGraph(server);

        Assert.That(await backend.GetDNSNamesAsync(CancellationToken.None), Is.EqualTo(new[] { "graph.microsoft.com", "upload.invalid" }));
        Assert.That(server.Json.Select(x => x.Body), Is.EqualTo(new[] { "{}" }));
    }

    [TestCase("""{"total":100,"used":60,"remaining":"40","deleted":0,"state":"normal"}""", 100L, 40L)]
    [TestCase("""{"total":100,"used":null,"remaining":40,"deleted":null,"state":"Nearing"}""", 100L, 40L)]
    [TestCase("""{"total":null,"used":null,"remaining":null,"state":null}""", null, null)]
    public async Task GraphReadsTheQuota(string quota, long? total, long? free)
    {
        var server = new Server(($"GET {DriveUrl}", $$"""{"id":"d","driveType":"business","owner":{"user":{"displayName":"x"} },"quota":{{quota}} }"""));
        using var backend = CreateGraph(server);

        var info = await backend.GetQuotaInfoAsync(CancellationToken.None);

        Assert.That((info?.TotalQuotaSpace, info?.FreeQuotaSpace), Is.EqualTo((total, free)));
    }

    [Test]
    public void GraphWritesEnumsInCamelCase()
    {
        var item = new DriveItem { Name = "a.zip", ConflictBehavior = ConflictBehavior.Replace, ParentReference = new ItemReference { DriveType = Library.Backend.MicrosoftGraph.DriveType.DocumentLibrary } };

        var json = JsonSerializer.Serialize(item, JsonWebHelperHttpClient.JsonOptions);

        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse("""{"name":"a.zip","parentReference":{"driveType":"documentLibrary"},"@microsoft.graph.conflictBehavior":"replace"}""")), json);
        Assert.That(JsonSerializer.Deserialize<DriveItem>(json, JsonWebHelperHttpClient.JsonOptions)?.ConflictBehavior, Is.EqualTo(ConflictBehavior.Replace));
    }

    [Test]
    public void GraphShowsTheErrorFromTheServer()
    {
        using var backend = CreateGraph(new Server());

        Assert.That(async () => await backend.GetQuotaInfoAsync(CancellationToken.None), Throws.InstanceOf<MicrosoftGraphException>()
            .With.Message.EndsWith(string.Join(Environment.NewLine, "{", "  \"error\": {", "    \"code\": \"itemNotFound\",", "    \"message\": \"見つかりません <a>\",", "    \"innerError\": {}", "  }", "}")));
    }

    [TestCase("<html>proxy login</html>")]
    [TestCase("null")]
    [TestCase("""{"quota":5}""")]
    public void GraphShowsAReplyItCannotRead(string reply)
    {
        using var backend = CreateGraph(new Server(($"GET {DriveUrl}", reply)));

        Assert.That(async () => await backend.GetQuotaInfoAsync(CancellationToken.None), Throws.InstanceOf<MicrosoftGraphException>().With.Message.Contains(reply));
    }

    #endregion

    #region Jottacloud

    private const string Allocate = "POST https://api.jottacloud.com/files/v1/allocate";

    [TestCase("\"12345\"")]
    [TestCase("12345")]
    public async Task JottacloudAllocatesAnUpload(string username)
    {
        var server = new Server(
            ("GET https://id.jottacloud.com/", $$"""{"sub":"x","email_verified":true,"name":"x","realm":"jottacloud","preferred_username":{{username}},"email":"x@example.com","username":{{username}} }"""),
            (Allocate, """{"name":"x","path":"x","state":"COMPLETED","upload_id":"1","upload_url":"","bytes":3,"resume_pos":3}"""));
        using var backend = new Jottacloud("jottacloud://Backup", Options, new HttpClient(new Handler(server)));

        await backend.PutAsync(FileName, new MemoryStream([1, 2, 3]), CancellationToken.None);

        var body = JsonNode.Parse(server.Json.Single(x => x.Request == Allocate).Body)!.AsObject();
        Assert.That(body.Select(x => x.Key), Is.EquivalentTo(new[] { "bytes", "created", "md5", "modified", "path" }));
        Assert.That((long)body["bytes"]!, Is.EqualTo(3));
        Assert.That((string?)body["path"], Does.EndWith("/" + FileName));
    }

    [TestCase("")]
    [TestCase("null")]
    [TestCase("<html>")]
    public void JottacloudReportsAReplyItCannotRead(string reply)
    {
        var server = new Server(("GET https://id.jottacloud.com/", """{"username":"x"}"""), (Allocate, reply));
        using var backend = new Jottacloud("jottacloud://Backup", Options, new HttpClient(new Handler(server)));

        Assert.That(async () => await backend.PutAsync(FileName, new MemoryStream([1, 2, 3]), CancellationToken.None),
            Throws.InstanceOf<HttpRequestException>().With.Property("HttpRequestError").EqualTo(HttpRequestError.InvalidResponse));
    }

    #endregion

    #region Shared by the backends

    [TestCase("""{"access_token":"the-token","expires":3600,"type":"googledrive"}""")]
    [TestCase("""{"access_token":"the-token","expires":"3600","v2_authid":"v2:x"}""")]
    [TestCase("""{"access_token":"the-token","expires":null}""")]
    public async Task ReadsTheTokenFromTheOAuthServer(string reply)
    {
        var client = new OAuthHelperHttpClient("test-authid", "onedrive", OAuthUrl, new HttpClient(new Handler(new Server(("POST " + OAuthUrl, reply)))));

        Assert.That(await client.GetAccessTokenAsync(CancellationToken.None), Is.EqualTo("the-token"));
    }

    [Test]
    public async Task OpenStackReadsTheListing()
    {
        var server = new Server(
            ("POST https://keystone.invalid", """{"access":{"token":{"id":"t"},"serviceCatalog":[{"type":"object-store","endpoints":[{"publicURL":"https://swift.invalid/v1/x"}]}]}}"""),
            ("GET https://swift.invalid", """[{"hash":"x","last_modified":"2026-01-02T03:04:05.123456","bytes":5000000000,"name":"a.zip","content_type":"application/zip"},{"name":"b.zip","bytes":null,"last_modified":null},{"name":"c.zip","bytes":1,"last_modified":"2026-01-02 03:04:05"}]"""));
        using var backend = new OpenStackStorage("openstack://container", new Dictionary<string, string?>
        {
            ["auth-username"] = "user",
            ["auth-password"] = "pass",
            ["openstack-tenant-name"] = "tenant",
            ["openstack-authuri"] = "https://keystone.invalid/v2.0"
        }, new Handler(server));

        var files = await ListAsync(backend);

        Assert.That(files.Select(x => x.Name), Is.EqualTo(new[] { "a.zip", "b.zip", "c.zip" }));
        Assert.That(files[0].Size, Is.EqualTo(5000000000));
        Assert.That((files[0].LastModification.Ticks, files[0].LastModification.Kind), Is.EqualTo((new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1234560).Ticks, DateTimeKind.Unspecified)));
        // A date that is not in the ISO 8601 format must not make the listing fail
        Assert.That(files[2].LastModification, Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5)));
    }

    #endregion
}
