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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Models;
using Duplicati.Library.Backend.AzureBlob;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Which of the two credentials the requests to Azure use. No network: the service is a stub.
/// </summary>
[TestFixture]
[Category("Backend")]
public class AzureBlobCredentialTests
{
    /// <summary>
    /// Answers a listing with an empty container, and keeps the last request
    /// </summary>
    private sealed class EmptyContainerHandler : HttpMessageHandler
    {
        public string? Scheme { get; private set; }
        public string Query { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Scheme = request.Headers.Authorization?.Scheme;
            Query = request.RequestUri!.Query;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""<?xml version="1.0" encoding="utf-8"?><EnumerationResults ServiceEndpoint="https://account.blob.core.windows.net/" ContainerName="container"><Blobs /><NextMarker /></EnumerationResults>""", Encoding.UTF8, "application/xml")
            });
        }
    }

    private static async Task<EmptyContainerHandler> ListAsync(string? sasToken)
    {
        var handler = new EmptyContainerHandler();
        var timeout = TimeSpan.FromSeconds(30);
        var wrapper = new AzureBlobWrapper("account", Convert.ToBase64String(new byte[32]), sasToken, "container", "", null, new HashSet<AccessTier>(),
            new TimeoutOptionsHelper.Timeouts(timeout, timeout, timeout, TimeSpan.FromMinutes(10)), 0, 1024 * 1024, handler, null);

        await foreach (var _ in wrapper.ListContainerEntriesAsync(CancellationToken.None)) { }
        return handler;
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public async Task AnEmptySasTokenLeavesTheAccessKeyInUseAsync(string? sasToken)
        => Assert.That((await ListAsync(sasToken)).Scheme, Is.EqualTo("SharedKey"));

    [Test]
    public async Task ASasTokenIsUsedInsteadOfTheAccessKeyAsync()
    {
        var request = await ListAsync("sv=2024-01-01&sig=abc");

        Assert.That(request.Scheme, Is.Null);
        Assert.That(request.Query, Does.Contain("sig=abc"));
    }
}
