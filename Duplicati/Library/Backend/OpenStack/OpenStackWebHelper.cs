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

using Duplicati.Library.Utility;

namespace Duplicati.Library.Backend.OpenStack;

internal class OpenStackWebHelper(OpenStackStorage parent, HttpClient httpClient) : JsonWebHelperHttpClient(httpClient)
{
    public override HttpRequestMessage CreateRequest(string url, string? method = null)
    {
        var request = base.CreateRequest(url, method);
        request.Headers.Add("X-Auth-Token", parent.GetAccessToken(CancellationToken.None).Await());
        return request;
    }

    /// <summary>
    /// Reads one page of a container listing. The Object Storage API answers
    /// 204 No Content with an empty body when there are no more objects,
    /// for example after the last page when paging with a marker.
    /// </summary>
    /// <param name="req">The listing request</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The entries of the page, empty when the listing is done</returns>
    public async Task<OpenStackStorageItem[]> ReadListingPageAsync(HttpRequestMessage req, CancellationToken cancellationToken)
    {
        using var resp = await GetResponseAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent)
            return [];

        return await ReadJsonResponseAsync<OpenStackStorageItem[]>(resp, cancellationToken).ConfigureAwait(false);
    }
}