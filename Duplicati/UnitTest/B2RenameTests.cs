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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Backblaze;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// B2 takes the names in a JSON body as they are. Rename sent them URL encoded, so a file in the
/// folder "my backup" was moved to the folder "my%20backup".
/// </summary>
[TestFixture]
[Category("Backend")]
public class B2RenameTests
{
    /// <summary>
    /// Answers the B2 API for one bucket holding one file, and keeps the names of the copied and deleted files
    /// </summary>
    private sealed class StubB2(string folder) : HttpMessageHandler
    {
        public string? CopiedTo { get; private set; }
        public string? Deleted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            async Task<string?> FileName() => JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["fileName"]!.GetValue<string>();

            switch (request.RequestUri!.AbsolutePath.Split('/').Last())
            {
                case "b2_authorize_account":
                    return Json("{\"accountId\":\"acc\",\"apiUrl\":\"https://api.b2.invalid\",\"authorizationToken\":\"token\",\"downloadUrl\":\"https://f000.b2.invalid\"}");
                case "b2_list_buckets":
                    return Json("{\"buckets\":[{\"accountId\":\"acc\",\"bucketId\":\"b1\",\"bucketName\":\"mybucket\",\"bucketType\":\"allPrivate\"}]}");
                case "b2_list_file_versions":
                    return Json($"{{\"files\":[{{\"fileId\":\"id1\",\"fileName\":\"{folder}/old.zip\",\"action\":\"upload\",\"size\":12,\"uploadTimestamp\":1}}],\"nextFileName\":null,\"nextFileId\":null}}");
                case "b2_copy_file":
                    CopiedTo = await FileName();
                    return Json("{}");
                case "b2_delete_file_version":
                    Deleted = await FileName();
                    return Json("{}");
                default:
                    return new(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    [TestCase("backup", "new.zip")]
    [TestCase("my backup", "new.zip")]
    [TestCase("backup", "deleted & old-new.zip")]
    [TestCase("M\u00e4ppe", "new.zip")]
    public async Task TheNewNameIsNotEncodedAsync(string folder, string name)
    {
        var stub = new StubB2(folder);
        using var backend = new B2($"b2://mybucket/{System.Uri.EscapeDataString(folder)}", new Dictionary<string, string?> { ["b2-accountid"] = "acc", ["b2-applicationkey"] = "key" }, stub);

        await backend.RenameAsync("old.zip", name, CancellationToken.None);

        Assert.That(stub.CopiedTo, Is.EqualTo($"{folder}/{name}"));
        Assert.That(stub.Deleted, Is.EqualTo($"{folder}/old.zip"));
    }
}
