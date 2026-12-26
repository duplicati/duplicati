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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Filen;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Filen stores the timestamps of a file in milliseconds, but uploads used to store them in seconds,
/// so the uploaded files were listed with a date in January 1970
/// </summary>
[TestFixture]
[Category("Backend")]
public class FilenTimestampTests
{
    private const string FolderUuid = "11111111-1111-1111-1111-111111111111";

    /// <summary>
    /// Accepts an upload, and lists a file with the metadata that was uploaded
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public string? Metadata { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            JsonNode data;
            if (path.EndsWith("/v3/upload", StringComparison.Ordinal))
                data = new JsonObject { ["bucket"] = "bucket", ["region"] = "region" };
            else if (path.EndsWith("/v3/upload/done", StringComparison.Ordinal))
            {
                Metadata = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["metadata"]!.GetValue<string>();
                data = new JsonObject { ["chunks"] = 1, ["size"] = 4 };
            }
            else if (path.EndsWith("/dir/content", StringComparison.Ordinal))
                data = new JsonObject
                {
                    ["folders"] = new JsonArray(),
                    ["uploads"] = new JsonArray(new JsonObject
                    {
                        ["uuid"] = "22222222-2222-2222-2222-222222222222",
                        ["metadata"] = Metadata,
                        ["rm"] = "rm",
                        ["chunks"] = 1,
                        ["size"] = 4,
                        ["bucket"] = "bucket",
                        ["region"] = "region",
                        ["parent"] = FolderUuid,
                        ["version"] = 2
                    })
                };
            else
                throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");

            var body = new JsonObject { ["status"] = true, ["data"] = data }.ToJsonString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly DerivedKey Key = DerivedKey.Create("0123456789abcdef0123456789abcdef");

    private static async Task<FilenFileEntry> ListFileAsync(FilenClient client)
        => (await client.ListFolderDecryptedAsync(FolderUuid, TimeSpan.FromSeconds(30), CancellationToken.None).ToListAsync()).Single();

    [Test]
    public async Task AnUploadedFileIsListedWithTheTimeOfTheUpload()
    {
        var handler = new StubHandler();
        using var client = FilenClient.CreateForTesting(new HttpClient(handler), "https://gateway.invalid", Key);

        await client.UploadStreamedEncryptedFileAsync(new MemoryStream([1, 2, 3, 4]), "file", FolderUuid, CancellationToken.None);

        // Read as the other Filen clients do it
        var stored = JsonNode.Parse(Key.DecryptMetadata(handler.Metadata!))!["lastModified"]!.GetValue<long>();
        Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(stored).UtcDateTime, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
        Assert.That((await ListFileAsync(client)).LastModified, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
    }

    /// <summary>
    /// The files that are at the destination already have the time in seconds
    /// </summary>
    [TestCase(1700000000L)]
    [TestCase(1700000000000L)]
    public async Task ATimeInSecondsOrMillisecondsCanBeRead(long time)
    {
        var handler = new StubHandler
        {
            Metadata = Key.EncryptMetadata(new JsonObject
            {
                ["name"] = "file",
                ["size"] = 4,
                ["mime"] = "application/octet-stream",
                ["key"] = "0123456789abcdef0123456789abcdef",
                ["lastModified"] = time,
                ["create"] = time
            }.ToJsonString())
        };
        using var client = FilenClient.CreateForTesting(new HttpClient(handler), "https://gateway.invalid", Key);

        var file = await ListFileAsync(client);
        Assert.That(file.LastModified, Is.EqualTo(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc)));
        Assert.That(file.CreatedTimestamp, Is.EqualTo(file.LastModified));
    }
}
