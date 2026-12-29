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
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Endpoints.V1;

/// <summary>
/// Checks the login of a single operation token that is sent in place of the authorization header
/// </summary>
public static class SingleOperationTokenLogin
{
    /// <summary>
    /// Refuses a single operation token that was issued to a login that has since been revoked.
    /// A token that was not issued to a login with a token family is accepted as it is.
    /// </summary>
    /// <param name="tokenFamilyStore">The store holding the logins that are not revoked</param>
    /// <param name="token">The single operation token of the request</param>
    /// <param name="ct">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    public static async Task RequireActiveLoginAsync(ITokenFamilyStore tokenFamilyStore, IJWTTokenProvider.SingleOperationToken token, CancellationToken ct)
    {
        if (token.TokenFamilyId == null)
            return;

        if (await tokenFamilyStore.GetTokenFamilyAsync(token.UserId, token.TokenFamilyId, ct).ConfigureAwait(false) == null)
            throw new UnauthorizedException("The login of the token is revoked");
    }
}
