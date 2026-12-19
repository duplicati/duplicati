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

using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A folder in a WebDAV listing has to be reported as a folder. A synchronization takes an entry that
/// is not a folder and whose name ends with a slash as an unsafe name, skips it and then tries to create
/// the folder again, which the server refuses (issue #8395). The URL of a collection ends with a slash,
/// so a server that does not mark the collection in the properties still gives it away.
/// </summary>
[TestFixture]
public class WebDavListCollectionTests
{
    private const string FileName = "file.txt";
    private const string FolderName = "Sub folder";

    /// <summary>
    /// Answers PROPFIND with the folder itself, a file and a sub-folder whose properties are supplied
    /// </summary>
    private sealed class PropfindHandler(string folderProperties) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <D:multistatus xmlns:D="DAV:">
                  <D:response>
                    <D:href>/Sync/</D:href>
                    <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                  </D:response>
                  <D:response>
                    <D:href>/Sync/{FileName}</D:href>
                    <D:propstat><D:prop><D:getcontentlength>10</D:getcontentlength><D:resourcetype/></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                  </D:response>
                  <D:response>
                    <D:href>/Sync/Sub%20folder/</D:href>
                    {folderProperties}
                  </D:response>
                </D:multistatus>
                """;

            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            });
        }
    }

    /// <summary>
    /// Lists the folder and returns the entries in it
    /// </summary>
    private static async Task<List<IFileEntry>> ListAsync(string folderProperties)
    {
        using var backend = new WEBDAV("webdav://host/Sync/", new Dictionary<string, string?>(), new PropfindHandler(folderProperties));
        var entries = new List<IFileEntry>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            entries.Add(entry);
        return entries;
    }

    /// <summary>
    /// The resource type that marks a collection, as most servers send it
    /// </summary>
    private const string ResourceType = """<D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>""";

    /// <summary>
    /// The collection is marked with the Microsoft property only
    /// </summary>
    private const string IsCollection = """<D:propstat><D:prop><D:iscollection>1</D:iscollection></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>""";

    /// <summary>
    /// The properties do not tell the type: only the modification time is sent
    /// </summary>
    private const string NoType = """<D:propstat><D:prop><D:getlastmodified>Tue, 03 Nov 2026 20:30:44 GMT</D:getlastmodified></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>""";

    /// <summary>
    /// The first property set is the one the server could not find, and holds an empty Microsoft property;
    /// the resource type that marks the collection follows in the second one
    /// </summary>
    private const string NotFoundFirst = """<D:propstat><D:prop><D:iscollection/></D:prop><D:status>HTTP/1.1 404 Not Found</D:status></D:propstat><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>""";

    /// <summary>
    /// No properties at all
    /// </summary>
    private const string NoProperties = "";

    [TestCase(ResourceType)]
    [TestCase(IsCollection)]
    [TestCase(NoType)]
    [TestCase(NotFoundFirst)]
    [TestCase(NoProperties)]
    public async Task AnEntryWhoseUrlEndsWithASlashIsAFolderAsync(string folderProperties)
    {
        var entries = await ListAsync(folderProperties);

        var folder = entries.Single(e => e.Name.TrimEnd('/') == FolderName);
        Assert.That(folder.IsFolder, Is.True, "The sub-folder is reported as a folder");

        var file = entries.Single(e => e.Name == FileName);
        Assert.That(file.IsFolder, Is.False, "The file is not reported as a folder");
    }
}
