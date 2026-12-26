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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Filen;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Filen lists the files and the folders together, so a file with the name of a folder in the path
/// can be taken as that folder
/// </summary>
[TestFixture]
[Category("Backend")]
public class FilenFolderPathTests
{
    private const string BaseUuid = "11111111-1111-1111-1111-111111111111";
    private const string FileUuid = "22222222-2222-2222-2222-222222222222";
    private const string FolderUuid = "33333333-3333-3333-3333-333333333333";

    /// <summary>
    /// Serves a base folder with the file "backup", the folder "backup", or both
    /// </summary>
    private sealed class StubHandler(DerivedKey key, bool withFile, bool withFolder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            JsonNode data;
            if (path.EndsWith("/baseFolder", StringComparison.Ordinal))
                data = new JsonObject { ["uuid"] = BaseUuid };
            else if (path.EndsWith("/dir/content", StringComparison.Ordinal))
                data = new JsonObject
                {
                    ["folders"] = !withFolder ? new JsonArray() : new JsonArray(new JsonObject
                    {
                        ["uuid"] = FolderUuid,
                        ["name"] = key.EncryptMetadata(new JsonObject { ["name"] = "backup" }.ToJsonString()),
                        ["parent"] = BaseUuid,
                        ["timestamp"] = 1700000000000L
                    }),
                    ["uploads"] = !withFile ? new JsonArray() : new JsonArray(new JsonObject
                    {
                        ["uuid"] = FileUuid,
                        ["metadata"] = key.EncryptMetadata(new JsonObject
                        {
                            ["name"] = "backup",
                            ["size"] = 4,
                            ["mime"] = "application/octet-stream",
                            ["key"] = "0123456789abcdef0123456789abcdef",
                            ["lastModified"] = 1700000000000L
                        }.ToJsonString()),
                        ["rm"] = "rm",
                        ["chunks"] = 1,
                        ["size"] = 4,
                        ["bucket"] = "bucket",
                        ["region"] = "region",
                        ["parent"] = BaseUuid,
                        ["version"] = 2
                    })
                };
            else
                throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");

            var body = new JsonObject { ["status"] = true, ["data"] = data }.ToJsonString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static FilenClient CreateClient(bool withFile, bool withFolder)
    {
        var key = DerivedKey.Create("0123456789abcdef0123456789abcdef");
        return FilenClient.CreateForTesting(new HttpClient(new StubHandler(key, withFile, withFolder)), "https://gateway.invalid", key);
    }

    [Test]
    public void AFileIsNotUsedAsAFolder()
    {
        using var client = CreateClient(withFile: true, withFolder: false);
        Assert.ThrowsAsync<FolderMissingException>(() => client.ResolveFolderPathAsync("backup", TimeSpan.FromSeconds(30), CancellationToken.None));
    }

    [Test]
    public async Task AFolderIsNotUsedAsAFile()
    {
        using var client = CreateClient(withFile: false, withFolder: true);
        Assert.That(await client.GetFileEntryAsync(BaseUuid, "backup", TimeSpan.FromSeconds(30), CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task AFileAndAFolderWithTheSameNameAreBothFound()
    {
        using var client = CreateClient(withFile: true, withFolder: true);
        Assert.That(await client.ResolveFolderPathAsync("backup", TimeSpan.FromSeconds(30), CancellationToken.None), Is.EqualTo(FolderUuid));
        Assert.That((await client.GetFileEntryAsync(BaseUuid, "backup", TimeSpan.FromSeconds(30), CancellationToken.None))?.Uuid, Is.EqualTo(FileUuid));
    }
}
