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

using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A server started with --http-proxy reaches the destinations through the proxy (#290)
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    [NonParallelizable]
    public async Task AServerStartedWithAProxyReachesTheDestinationThroughIt_Async()
    {
        var previousProxy = HttpClient.DefaultProxy;
        using var fake = new FakeProxy(requireBasicAuth: false);
        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                using var response = await httpClient.PostAsJsonAsync(
                    "/api/v1/remoteoperation/test",
                    new { path = "webdav://destination.invalid/backups" },
                    JsonOptions).ConfigureAwait(false);

                Assert.That(fake.RequestLines, Has.Some.Contains("http://destination.invalid/backups"),
                    "The destination test should go through the proxy");
            }, null, "127.0.0.1", [$"--{HttpProxySettings.HTTP_PROXY_OPTION}=http://127.0.0.1:{fake.Port}"]).ConfigureAwait(false);
        }
        finally
        {
            HttpClient.DefaultProxy = previousProxy;
            HttpProxySettings.ResetApplied();
        }
    }
}
