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
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A client can get the roots of a backup in pages, so a backup with thousands of sources does not
/// send all of them before the first one is shown. Clients that do not ask still get every root at once
/// </summary>
public partial class ServerApiIntegrationTests
{
    private const string RootPagingPassphrase = "root-paging-passphrase";

    [Test]
    [Category("Integration")]
    public async Task SystemInfoReportsTheRootPagingExtension_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.ListFolderRootPagingExtension));
            Assert.That(SystemInfoProvider.ListFolderRootPagingExtension, Is.EqualTo("v2:backup:list-folder-root-paging"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task TheRootsComeInPagesWhenTheClientAsksForIt_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithManyRootsAsync(httpClient).ConfigureAwait(false);

            // Without PageRoots every root comes at once, whatever the page size, as before
            var all = await ListRootsAsync(httpClient, backupId, 10, 0, null).ConfigureAwait(false);
            Assert.That(all.Paths, Has.Count.EqualTo(23), "22 folders, one of them with a source below it, and the folder of one file");
            Assert.That(all.Paths, Is.Unique);
            Assert.That(all.Paths.Count(x => x.Contains("r00")), Is.EqualTo(1), "A source below another source is part of that root");
            Assert.That(all.Paths.Count(x => x.Contains("files")), Is.EqualTo(1), "A file source is listed under the root of its folder");
            Assert.That((all.Page, all.Pages, all.Total), Is.EqualTo((0, 1, 23L)));
            var allWithFalse = await ListRootsAsync(httpClient, backupId, 10, 1, false).ConfigureAwait(false);
            Assert.That(allWithFalse.Paths, Is.EqualTo(all.Paths));

            // A page size of zero returns every root, also when asking for pages
            var zero = await ListRootsAsync(httpClient, backupId, 0, 0, true).ConfigureAwait(false);
            Assert.That(zero.Paths, Is.EqualTo(all.Paths));

            // The pages follow each other without gaps or repeats
            var first = await ListRootsAsync(httpClient, backupId, 10, 0, true).ConfigureAwait(false);
            var second = await ListRootsAsync(httpClient, backupId, 10, 1, true).ConfigureAwait(false);
            var last = await ListRootsAsync(httpClient, backupId, 10, 2, true).ConfigureAwait(false);
            var past = await ListRootsAsync(httpClient, backupId, 10, 3, true).ConfigureAwait(false);

            Assert.That(first.Paths, Has.Count.EqualTo(10));
            Assert.That(second.Paths, Has.Count.EqualTo(10));
            Assert.That(last.Paths, Has.Count.EqualTo(3), "The last page holds the rest");
            Assert.That(past.Paths, Is.Empty, "A page past the end is empty");
            Assert.That(first.Paths.Concat(second.Paths).Concat(last.Paths), Is.EqualTo(all.Paths));

            Assert.That((first.Page, first.PageSize, first.Pages, first.Total), Is.EqualTo((0, 10, 3, 23L)));
            Assert.That((last.Page, last.PageSize, last.Pages, last.Total), Is.EqualTo((2, 10, 3, 23L)));
            Assert.That((past.Page, past.Pages, past.Total), Is.EqualTo((3, 3, 23L)));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Backs up 22 folders and one file as separate sources, one of the folders with another source below it
    /// </summary>
    private async Task<string> CreateBackupWithManyRootsAsync(HttpClient httpClient)
    {
        var sources = new List<string>();
        for (var i = 0; i < 22; i++)
        {
            var folder = Path.Combine(this.DATAFOLDER, "roots", $"r{i:00}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "a.txt"), $"root {i}");
            sources.Add(Util.AppendDirSeparator(folder));
        }

        var below = Path.Combine(this.DATAFOLDER, "roots", "r00", "sub");
        Directory.CreateDirectory(below);
        File.WriteAllText(Path.Combine(below, "b.txt"), "below");
        sources.Add(Util.AppendDirSeparator(below));

        var fileFolder = Path.Combine(this.DATAFOLDER, "files");
        Directory.CreateDirectory(fileFolder);
        var file = Path.Combine(fileFolder, "single.txt");
        File.WriteAllText(file, "single");
        sources.Add(file);

        var backupId = await CreateBackupAsync(httpClient, RootPagingPassphrase, sources: sources.ToArray()).ConfigureAwait(false);
        await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
        return backupId;
    }

    private static async Task<(List<string> Paths, int Page, int PageSize, int Pages, long Total)> ListRootsAsync(HttpClient httpClient, string backupId, int pageSize, int page, bool? pageRoots)
    {
        var response = await httpClient.PostAsJsonAsync("/api/v2/backup/list-folder",
            new { BackupId = backupId, Paths = (string[]?)null, Time = (string?)null, PageSize = pageSize, Page = page, PageRoots = pageRoots },
            JsonOptions).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var paths = root.GetProperty("Data").EnumerateArray().Select(x => x.GetProperty("Path").GetString()!).ToList();
        var info = root.GetProperty("PageInfo");
        return (paths, info.GetProperty("Page").GetInt32(), info.GetProperty("PageSize").GetInt32(), info.GetProperty("Pages").GetInt32(), info.GetProperty("Total").GetInt64());
    }
}
