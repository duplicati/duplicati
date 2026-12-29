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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Checks the size of the fragments a large Microsoft Graph upload is sent in
/// </summary>
public class MicrosoftGraphFragmentSizeTests
{
    private const long MiB = 1024 * 1024;

    /// <summary>
    /// Answers the Microsoft Graph requests of a SharePoint site, and records the fragments of the upload session
    /// </summary>
    private sealed class RecordingGraph : OAuthHttpMessageHandler
    {
        private const string SiteId = "contoso-my.sharepoint.com,1111,2222";
        private const string SessionUrl = "https://upload.invalid/session-1";

        /// <summary>The first and last byte of each fragment, in the order they were sent</summary>
        public ConcurrentQueue<(long From, long To)> Fragments { get; } = new();

        private readonly HttpClient m_tokenClient;

        public RecordingGraph()
            : this(new HttpClient())
        {
        }

        private RecordingGraph(HttpClient tokenClient)
            : base(new OAuthHelperHttpClient("test-authid", "sharepoint", "http://127.0.0.1:1/", tokenClient))
        {
            m_tokenClient = tokenClient;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                m_tokenClient.Dispose();
            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://graph.microsoft.com/v1.0/sites/contoso-my.sharepoint.com:", StringComparison.Ordinal))
                return JsonAnswer($$"""{"id":"{{SiteId}}"}""");
            if (url == $"https://graph.microsoft.com/v1.0/sites/{SiteId}/drive")
                return JsonAnswer("""{"id":"drive","webUrl":"https://contoso-my.sharepoint.com/personal/someone_contoso_com/Documents"}""");
            if (url.EndsWith(":/createUploadSession", StringComparison.Ordinal))
                return JsonAnswer($$"""{"uploadUrl":"{{SessionUrl}}"}""");
            if (url == SessionUrl && request.Method == HttpMethod.Put)
            {
                var range = request.Content!.Headers.ContentRange!;
                var body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                Assert.That(body.LongLength, Is.EqualTo(range.To!.Value - range.From!.Value + 1), "The fragment holds the bytes its range names");
                Fragments.Enqueue((range.From.Value, range.To.Value));
                return range.To.Value + 1 == range.Length
                    ? JsonAnswer("""{"id":"item","name":"a.txt","size":0}""")
                    : JsonAnswer($$"""{"uploadUrl":"{{SessionUrl}}","nextExpectedRanges":["{{range.To.Value + 1}}-"]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"code":"itemNotFound","message":"stub"}}""", Encoding.UTF8, "application/json") };
        }

        private static HttpResponseMessage JsonAnswer(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static async Task<long[]> UploadAsync(string? fragmentSize, long fileSize)
    {
        var options = new Dictionary<string, string?> { ["authid"] = "test-authid" };
        if (fragmentSize != null)
            options["fragment-size"] = fragmentSize;

        using var graph = new RecordingGraph();
        using var backend = new SharePointV2("sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Vhds", options, graph);
        using var data = new MemoryStream(new byte[fileSize]);
        await backend.PutAsync("a.txt", data, CancellationToken.None);

        var fragments = graph.Fragments.ToArray();
        Assert.That(fragments.First().From, Is.EqualTo(0));
        Assert.That(fragments.Last().To, Is.EqualTo(fileSize - 1));
        return fragments.Select(x => x.To - x.From + 1).ToArray();
    }

    [Test]
    [TestCase("20971520")]
    [TestCase("20MB")]
    [TestCase("20 MB")]
    [TestCase("20mib")]
    public async Task TheFragmentSizeIsReadInBytesOrWithAUnit(string fragmentSize)
    {
        var sizes = await UploadAsync(fragmentSize, 25 * MiB);
        Assert.That(sizes, Is.EqualTo(new[] { 20 * MiB, 5 * MiB }));
    }

    [Test]
    public async Task WithoutTheOptionTheFragmentsAre10MiB()
    {
        var sizes = await UploadAsync(null, 25 * MiB);
        Assert.That(sizes, Is.EqualTo(new[] { 10 * MiB, 10 * MiB, 5 * MiB }));
    }

    [Test]
    [TestCase("100MB", 60 * MiB)]
    [TestCase("1000", 320 * 1024)]
    [TestCase("1MB", 960 * 1024)]
    public async Task TheFragmentSizeIsKeptWithinTheLimits(string fragmentSize, long expected)
    {
        var sizes = await UploadAsync(fragmentSize, 61 * MiB);
        Assert.That(sizes.First(), Is.EqualTo(expected));
    }

    [Test]
    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("1")]
    public async Task EachFragmentIsSentWhenRetriesAreTurnedOff(string retryCount)
    {
        using var graph = new RecordingGraph();
        using var backend = new SharePointV2("sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Vhds",
            new Dictionary<string, string?> { ["authid"] = "test-authid", ["fragment-retry-count"] = retryCount }, graph);
        using var data = new MemoryStream(new byte[25 * MiB]);
        await backend.PutAsync("a.txt", data, CancellationToken.None);

        Assert.That(graph.Fragments.Sum(x => x.To - x.From + 1), Is.EqualTo(25 * MiB));
    }

    [Test]
    public void AnInvalidFragmentSizeIsReported()
    {
        var ex = Assert.Throws<UserInformationException>(() => new SharePointV2(
            "sharepoint://contoso-my.sharepoint.com/personal/someone_contoso_com//Documents/Vhds",
            new Dictionary<string, string?> { ["authid"] = "test-authid", ["fragment-size"] = "large" }));
        Assert.That(ex!.HelpID, Is.EqualTo("MicrosoftGraphInvalidFragmentSize"));
    }
}
