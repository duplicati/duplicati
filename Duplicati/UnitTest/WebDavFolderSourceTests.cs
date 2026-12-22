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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A WebDAV folder can be read as a backup source, such as a CalDAV calendar or a CardDAV
/// address book (issue #8308). The source walks the folders with <see cref="IFolderEnabledBackend"/>
/// and reads each file by its path below the backend folder, so these tests check the requests
/// that reach the server and the names that come back.
/// </summary>
[TestFixture]
[Category("SourceProvider")]
public class WebDavFolderSourceTests
{
    private const string BaseUrl = "webdav://host/dav/base/";
    private const string BasePath = "/dav/base/";

    /// <summary>
    /// A WebDAV server that holds a fixed tree of folders and files, and records the requests
    /// </summary>
    private sealed class TreeServer : HttpMessageHandler
    {
        /// <summary>
        /// The files by their path below the backend folder; a folder is any prefix ending in a slash
        /// </summary>
        public readonly Dictionary<string, string> Files = new()
        {
            ["Calendar Home/event 1.ics"] = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n",
            ["Calendar Home/sub#2/c.vcf"] = "BEGIN:VCARD\r\nEND:VCARD\r\n",
            ["top.txt"] = "top",
        };

        /// <summary>
        /// When set, the listed folder is given without its trailing slash
        /// </summary>
        public bool FolderHrefWithoutSlash { get; init; }

        /// <summary>
        /// The method, escaped path and Depth header of each request
        /// </summary>
        public readonly ConcurrentQueue<(string Method, string Path, string? Depth)> Requests = new();

        private bool IsFolder(string path)
            => path.Length == 0 || Files.Keys.Any(x => x.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal));

        private static string Href(string path, bool folder)
        {
            var escaped = BasePath + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
            return folder && path.Length > 0 && !escaped.EndsWith('/') ? escaped + "/" : escaped;
        }

        private static string Response(string href, bool folder, long size)
            => $"<D:response><D:href>{href}</D:href><D:propstat><D:prop>"
                + (folder ? "<D:resourcetype><D:collection/></D:resourcetype>" : $"<D:getcontentlength>{size}</D:getcontentlength><D:resourcetype/>")
                + "</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var escapedPath = request.RequestUri!.AbsolutePath;
            var depth = request.Headers.TryGetValues("Depth", out var d) ? d.Single() : null;
            Requests.Enqueue((request.Method.Method, escapedPath, depth));

            if (!escapedPath.StartsWith(BasePath, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var path = Uri.UnescapeDataString(escapedPath.Substring(BasePath.Length));

            if (request.Method.Method == "GET")
                return Task.FromResult(Files.TryGetValue(path, out var content)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content)) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));

            if (request.Method.Method != "PROPFIND")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));

            var body = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\">");
            if (Files.TryGetValue(path, out var file))
            {
                body.Append(Response(Href(path, false), false, Encoding.UTF8.GetByteCount(file)));
            }
            else if (IsFolder(path))
            {
                var folder = path.TrimEnd('/');
                var selfHref = Href(folder, true);
                body.Append(Response(FolderHrefWithoutSlash ? selfHref.TrimEnd('/') : selfHref, true, 0));
                if (depth == "1")
                {
                    var prefix = folder.Length == 0 ? "" : folder + "/";
                    var children = Files.Keys
                        .Where(x => x.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(x => x.Substring(prefix.Length))
                        .Select(x => x.Contains('/') ? x.Substring(0, x.IndexOf('/') + 1) : x)
                        .Distinct();
                    foreach (var child in children)
                    {
                        var childFolder = child.EndsWith('/');
                        var childPath = prefix + child.TrimEnd('/');
                        body.Append(Response(Href(childPath, childFolder), childFolder, childFolder ? 0 : Encoding.UTF8.GetByteCount(Files[childPath])));
                    }
                }
            }
            else
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            body.Append("</D:multistatus>");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(body.ToString(), Encoding.UTF8, "application/xml")
            });
        }
    }

    /// <summary>
    /// Walks the source below an entry and reads every file
    /// </summary>
    private static async Task WalkAsync(ISourceProviderEntry entry, string mountedPath, Dictionary<string, string> found)
    {
        await foreach (var child in entry.Enumerate(CancellationToken.None))
        {
            if (child.IsFolder)
            {
                await WalkAsync(child, mountedPath, found);
                continue;
            }

            using var stream = await child.OpenRead(CancellationToken.None);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var relative = child.Path.Substring(mountedPath.Length).Replace('\\', '/');
            found[relative] = await reader.ReadToEndAsync();
        }
    }

    [Test]
    public async Task TheSourceReadsEveryFileInTheSubFoldersAsync([Values] bool folderHrefWithoutSlash)
    {
        var server = new TreeServer { FolderHrefWithoutSlash = folderHrefWithoutSlash };
        var mountedPath = Path.Combine(Path.GetTempPath(), "webdav-source") + Path.DirectorySeparatorChar;
        using var provider = new BackendSourceProvider(new WEBDAV(BaseUrl, new Dictionary<string, string?>(), server), mountedPath, BaseUrl);

        var found = new Dictionary<string, string>();
        var root = await provider.EnumerateAsync(CancellationToken.None).SingleAsync();
        await WalkAsync(root, mountedPath, found);

        Assert.That(found, Is.EquivalentTo(server.Files));
        // Each name is escaped on its own, so the folders reach the server as folders
        Assert.That(server.Requests.Select(x => x.Path), Has.None.Contains("%2F"));
        Assert.That(server.Requests.Where(x => x.Method == "GET").Select(x => x.Path),
            Is.EquivalentTo(new[] { "/dav/base/Calendar%20Home/event%201.ics", "/dav/base/Calendar%20Home/sub%232/c.vcf", "/dav/base/top.txt" }));
    }

    [Test]
    public async Task AListingNamesTheEntriesOfTheFolderOnlyAsync([Values] bool folderHrefWithoutSlash)
    {
        var server = new TreeServer { FolderHrefWithoutSlash = folderHrefWithoutSlash };
        using var backend = new WEBDAV(BaseUrl, new Dictionary<string, string?>(), server);

        var entries = await backend.ListAsync("Calendar Home", CancellationToken.None).ToListAsync();

        Assert.That(entries.Select(x => (x.Name, x.IsFolder)), Is.EquivalentTo(new[] { ("event 1.ics", false), ("sub#2/", true) }));
        Assert.That(server.Requests.Single(), Is.EqualTo(("PROPFIND", "/dav/base/Calendar%20Home/", (string?)"1")));
    }

    [Test]
    public async Task TheRootListingIsTheBackendListingAsync()
    {
        var server = new TreeServer();
        using var backend = new WEBDAV(BaseUrl, new Dictionary<string, string?>(), server);

        var plain = await backend.ListAsync(CancellationToken.None).Select(x => (x.Name, x.IsFolder)).ToListAsync();
        var root = await backend.ListAsync((string?)null, CancellationToken.None).Select(x => (x.Name, x.IsFolder)).ToListAsync();

        Assert.That(root, Is.EquivalentTo(plain));
        Assert.That(root, Is.EquivalentTo(new[] { ("Calendar Home/", true), ("top.txt", false) }));
    }

    [Test]
    public async Task AnEntryIsLookedUpByItsPathAsync()
    {
        var server = new TreeServer();
        using var backend = new WEBDAV(BaseUrl, new Dictionary<string, string?>(), server);

        var file = await backend.GetEntryAsync("Calendar Home/sub#2/c.vcf", CancellationToken.None);
        Assert.That(file, Is.Not.Null);
        Assert.That((file!.Name, file.IsFolder, file.Size), Is.EqualTo(("c.vcf", false, (long)server.Files["Calendar Home/sub#2/c.vcf"].Length)));
        Assert.That(server.Requests.Last(), Is.EqualTo(("PROPFIND", "/dav/base/Calendar%20Home/sub%232/c.vcf", (string?)"0")));

        var folder = await backend.GetEntryAsync("Calendar Home/sub#2/", CancellationToken.None);
        Assert.That((folder?.Name, folder?.IsFolder), Is.EqualTo(("sub#2/", (bool?)true)));

        Assert.That(await backend.GetEntryAsync("Calendar Home/missing.ics", CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task AFileInASubFolderIsWrittenToThatFolderAsync()
    {
        var server = new TreeServer();
        using var backend = new WEBDAV(BaseUrl, new Dictionary<string, string?>(), server);

        // The tree server refuses the upload, but the request shows where it was sent
        Assert.CatchAsync(() => backend.PutAsync("Calendar Home/new event.ics", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        Assert.That(server.Requests.Single(), Is.EqualTo(("PUT", "/dav/base/Calendar%20Home/new%20event.ics", (string?)null)));
    }
}
