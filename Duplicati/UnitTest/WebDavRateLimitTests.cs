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
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Utility;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A WebDAV server that limits the requests can say how long to wait, and that value has to
/// reach the retry logic for every operation.
/// </summary>
[TestFixture]
[Category("Backend")]
public class WebDavRateLimitTests
{
    private static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A server that gives the same answer to all requests
    /// </summary>
    private sealed class FixedHandler(HttpStatusCode status, RetryConditionHeaderValue? retryAfter, byte[] content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(content) };
            response.Headers.RetryAfter = retryAfter;
            return Task.FromResult(response);
        }
    }

    private static WEBDAV CreateBackend(HttpStatusCode status, RetryConditionHeaderValue? retryAfter, byte[] content)
        => new("webdav://host/dav/backup/", new Dictionary<string, string?>(), new FixedHandler(status, retryAfter, content));

    private static async Task RunAsync(WEBDAV backend, string operation)
    {
        using var stream = new MemoryStream();
        switch (operation)
        {
            case "list":
                await foreach (var _ in backend.ListAsync(CancellationToken.None)) { }
                break;
            case "get":
                await backend.GetAsync("file", stream, CancellationToken.None);
                break;
            case "put":
                await backend.PutAsync("file", stream, CancellationToken.None);
                break;
            case "delete":
                await backend.DeleteAsync("file", CancellationToken.None);
                break;
            case "rename":
                await backend.RenameAsync("file", "other", CancellationToken.None);
                break;
            case "createfolder":
                await backend.CreateFolderAsync(CancellationToken.None);
                break;
            default:
                throw new ArgumentException(operation);
        }
    }

    [Test]
    public void TheRetryWaitsAsLongAsTheServerAsks([Values("list", "get", "put", "delete", "rename", "createfolder")] string operation)
    {
        using var backend = CreateBackend(HttpStatusCode.TooManyRequests, new RetryConditionHeaderValue(TimeSpan.FromSeconds(90)), []);
        var ex = Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(backend, operation));

        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(ex.Message, Does.Contain("429"));
        Assert.That(Utility.GetRetryDelay(BaseDelay, 1, false, ex, DateTimeOffset.UtcNow), Is.EqualTo(TimeSpan.FromSeconds(90)));
    }

    [Test]
    public void WithoutARetryAfterValueTheNormalDelayIsUsed()
    {
        using var backend = CreateBackend(HttpStatusCode.TooManyRequests, null, []);
        var ex = Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(backend, "list"));

        Assert.That(ExceptionExtensions.FindRateLimit(ex), Is.Not.Null);
        Assert.That(Utility.GetRetryDelay(BaseDelay, 1, false, ex!, DateTimeOffset.UtcNow), Is.EqualTo(BaseDelay));
    }

    [Test]
    public void OtherErrorsAreNotRateLimits()
    {
        using var backend = CreateBackend(HttpStatusCode.Unauthorized, null, []);
        var ex = Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(backend, "list"));

        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(ExceptionExtensions.FindRateLimit(ex), Is.Null);
    }

    [Test]
    public async Task AFileIsStillDownloaded()
    {
        byte[] content = [1, 2, 3, 4];
        using var backend = CreateBackend(HttpStatusCode.OK, null, content);
        using var target = new MemoryStream();
        await backend.GetAsync("file", target, CancellationToken.None);

        Assert.That(target.ToArray(), Is.EqualTo(content));
    }
}
