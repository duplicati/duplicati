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
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Duplicati;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The requests to the Duplicati storage server have timeouts of their own, set by the timeout options.
/// The timeout of the client applies on top of these, and would end an upload that is still making progress.
/// </summary>
[TestFixture]
[Category("Backend")]
public class DuplicatiBackendTimeoutTests
{
    /// <summary>
    /// Answers the credentials request, and never answers anything else
    /// </summary>
    private sealed class SilentServer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/credentials", StringComparison.Ordinal))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(DuplicatiBackendTestServer.GatewayCredentials) };
        }
    }

    private static DuplicatiBackend CreateBackend()
        => new("duplicati://storage.example.com", new Dictionary<string, string?>
        {
            [DuplicatiBackend.BACKUP_ID_OPTION] = "backup-1",
            [DuplicatiBackend.AUTH_API_ID_OPTION] = "org-1",
            [DuplicatiBackend.AUTH_API_KEY_OPTION] = "key-1",
            ["machine-id"] = "machine-1",
            ["short-timeout"] = "1s"
        }, new SilentServer());

    [Test]
    public void TheClientHasNoTimeoutOfItsOwn()
    {
        using var backend = CreateBackend();
        var client = (HttpClient)typeof(DuplicatiBackend)
            .GetField("_client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(backend)!;

        Assert.That(client.Timeout, Is.EqualTo(Timeout.InfiniteTimeSpan));
    }

    [Test]
    public void ARenameWithoutAnAnswerTimesOut()
    {
        using var backend = CreateBackend();
        Assert.CatchAsync<TimeoutException>(() => backend.RenameAsync("a.zip", "b.zip", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
