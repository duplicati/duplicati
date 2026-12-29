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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Creating the destination folder with the Microsoft Graph backends. A file with the name of the
/// folder was taken for the folder. No network: the API is a stub.
/// </summary>
[TestFixture]
[Category("Backend")]
public class MicrosoftGraphCreateFolderTests
{
    private const string SiteId = "contoso-my.sharepoint.com,1111,2222";
    private const string DriveUrl = $"https://graph.microsoft.com/v1.0/sites/{SiteId}/drive";

    /// <summary>
    /// Answers for a drive that holds the given items, by their path, and records the folders that are created
    /// </summary>
    private sealed class Graph(Dictionary<string, string> items) : OAuthHttpMessageHandler(new OAuthHelperHttpClient("test-authid", "sharepoint", "http://127.0.0.1:1/", new HttpClient()))
    {
        public List<string> Created { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://graph.microsoft.com/v1.0/sites/contoso-my.sharepoint.com:", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, $$"""{"id":"{{SiteId}}"}""");
            if (url == DriveUrl)
                return Json(HttpStatusCode.OK, """{"id":"drive","webUrl":"https://contoso-my.sharepoint.com/personal/someone_contoso_com/Documents"}""");

            if (request.Method == HttpMethod.Post)
            {
                Created.Add(url);
                return Json(HttpStatusCode.Created, """{"id":"created","folder":{}}""");
            }

            var path = url.StartsWith(DriveUrl + "/root:", StringComparison.Ordinal) ? url[(DriveUrl + "/root:").Length..] : url;
            return items.TryGetValue(path, out var facet)
                ? Json(HttpStatusCode.OK, $$$"""{"id":"id-{{{facet}}}","{{{facet}}}":{}}""")
                : Json(HttpStatusCode.NotFound, """{"error":{"code":"itemNotFound","message":"stub"}}""");
        }

        private static Task<HttpResponseMessage> Json(HttpStatusCode code, string body)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static SharePointV2 CreateBackend(Graph graph)
        => new("sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Backup/Job",
            new Dictionary<string, string?> { ["authid"] = "test-authid" }, graph);

    [TestCase("/Backup", "file", null)]
    [TestCase("/Backup", "folder", "file")]
    public void AFileWithTheNameOfTheFolderIsAnError(string parent, string parentFacet, string? childFacet)
    {
        var items = new Dictionary<string, string> { [parent] = parentFacet };
        if (childFacet != null)
            items[parent + "/Job"] = childFacet;
        var graph = new Graph(items);
        using var backend = CreateBackend(graph);

        var ex = Assert.ThrowsAsync<UserInformationException>(() => backend.CreateFolderAsync(CancellationToken.None));

        Assert.That(ex!.HelpID, Is.EqualTo("MicrosoftGraphFolderIsAFile"));
        Assert.That(ex.Message, Does.Contain(childFacet == null ? "'/Backup'" : "'/Backup/Job'"));
        Assert.That(graph.Created, Is.Empty);
    }

    [Test]
    public async Task TheMissingFoldersAreCreatedAsync()
    {
        var graph = new Graph(new Dictionary<string, string> { ["/Backup"] = "folder" });
        using var backend = CreateBackend(graph);

        await backend.CreateFolderAsync(CancellationToken.None);

        Assert.That(graph.Created, Is.EqualTo(new[] { $"{DriveUrl}/items/id-folder/children" }));
    }

    [Test]
    public async Task FoldersThatAreThereAreUsedAsync()
    {
        // A OneNote notebook is a package: it holds items as a folder does, and has no folder property
        var graph = new Graph(new Dictionary<string, string> { ["/Backup"] = "package", ["/Backup/Job"] = "folder" });
        using var backend = CreateBackend(graph);

        await backend.CreateFolderAsync(CancellationToken.None);

        Assert.That(graph.Created, Is.Empty);
    }
}
