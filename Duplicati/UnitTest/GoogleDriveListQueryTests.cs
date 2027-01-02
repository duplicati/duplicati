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
using System.Web;
using Duplicati.Library.Backend.GoogleDrive;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The requests that look up files and folders in Google Drive. No network: the API is a stub.
/// </summary>
[TestFixture]
[Category("Backend")]
public class GoogleDriveListQueryTests
{
    /// <summary>
    /// A host that cannot be resolved, so a request that is not stubbed fails
    /// instead of reaching the real OAuth service
    /// </summary>
    private const string OAuthUrl = "http://oauth.invalid/token";

    /// <summary>
    /// Finds every folder that is asked for, and keeps the query strings of the listings
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri.StartsWith(OAuthUrl, StringComparison.Ordinal))
                return Task.FromResult(Json("""{"access_token":"test-token","expires":3600}"""));

            Queries.Add(request.RequestUri.Query);
            return Task.FromResult(Json("""{"files":[{"id":"found","name":"found","mimeType":"application/vnd.google-apps.folder"}]}"""));
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// Lists the folder of the url, and returns the requests that were made
    /// </summary>
    private static async Task<List<string>> ListAsync(string url, string? teamDriveId)
    {
        var handler = new StubHandler();
        var options = new Dictionary<string, string?> { ["authid"] = "test-authid", ["oauth-url"] = OAuthUrl };
        if (teamDriveId != null)
            options["googledrive-teamdrive-id"] = teamDriveId;

        using var backend = new GoogleDrive(url, options, new HttpClient(handler));
        await backend.ListAsync(CancellationToken.None).ToListAsync();
        return handler.Queries;
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public async Task WithoutASharedDriveTheRequestNamesNoneAsync(string? teamDriveId)
    {
        var queries = await ListAsync("googledrive://target", teamDriveId);

        Assert.That(queries, Has.Count.EqualTo(2), "The folder is looked up and then listed");
        foreach (var query in queries.Select(HttpUtility.ParseQueryString))
        {
            Assert.That(query.AllKeys, Does.Not.Contain("driveId"));
            Assert.That(query.AllKeys, Does.Not.Contain("corpora"));
        }
    }

    [Test]
    public async Task ASharedDriveIsNamedInTheRequestAsync()
    {
        foreach (var query in (await ListAsync("googledrive://target", "drive-1")).Select(HttpUtility.ParseQueryString))
        {
            Assert.That(query["driveId"], Is.EqualTo("drive-1"));
            Assert.That(query["corpora"], Is.EqualTo("drive"));
        }
    }

    [TestCase("googledrive://target/plain", @"name = 'plain'")]
    [TestCase("googledrive://target/it%27s", @"name = 'it\'s'")]
    [TestCase("googledrive://target/a%5Cb", @"name = 'a\\b'")]
    [TestCase("googledrive://target/end%5C", @"name = 'end\\'")]
    [TestCase("googledrive://target/a%5C%27b", @"name = 'a\\\'b'")]
    public async Task ANameIsEscapedInTheSearchAsync(string url, string expected)
        => Assert.That(HttpUtility.ParseQueryString((await ListAsync(url, null))[1])["q"], Does.StartWith(expected + " and "));
}
