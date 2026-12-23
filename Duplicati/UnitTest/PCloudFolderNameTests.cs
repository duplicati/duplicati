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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The folder name was not escaped when a folder was created, so pCloud created a folder with another name
/// </summary>
[TestFixture]
[Category("Backend")]
public class PCloudFolderNameTests
{
    /// <summary>
    /// A pCloud that records the names of the folders it creates
    /// </summary>
    private sealed class FolderHandler : HttpMessageHandler
    {
        public List<string?> Created { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Created.Add(HttpUtility.ParseQueryString(request.RequestUri!.Query)["name"]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":0,\"metadata\":{\"folderid\":7}}", Encoding.UTF8, "application/json")
            });
        }
    }

    [TestCase("Photos & Music")]
    [TestCase("A#B")]
    [TestCase("A+B")]
    [TestCase("100%25")]
    [TestCase("Bücher")]
    [TestCase("Plain")]
    public async Task TheFolderIsCreatedWithItsName(string name)
    {
        var handler = new FolderHandler();
        using var backend = new pCloudBackend($"pcloud://api.pcloud.com/backup/{System.Uri.EscapeDataString(name)}", new Dictionary<string, string?> { ["authid"] = "test-auth-id" }, handler);

        await backend.CreateFolderAsync(CancellationToken.None);

        Assert.That(handler.Created, Is.EqualTo(new[] { "backup", name }));
    }
}
