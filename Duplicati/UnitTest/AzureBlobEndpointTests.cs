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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Models;
using Duplicati.Library.Backend.AzureBlob;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The option azure-blob-endpoint sends the requests to another address than the public Azure cloud
/// </summary>
[TestFixture]
public class AzureBlobEndpointTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public readonly List<Uri> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request.RequestUri!);

            if (request.Method == HttpMethod.Delete)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));

            const string body = "<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults><Blobs /><NextMarker /></EnumerationResults>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") });
        }
    }

    private static AzureBlobWrapper CreateWrapper(string? accessKey, string? sasToken, Uri? endpoint, HttpMessageHandler handler)
        => new AzureBlobWrapper("account", accessKey, sasToken, "container", "", null,
            new HashSet<AccessTier>(), TimeoutOptionsHelper.Parse(new Dictionary<string, string?>()), 0, 4 * 1024 * 1024, handler, endpoint);

    private static async Task<Uri> ListAsync(string? accessKey, string? sasToken, Uri? endpoint)
    {
        var handler = new RecordingHandler();
        var wrapper = CreateWrapper(accessKey, sasToken, endpoint, handler);

        await foreach (var _ in wrapper.ListContainerEntriesAsync(CancellationToken.None))
        {
        }

        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        return handler.Requests[0];
    }

    private static readonly string AccessKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("not a real key"));
    private const string SasToken = "sv=2020-08-04&sig=test";

    [TestCase(true)]
    [TestCase(false)]
    public async Task WithoutEndpointThePublicCloudIsUsed_Async(bool useKey)
    {
        var request = await ListAsync(useKey ? AccessKey : null, useKey ? null : SasToken, null);

        Assert.That(request.GetLeftPart(UriPartial.Path), Is.EqualTo("https://account.blob.core.windows.net/container"));
    }

    [TestCase(true, "http://127.0.0.1:10000/account", "http://127.0.0.1:10000/account/container")]
    [TestCase(false, "http://127.0.0.1:10000/account", "http://127.0.0.1:10000/account/container")]
    [TestCase(true, "https://account.blob.core.chinacloudapi.cn", "https://account.blob.core.chinacloudapi.cn/container")]
    [TestCase(false, "https://account.blob.core.chinacloudapi.cn/", "https://account.blob.core.chinacloudapi.cn/container")]
    public async Task WithEndpointTheRequestsGoThere_Async(bool useKey, string endpoint, string expected)
    {
        var request = await ListAsync(useKey ? AccessKey : null, useKey ? null : SasToken, AzureBlobBackend.ParseEndpoint(endpoint));

        Assert.That(request.GetLeftPart(UriPartial.Path), Is.EqualTo(expected));
        if (!useKey)
            Assert.That(request.Query, Does.Contain("sig=test"), "The SAS token is still sent");
    }

    [TestCase(true, null, "https://account.blob.core.windows.net/container/file.zip")]
    [TestCase(false, null, "https://account.blob.core.windows.net/container/file.zip")]
    [TestCase(true, "http://127.0.0.1:10000/account", "http://127.0.0.1:10000/account/container/file.zip")]
    [TestCase(false, "http://127.0.0.1:32768/account/", "http://127.0.0.1:32768/account/container/file.zip")]
    [TestCase(true, "http://azurite:10000/account", "http://azurite:10000/account/container/file.zip")]
    [TestCase(false, "https://account.blob.core.chinacloudapi.cn", "https://account.blob.core.chinacloudapi.cn/container/file.zip")]
    public async Task TheBlobsAreAddressedInsideTheContainer_Async(bool useKey, string? endpoint, string expected)
    {
        var handler = new RecordingHandler();
        var wrapper = CreateWrapper(useKey ? AccessKey : null, useKey ? null : SasToken, AzureBlobBackend.ParseEndpoint(endpoint), handler);

        await wrapper.DeleteObjectAsync("file.zip", CancellationToken.None);

        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(handler.Requests[0].GetLeftPart(UriPartial.Path), Is.EqualTo(expected));
    }

    // The client library would take the first part of the path for the container
    [TestCase(true, "http://localhost:32768/account")]
    [TestCase(false, "http://localhost:32768/account")]
    [TestCase(true, "http://azurite.local:8080/account/")]
    [TestCase(false, "https://proxy.example.com/base/path")]
    public void AnEndpointThatLosesTheContainerIsRefused(bool useKey, string endpoint)
    {
        var ex = Assert.Throws<UserInformationException>(() =>
            CreateWrapper(useKey ? AccessKey : null, useKey ? null : SasToken, AzureBlobBackend.ParseEndpoint(endpoint), new RecordingHandler()));
        Assert.That(ex!.HelpID, Is.EqualTo("AzureEndpointPathNotSupported"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public void AnEmptyEndpointIsNotSet(string? value)
        => Assert.That(AzureBlobBackend.ParseEndpoint(value), Is.Null);

    [TestCase("account.blob.core.windows.net")]
    [TestCase("ftp://example.com")]
    [TestCase("https://example.com/?sv=1")]
    [TestCase("https://example.com/#part")]
    [TestCase("https://user:secret@example.com/")]
    [TestCase("https://example.com/a;AccountKey=x")]
    public void AnInvalidEndpointIsRefused(string value)
    {
        var ex = Assert.Throws<UserInformationException>(() => AzureBlobBackend.ParseEndpoint(value));
        Assert.That(ex!.HelpID, Is.EqualTo("AzureInvalidEndpoint"));
    }
}
