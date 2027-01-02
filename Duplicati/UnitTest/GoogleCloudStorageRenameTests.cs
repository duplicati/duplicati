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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.GoogleCloudStorage;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A rename in Google Cloud Storage copies the object, and a copy of a large object takes more
/// than one request. No network: the API is a stub.
/// </summary>
[TestFixture]
[Category("Backend")]
public class GoogleCloudStorageRenameTests
{
    /// <summary>
    /// Finishes a copy when the token of the previous answer comes back unchanged
    /// </summary>
    /// <param name="tokens">The token of each answer that says that the copy is not done</param>
    private sealed class RewriteHandler(params string[] tokens) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        private int m_answers;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Method.Method);
            if (request.Method == HttpMethod.Delete)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

            var expected = m_answers == 0 ? "" : "?rewriteToken=" + tokens[m_answers - 1];
            // As a server reads a query string: a plus sign is a space
            if (Uri.UnescapeDataString(request.RequestUri!.Query.Replace('+', ' ')) != expected)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

            var body = m_answers < tokens.Length
                ? JsonSerializer.Serialize(new { done = false, rewriteToken = tokens[m_answers] })
                : JsonSerializer.Serialize(new { done = true });
            m_answers++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [TestCase]
    [TestCase("plain")]
    [TestCase("a+b/c==")]
    [TestCase("a&b#c%20d", "plain", "+")]
    public async Task ACopyGoesOnWithTheTokenOfTheServerAsync(params string[] tokens)
    {
        var handler = new RewriteHandler(tokens);
        using var backend = new GoogleCloudStorage("gcs://bucket/folder", new Dictionary<string, string?> { ["gcs-access-token"] = "test-token" }, new HttpClient(handler));

        await backend.RenameAsync("old", "new", CancellationToken.None);

        Assert.That(handler.Requests, Is.EqualTo(Enumerable.Repeat("POST", tokens.Length + 1).Append("DELETE")));
    }
}
