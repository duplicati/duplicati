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
using Duplicati.Library.Backend.GoogleCloudStorage;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The option gcs-endpoint sends the requests to another address than Google Cloud Storage,
/// so the backend can be used with an emulator. Without it nothing changes.
/// </summary>
[TestFixture]
[Category("Backend")]
public class GoogleCloudStorageEndpointTests
{
    /// <summary>
    /// Answers every request with an empty listing and keeps the addresses that were asked for
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri ?? throw new InvalidOperationException("The request has no address"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"items\":[]}", Encoding.UTF8, "application/json")
            });
        }
    }

    private static GoogleCloudStorage CreateBackend(string? endpoint, HttpMessageHandler handler)
    {
        var options = new Dictionary<string, string?> { ["gcs-access-token"] = "test-token" };
        if (endpoint != null)
            options["gcs-endpoint"] = endpoint;
        return new GoogleCloudStorage("gcs://bucket/folder", options, new HttpClient(handler));
    }

    private static async Task<Uri> ListAndGetRequestAsync(string? endpoint)
    {
        var handler = new RecordingHandler();
        using var backend = CreateBackend(endpoint, handler);
        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        return handler.Requests[0];
    }

    [Test]
    public async Task WithoutTheOptionTheRequestsGoToGoogleAsync()
    {
        var request = await ListAndGetRequestAsync(null).ConfigureAwait(false);
        Assert.That(request.GetLeftPart(UriPartial.Path), Is.EqualTo("https://www.googleapis.com/storage/v1/b/bucket/o"));

        using var backend = CreateBackend(null, new RecordingHandler());
        Assert.That(await backend.GetDNSNamesAsync(CancellationToken.None).ConfigureAwait(false), Is.All.EqualTo("www.googleapis.com"));
    }

    [TestCase("http://localhost:4443", "http://localhost:4443/storage/v1/b/bucket/o")]
    [TestCase("http://localhost:4443/", "http://localhost:4443/storage/v1/b/bucket/o")]
    [TestCase(" https://storage.example.com/gcs/ ", "https://storage.example.com/gcs/storage/v1/b/bucket/o")]
    public async Task TheRequestsGoToTheEndpointAsync(string endpoint, string expected)
    {
        var request = await ListAndGetRequestAsync(endpoint).ConfigureAwait(false);
        Assert.That(request.GetLeftPart(UriPartial.Path), Is.EqualTo(expected));
        Assert.That(request.Query, Does.Contain("prefix=folder%2F").Or.Contain("prefix=folder/"));
    }

    [Test]
    public async Task TheHostOfTheEndpointIsTheOneToResolveAsync()
    {
        using var backend = CreateBackend("http://emulator.example.com:4443", new RecordingHandler());
        Assert.That(await backend.GetDNSNamesAsync(CancellationToken.None).ConfigureAwait(false), Is.All.EqualTo("emulator.example.com"));
    }

    [Test]
    public void UploadsGoToTheEndpoint()
    {
        Assert.That(Duplicati.Library.Backend.WebApi.GoogleCloudStorage.PutUrl("http://localhost:4443", "bucket"),
            Does.StartWith("http://localhost:4443/upload/storage/v1/b/bucket/o?"));
        Assert.That(Duplicati.Library.Backend.WebApi.GoogleCloudStorage.PutUrl(null, "bucket"),
            Does.StartWith("https://www.googleapis.com/upload/storage/v1/b/bucket/o?"));
    }

    [TestCase("localhost:4443")]
    [TestCase("ftp://localhost")]
    [TestCase("/storage")]
    [TestCase("http://localhost:4443/?project=x")]
    public void AnAddressThatCannotBeUsedIsRefused(string endpoint)
    {
        var ex = Assert.Throws<UserInformationException>(() => CreateBackend(endpoint, new RecordingHandler()));
        Assert.That(ex!.HelpID, Is.EqualTo("GoogleCloudStorageInvalidEndpoint"));
        Assert.That(ex.Message, Does.Contain("gcs-endpoint"));
    }
}
