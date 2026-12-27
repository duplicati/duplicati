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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The folder is a part of the URL of each request, so its name has to be escaped there
/// </summary>
[TestFixture]
[Category("Backend")]
public class JottacloudFolderNameTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            string body;
            if (url.StartsWith("http://oauth.invalid/", StringComparison.Ordinal))
                body = "{\"access_token\":\"test-token\",\"expires\":3600}";
            else if (url.Contains("/userinfo", StringComparison.Ordinal))
                body = "{\"username\":\"test-user\"}";
            else
            {
                Urls.Add(url);
                body = "<folder name=\"x\"></folder>";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    [TestCase("Backup/daily", "Backup/daily")]
    [TestCase("My Backup", "My%20Backup")]
    [TestCase("C%23 projects/100%25", "C%23%20projects/100%25")]
    [TestCase("what%3F", "what%3F")]
    public async Task TheFolderNameIsEscapedInTheUrl(string folder, string expected)
    {
        var handler = new RecordingHandler();
        var options = new Dictionary<string, string?> { ["authid"] = "test-authid", ["oauth-url"] = "http://oauth.invalid/token" };
        using var backend = new Jottacloud("jottacloud://" + folder, options, new HttpClient(handler));

        await backend.ListAsync(CancellationToken.None).ToListAsync();
        await backend.CreateFolderAsync(CancellationToken.None);

        var url = $"https://jfs.jottacloud.com/jfs/test-user/Jotta/Archive/{expected}/";
        Assert.That(handler.Urls, Is.EqualTo(new[] { url, url + "?mkDir=true" }));
    }
}
