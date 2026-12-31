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
namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// Provides methods to create and read JWT tokens.
/// </summary>
public interface IJWTTokenProvider
{
    /// <summary>
    /// Represents a JWT token that can be used for a single operation.
    /// </summary>
    /// <param name="ValidFrom">The time the token was created.</param>
    /// <param name="Expiration">The time the token expires.</param>
    /// <param name="UserId">The user ID the token is for.</param>    
    /// <param name="Operation">The operation the token is for.</param>
    /// <param name="ResourceId">The id of the one item the token works for, or <c>null</c> if the operation has no item.</param>
    /// <param name="TokenFamilyId">The token family of the login the token was issued to, or <c>null</c> if it was not issued to a login with a token family.</param>
    public record SingleOperationToken(DateTimeOffset ValidFrom, DateTimeOffset Expiration, string UserId, string Operation, string? ResourceId, string? TokenFamilyId);

    /// <summary>
    /// Identifies the token family of a login, which is removed when the login is revoked.
    /// </summary>
    /// <param name="UserId">The user ID the token family belongs to.</param>
    /// <param name="TokenFamilyId">The token family ID.</param>
    public record TokenFamilyReference(string UserId, string TokenFamilyId);
    /// <summary>
    /// Represents a JWT token that can be used to sign in, instead of using a password.
    /// </summary>
    /// <param name="ValidFrom">The time the token was created.</param>
    /// <param name="Expiration">The time the token expires.</param>
    /// <param name="UserId">The user ID the token is for.</param>
    /// <param name="TokenId">The unique ID of the token, used to refuse a token that has been used before.</param>
    public record SigninToken(DateTimeOffset ValidFrom, DateTimeOffset Expiration, string UserId, string TokenId);
    /// <summary>
    /// Represents a JWT token that can be used to access resources.
    /// </summary>
    /// <param name="ValidFrom">The time the token was created.</param>
    /// <param name="Expiration">The time the token expires.</param>
    /// <param name="TokenFamilyId">The token family ID the token is for.</param>
    /// <param name="UserId">The user ID the token is for.</param>
    public record AccessToken(DateTimeOffset ValidFrom, DateTimeOffset Expiration, string TokenFamilyId, string UserId);
    /// <summary>
    /// Represents a JWT token that can be used to refresh an access token.
    /// </summary>
    /// <param name="ValidFrom">The time the token was created.</param>
    /// <param name="Expiration">The time the token expires.</param>
    /// <param name="TokenFamilyId">The token family ID the token is for.</param>
    /// <param name="UserId">The user ID the token is for.</param>
    /// <param name="Counter">The counter of the token family the token is for.</param>
    /// <param name="NonceHash">The hash of the nonce the token was read with, or <c>null</c> if the token has no nonce.</param>
    public record RefreshToken(DateTimeOffset ValidFrom, DateTimeOffset Expiration, string TokenFamilyId, string UserId, int Counter, string? NonceHash);
    /// <summary>
    /// Represents a JWT token that can be used to access resources via the MCP endpoint.
    /// </summary>
    /// <param name="ValidFrom">The time the token was created.</param>
    /// <param name="Expiration">The time the token expires.</param>
    /// <param name="TokenId">The ID of the token in the MCP token store.</param>
    public record McpToken(DateTimeOffset ValidFrom, DateTimeOffset Expiration, string TokenId);

    /// <summary>
    /// Creates a JWT token that only works for a single operation.
    /// </summary>
    /// <param name="userId">The user ID the token is for.</param>
    /// <param name="operation">The operation the token is for.</param>
    /// <param name="resourceId">The id of the one item the token works for, such as a file to download, or <c>null</c> if the operation has no item.</param>
    /// <param name="tokenFamilyId">The token family of the login the token is issued to, which must belong to <paramref name="userId"/>, or <c>null</c> if it is not issued to a login with a token family.</param>
    /// <returns>The JWT token.</returns>
    string CreateSingleOperationToken(string userId, string operation, string? resourceId, string? tokenFamilyId);
    /// <summary>
    /// Creates a JWT token that can be used to sign in, instead of using a password.
    /// </summary>
    /// <param name="userId">The user ID the token is for.</param>
    /// <param name="shortLived">Whether the token is used right away by a program, and not handled by a person.</param>
    /// <returns>The JWT token.</returns>
    string CreateSigninToken(string userId, bool shortLived);

    /// <summary>
    /// Creates a token that is only accepted by the MCP endpoint
    /// </summary>
    /// <param name="tokenId">The ID of the token in the MCP token store</param>
    /// <param name="expires">The time the token expires</param>
    /// <returns>The token</returns>
    string CreateMcpToken(string tokenId, DateTime expires);

    /// <summary>
    /// Reads and validates an MCP token
    /// </summary>
    /// <param name="token">The token to read</param>
    /// <returns>The content of the token</returns>
    McpToken ReadMcpToken(string token);
    /// <summary>
    /// Creates a JWT token that can be used to access resources.
    /// </summary>
    /// <param name="userId">The user ID the token is for.</param>
    /// <param name="tokenFamilyId">The token family ID the token is for.</param>
    /// <param name="expiration">The expiration time of the token, can only be shorter than the current.</param>
    /// <returns>The JWT token.</returns>
    string CreateAccessToken(string userId, string tokenFamilyId, TimeSpan? expiration = null);
    /// <summary>
    /// Creates a JWT token that can be used to access resources &quot;forever&quot;.
    /// </summary>
    /// <returns>The JWT token.</returns>
    string CreateForeverToken();
    /// <summary>
    /// Creates a JWT token that can be used to refresh an access token.
    /// </summary>
    /// <param name="userId">The user ID the token is for.</param>
    /// <param name="tokenFamilyId">The token family ID the token is for.</param>
    /// <param name="counter">The counter of the token family the token is for.</param>
    /// <param name="shortLived">Whether the token should be short-lived.</param>
    /// <returns>The JWT token and the nonce.</returns>
    (string RefreshToken, string? Nonce) CreateRefreshToken(string userId, string tokenFamilyId, int counter, bool shortLived);
    /// <summary>
    /// Creates the refresh token that replaces one that was just used. The new token also accepts
    /// the nonce the old one was read with for a short while, because the client may get the
    /// new token without the new nonce.
    /// </summary>
    /// <param name="previous">The token that was used.</param>
    /// <param name="counter">The counter of the token family the new token is for.</param>
    /// <param name="shortLived">Whether the token should be short-lived.</param>
    /// <returns>The JWT token and the nonce.</returns>
    (string RefreshToken, string? Nonce) CreateNextRefreshToken(RefreshToken previous, int counter, bool shortLived);

    /// <summary>
    /// Reads a JWT token that only works for a single operation.
    /// </summary>
    /// <param name="token">The JWT token.</param>
    /// <returns>The parsed and validated single operation token.</returns>
    SingleOperationToken ReadSingleOperationToken(string token);
    /// <summary>
    /// Reads a JWT token that can be used to sign in, instead of using a password.
    /// </summary>
    /// <param name="token">The JWT token.</param>
    /// <returns>The parsed and validated sign-in token.</returns>    
    SigninToken ReadSigninToken(string token);

    /// <summary>
    /// Reads a JWT token that can be used to access resources.
    /// </summary>
    /// <param name="token">The JWT token.</param>
    /// <returns>The parsed and validated access token.</returns>
    AccessToken ReadAccessToken(string token);

    /// <summary>
    /// Reads a JWT token that can be used to refresh an access token.
    /// </summary>
    /// <param name="token">The JWT token.</param>
    /// <param name="nonce">The nonce used to validate the token.</param>
    /// <returns>The parsed and validated refresh token.</returns>
    RefreshToken ReadRefreshToken(string token, string? nonce);

    /// <summary>
    /// Gets the family ID from a JWT token with no family counter.
    /// </summary>
    string TemporaryFamilyId { get; }

    /// <summary>
    /// Gets the token family of the login that a request was authenticated with.
    /// </summary>
    /// <param name="user">The user of the request.</param>
    /// <returns>The token family, or <c>null</c> if the request was not authenticated with an access token that has a token family.</returns>
    TokenFamilyReference? GetTokenFamily(System.Security.Claims.ClaimsPrincipal? user);
}
