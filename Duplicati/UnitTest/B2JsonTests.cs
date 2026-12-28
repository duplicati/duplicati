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
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Backblaze;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the JSON that is sent to the B2 API, and how the replies are read
/// </summary>
[TestFixture]
[Category("Backend")]
public class B2JsonTests
{
    private const string FileName = "日本語 & <old> \"1\"+.zip";

    /// <summary>
    /// The reply to an authorization, with a property that Duplicati does not use
    /// </summary>
    private const string Authorization = """{"accountId":"acc","apiUrl":"https://api.b2.invalid","authorizationToken":"token","downloadUrl":"https://f000.b2.invalid","allowed":{"capabilities":["listFiles"]},"recommendedPartSize":100000000}""";

    private const string Bucket = """{"accountId":"acc","bucketId":"b1","bucketName":"mybucket","bucketType":"allPrivate","bucketInfo":{},"lifecycleRules":[],"fileLockConfiguration":{"isClientAuthorizedToRead":true,"value":{"isFileLockEnabled":false}}}""";

    /// <summary>
    /// Answers the B2 API with fixed replies, and records the requests
    /// </summary>
    private sealed class StubB2 : HttpMessageHandler
    {
        /// <summary>The replies for each call; the last one is repeated</summary>
        public Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> Replies { get; } = [];

        /// <summary>The calls with a JSON request, in order</summary>
        public List<(string Call, string Body)> Requests { get; } = [];

        public StubB2()
        {
            Reply("b2_authorize_account", Authorization);
            Reply("b2_list_buckets", $$"""{"buckets":[{{Bucket}}]}""");
            Reply("b2_list_file_versions", $$"""{"files":[{"accountId":"acc","action":"upload","contentType":"application/octet-stream","fileId":"id1","fileInfo":{},"fileName":{{JsonValue.Create("backup/" + FileName).ToJsonString()}},"size":12,"uploadTimestamp":1700000000000}],"nextFileName":null,"nextFileId":null}""");
        }

        public void Reply(string call, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            if (!Replies.TryGetValue(call, out var queue))
                Replies[call] = queue = [];
            queue.Enqueue((status, body));
        }

        public void ReplaceReply(string call, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            Replies.Remove(call);
            Reply(call, body, status);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = request.RequestUri!.AbsolutePath.Split('/').Last();
            if (request.Content?.Headers.ContentType?.MediaType == "application/json")
                Requests.Add((call, await request.Content.ReadAsStringAsync(cancellationToken)));

            var replies = Replies[call];
            var (status, body) = replies.Count > 1 ? replies.Dequeue() : replies.Peek();
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static B2 CreateBackend(StubB2 stub, string bucketName = "mybucket")
        => new($"b2://{bucketName}/backup", new Dictionary<string, string?> { ["b2-accountid"] = "acc", ["b2-applicationkey"] = "key" }, stub);

    private static void AssertRequests(StubB2 stub, params (string Call, string Body)[] expected)
    {
        Assert.That(stub.Requests.Select(x => x.Call), Is.EqualTo(expected.Select(x => x.Call)));
        foreach (var (actual, body) in stub.Requests.Zip(expected))
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(actual.Body), JsonNode.Parse(body.Body)), $"{actual.Call}: {actual.Body}");
    }

    /// <summary>The JSON of the file name in the backup folder</summary>
    private static string Name(string name) => JsonValue.Create("backup/" + name).ToJsonString();

    private static readonly (string, string) ListBuckets = ("b2_list_buckets", """{"accountId":"acc"}""");
    private static readonly (string, string) ListFiles = ("b2_list_file_versions", """{"bucketId":"b1","maxFileCount":500,"prefix":"backup/"}""");

    [Test]
    public async Task ListsAllPages()
    {
        var stub = new StubB2();
        stub.ReplaceReply("b2_list_file_versions", """{"files":[{"fileId":"id1","fileName":"backup/a.zip","action":"upload","size":5000000000,"uploadTimestamp":1700000000000}],"nextFileName":"backup/b.zip","nextFileId":"id2"}""");
        stub.Reply("b2_list_file_versions", """{"files":[{"fileId":"id2","fileName":"backup/b.zip","action":"upload","size":0,"uploadTimestamp":1700000000000}],"nextFileName":null,"nextFileId":null}""");
        using var backend = CreateBackend(stub);

        var files = new List<IFileEntry>();
        await foreach (var file in backend.ListAsync(CancellationToken.None))
            files.Add(file);

        Assert.That(files.Select(x => (x.Name, x.Size)), Is.EqualTo(new[] { ("a.zip", 5000000000L), ("b.zip", 0L) }));
        Assert.That(files[0].LastModification.ToUniversalTime(), Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime));
        AssertRequests(stub, ListBuckets, ListFiles,
            ("b2_list_file_versions", """{"bucketId":"b1","maxFileCount":500,"prefix":"backup/","startFileName":"backup/b.zip","startFileId":"id2"}"""));
    }

    [Test]
    public async Task UploadsAndDeletes()
    {
        var stub = new StubB2();
        stub.Reply("b2_get_upload_url", """{"bucketId":"b1","uploadUrl":"https://pod.b2.invalid/b2_upload_file","authorizationToken":"uploadtoken"}""");
        stub.Reply("b2_upload_file", """{"accountId":"acc","action":"upload","bucketId":"b1","contentLength":3,"contentSha1":"x","contentType":"application/octet-stream","fileId":"id2","fileInfo":{},"fileName":"backup/new.zip","uploadTimestamp":1700000000000}""");
        stub.Reply("b2_delete_file_version", """{"fileId":"id2","fileName":"backup/new.zip"}""");
        using var backend = CreateBackend(stub);

        await backend.PutAsync("new.zip", new MemoryStream([1, 2, 3]), CancellationToken.None);
        await backend.DeleteAsync("new.zip", CancellationToken.None);

        AssertRequests(stub, ListBuckets, ListFiles,
            ("b2_get_upload_url", """{"bucketId":"b1"}"""),
            ("b2_delete_file_version", """{"fileId":"id2","fileName":"backup/new.zip"}"""));
    }

    [Test]
    public async Task RenamesAFile()
    {
        var stub = new StubB2();
        stub.Reply("b2_copy_file", """{"fileId":"id2","fileName":"backup/new.zip","action":"copy","contentLength":12,"uploadTimestamp":1700000000000}""");
        stub.Reply("b2_delete_file_version", "{}");
        using var backend = CreateBackend(stub);

        await backend.RenameAsync(FileName, "ø & <new>.zip", CancellationToken.None);

        AssertRequests(stub, ListBuckets, ListFiles,
            ("b2_copy_file", $$"""{"sourceFileId":"id1","fileName":{{Name("ø & <new>.zip")}},"metadataDirective":"COPY"}"""),
            ("b2_delete_file_version", $$"""{"fileId":"id1","fileName":{{Name(FileName)}}}"""));
    }

    [Test]
    public async Task CreatesABucket()
    {
        var stub = new StubB2();
        stub.Reply("b2_create_bucket", Bucket);
        using var backend = CreateBackend(stub, "otherbucket");

        await backend.CreateFolderAsync(CancellationToken.None);

        AssertRequests(stub, ListBuckets,
            ("b2_create_bucket", """{"accountId":"acc","bucketName":"otherbucket","bucketType":"allPrivate"}"""));
    }

    [Test]
    public async Task SetsAndReadsTheObjectLock()
    {
        var until = DateTimeOffset.FromUnixTimeMilliseconds(1800000000000).UtcDateTime;
        var stub = new StubB2();
        stub.Reply("b2_update_file_retention", """{"fileId":"id1","fileName":"x","fileRetention":{"mode":"governance","retainUntilTimestamp":1800000000000}}""");
        stub.Reply("b2_get_file_info", """{"fileId":"id1","fileRetention":{"isClientAuthorizedToRead":true,"value":{"mode":"governance","retainUntilTimestamp":1800000000000}}}""");
        stub.Reply("b2_get_file_info", """{"fileId":"id1","fileRetention":{"isClientAuthorizedToRead":true,"value":{"mode":null,"retainUntilTimestamp":null}}}""");
        stub.Reply("b2_get_file_info", """{"fileId":"id1","fileRetention":{"isClientAuthorizedToRead":false,"value":null}}""");
        using var backend = CreateBackend(stub);

        await backend.SetObjectLockUntilAsync(FileName, until, CancellationToken.None);
        Assert.That(await backend.GetObjectLockUntilAsync(FileName, CancellationToken.None), Is.EqualTo(until));
        Assert.That(await backend.GetObjectLockUntilAsync(FileName, CancellationToken.None), Is.Null);
        Assert.That(await backend.GetObjectLockUntilAsync(FileName, CancellationToken.None), Is.Null);

        AssertRequests(stub, ListBuckets, ListFiles,
            ("b2_update_file_retention", $$"""{"fileId":"id1","fileName":{{Name(FileName)}},"fileRetention":{"mode":"governance","retainUntilTimestamp":1800000000000},"bypassGovernance":false}"""),
            ("b2_get_file_info", """{"fileId":"id1"}"""),
            ("b2_get_file_info", """{"fileId":"id1"}"""),
            ("b2_get_file_info", """{"fileId":"id1"}"""));
    }

    [Test]
    public void ABucketWithoutFileLockIsReported()
    {
        var stub = new StubB2();
        stub.Reply("b2_update_file_retention", """{"status":400,"code":"bad_request","message":"not allowed"}""", HttpStatusCode.BadRequest);
        using var backend = CreateBackend(stub);

        Assert.That(async () => await backend.SetObjectLockUntilAsync(FileName, DateTime.UtcNow.AddDays(1), CancellationToken.None),
            Throws.InstanceOf<ObjectLockNotSupportedException>().With.Message.Contains("bad_request"));
    }

    [TestCase("""{"status":400,"code":"bad_bucket_id","message":"Invalid bucket"}""", "400 - bad_bucket_id: Invalid bucket")]
    [TestCase("", "400")]
    public void AnErrorFromTheServerIsReported(string body, string expected)
    {
        var stub = new StubB2();
        stub.ReplaceReply("b2_list_file_versions", body, HttpStatusCode.BadRequest);
        using var backend = CreateBackend(stub);

        Assert.That(async () => await backend.GetObjectLockUntilAsync(FileName, CancellationToken.None),
            Throws.InstanceOf<UserInformationException>().With.Message.Contains(expected));
    }

    [Test]
    public void AReplyThatIsNotJsonIsShownInTheError()
    {
        var stub = new StubB2();
        stub.ReplaceReply("b2_list_file_versions", "<html>proxy login</html>");
        using var backend = CreateBackend(stub);

        Assert.That(async () => await backend.GetObjectLockUntilAsync(FileName, CancellationToken.None),
            Throws.InstanceOf<IOException>().With.Message.Contains("<html>proxy login</html>"));
    }

    /// <summary>
    /// A server that is compatible with B2 may be less strict about the types and the case of the names
    /// </summary>
    [Test]
    public async Task ReadsNumbersInStringsAndOtherCasing()
    {
        var stub = new StubB2();
        stub.ReplaceReply("b2_list_buckets", """{"buckets":[{"bucketId":"b0"},{"BucketId":"b1","BucketName":"mybucket"}]}""");
        stub.ReplaceReply("b2_list_file_versions", """{"Files":[{"FileId":"id1","FileName":"backup/a.zip","Size":"12","UploadTimestamp":"1700000000000"}]}""");
        using var backend = CreateBackend(stub);

        await foreach (var file in backend.ListAsync(CancellationToken.None))
            Assert.That((file.Name, file.Size), Is.EqualTo(("a.zip", 12L)));
        AssertRequests(stub, ListBuckets, ListFiles);
    }
}
