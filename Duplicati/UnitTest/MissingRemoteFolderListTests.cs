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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Box;
using Duplicati.Library.Backend.GoogleDrive;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A source folder on Box or Google Drive that does not exist was listed as an empty folder,
/// so a backup of it had no files and no warning
/// </summary>
[TestFixture]
[Category("Backend")]
public class MissingRemoteFolderListTests
{
    /// <summary>
    /// A host that cannot be resolved, so a request that is not stubbed fails
    /// instead of reaching the real OAuth service
    /// </summary>
    private const string OAuthUrl = "http://oauth.invalid/token";

    /// <summary>
    /// Answers for both services with a drive that only holds the empty folder "target"
    /// </summary>
    private sealed class DriveHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var query = Uri.UnescapeDataString(request.RequestUri.Query).Replace('+', ' ');

            string body;
            if (url.StartsWith(OAuthUrl, StringComparison.Ordinal))
                body = "{\"access_token\":\"test-token\",\"expires\":3600}";
            else if (url.StartsWith("https://api.box.com/2.0/folders/0/", StringComparison.Ordinal))
                body = "{\"total_count\":1,\"entries\":[{\"type\":\"folder\",\"id\":\"100\",\"name\":\"target\"}]}";
            else if (query.Contains("name = 'target'", StringComparison.Ordinal))
                body = "{\"files\":[{\"id\":\"100\",\"name\":\"target\",\"mimeType\":\"application/vnd.google-apps.folder\"}]}";
            else
                body = "{\"total_count\":0,\"entries\":[],\"files\":[]}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static IFolderEnabledBackend Create(string service, string folder)
    {
        var options = new Dictionary<string, string?> { ["authid"] = "test-authid", ["oauth-url"] = OAuthUrl };
        var client = new HttpClient(new DriveHandler());
        return service == "box"
            ? new BoxBackend($"box://{folder}", options, client)
            : new GoogleDrive($"googledrive://{folder}", options, client);
    }

    [Test]
    [TestCase("box", "missing", null)]
    [TestCase("box", "target", "missing")]
    [TestCase("googledrive", "missing", null)]
    [TestCase("googledrive", "target", "missing")]
    public void ListingAMissingFolderFails(string service, string folder, string? path)
    {
        using var backend = Create(service, folder);
        Assert.ThrowsAsync<FolderMissingException>(async () => await backend.ListAsync(path, CancellationToken.None).ToListAsync());
    }

    [Test]
    [TestCase("box")]
    [TestCase("googledrive")]
    public void AMissingSourceFolderIsNoticed(string service)
    {
        // The backup warns about the source, or stops, when it cannot be initialized
        using var provider = new BackendSourceProvider(Create(service, "missing"), "/mnt/remote/", $"{service}://missing");
        Assert.ThrowsAsync<FolderMissingException>(() => provider.InitializeAsync(CancellationToken.None));
    }

    [Test]
    [TestCase("box")]
    [TestCase("googledrive")]
    public async Task AnEmptyFolderIsStillEmptyAsync(string service)
    {
        using var backend = Create(service, "target");
        Assert.That(await backend.ListAsync(null, CancellationToken.None).ToListAsync(), Is.Empty);
    }
}
