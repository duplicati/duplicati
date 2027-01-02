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
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Duplicati.Server;
using Duplicati.WebserverCore.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Duplicati.WebserverCore.Middlewares;

public record JWTConfig
{
    public required string Authority { get; init; }
    public required string Audience { get; init; }
    public required string SigningKey { get; init; }
    public int AccessTokenDurationInMinutes { get; init; } = 15;
    public int RefreshTokenDurationInMinutes { get; init; } = 60 * 24 * 30;
    public int RefreshTokenShortLivedDurationInMinutes { get; init; } = 60 * 2;
    public int SigninTokenDurationInMinutes { get; init; } = 5;
    public int SigninTokenShortLivedDurationInSeconds { get; init; } = 60;
    public int SingleOperationTokenDurationInMinutes { get; init; } = 1;
    public int MaxRefreshTokenDrift { get; init; } = 1;
    public int MaxRefreshTokenDriftSeconds { get; init; } = 30;
    public bool RequireRefreshNonce { get; init; } = true;
    public SymmetricSecurityKey SymmetricSecurityKey() => new(Encoding.UTF8.GetBytes(SigningKey));
    public PbkdfConfig PbkdfConfig { get; init; } = PbkdfConfig.Default;

    public static JWTConfig Create() => new()
    {
        Authority = "https://duplicati",
        Audience = "https://duplicati",
        SigningKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
    };
}

/// <summary>
/// Issues and reads JWT tokens
/// </summary>
/// <param name="getJWTConfig">Returns the JWT configuration to use; called on each use, so a reset configuration is picked up by long-lived instances</param>
public class JWTTokenProvider(Func<JWTConfig> getJWTConfig) : IJWTTokenProvider
{
    /// <summary>
    /// The current JWT configuration
    /// </summary>
    private JWTConfig jWTConfig => getJWTConfig();

    private const string TemporaryFamilyId = "temporary";
    private const string ForeverTokenUserId = "forever-token";
    public string CreateSingleOperationToken(string userId, string operation, string? resourceId, string? tokenFamilyId)
        => GenerateToken([
            new Claim(Claims.Type, TokenType.SingleOperationToken.ToString()),
            new Claim(Claims.UserId, userId),
            new Claim(Claims.Operation, operation),
            .. resourceId == null ? Array.Empty<Claim>() : [new Claim(Claims.ResourceId, resourceId)],
            .. tokenFamilyId == null ? Array.Empty<Claim>() : [new Claim(Claims.Family, tokenFamilyId)]
        ], DateTime.Now, expires: DateTime.Now.AddMinutes(jWTConfig.SingleOperationTokenDurationInMinutes));

    public string CreateSigninToken(string userId, bool shortLived)
        => GenerateToken([
            new Claim(Claims.Type, TokenType.SigninToken.ToString()),
            new Claim(Claims.UserId, userId),
            // The unique ID makes it possible to refuse a token that has been used before
            new Claim(Claims.UniqueId, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)))
        ], DateTime.Now, expires: shortLived
            ? DateTime.Now.AddSeconds(jWTConfig.SigninTokenShortLivedDurationInSeconds)
            : DateTime.Now.AddMinutes(jWTConfig.SigninTokenDurationInMinutes));

    public string CreateAccessToken(string userId, string tokenFamilyId, TimeSpan? expiration = null)
        => GenerateToken([
            new Claim(Claims.Type, TokenType.AccessToken.ToString()),
            new Claim(Claims.UserId, userId),
            new Claim(Claims.Family, tokenFamilyId)
        ], DateTime.Now, expires: DateTime.Now.AddMinutes(Math.Min(jWTConfig.AccessTokenDurationInMinutes, expiration?.TotalMinutes ?? jWTConfig.AccessTokenDurationInMinutes)));

    public string CreateForeverToken()
        => GenerateToken([
            new Claim(Claims.Type, TokenType.AccessToken.ToString()),
            new Claim(Claims.UserId, ForeverTokenUserId),
            new Claim(Claims.Family, TemporaryFamilyId)
        ], DateTime.Now, expires: DateTime.Now.AddYears(10));

    public string CreateMcpToken(string tokenId, DateTime expires)
        => GenerateToken([
            new Claim(Claims.Type, TokenType.McpToken.ToString()),
            new Claim(Claims.TokenId, tokenId)
        ], DateTime.Now, expires: expires);

    public IJWTTokenProvider.McpToken ReadMcpToken(string token)
    {
        var jwtToken = ParseAndValidateToken(token, TokenType.McpToken);

        return new IJWTTokenProvider.McpToken(
            jwtToken.ValidFrom,
            jwtToken.ValidTo,
            jwtToken.Claims.First(c => c.Type == Claims.TokenId).Value
        );
    }

    public (string RefreshToken, string? Nonce) CreateRefreshToken(string userId, string tokenFamilyId, int counter, bool shortLived)
        => CreateRefreshToken(userId, tokenFamilyId, counter, shortLived, null);

    public (string RefreshToken, string? Nonce) CreateNextRefreshToken(IJWTTokenProvider.RefreshToken previous, int counter, bool shortLived)
        => CreateRefreshToken(previous.UserId, previous.TokenFamilyId, counter, shortLived, previous.NonceHash);

    /// <summary>
    /// Creates a refresh token
    /// </summary>
    /// <param name="userId">The user ID the token is for</param>
    /// <param name="tokenFamilyId">The token family ID the token is for</param>
    /// <param name="counter">The counter of the token family the token is for</param>
    /// <param name="shortLived">Whether the token should be short-lived</param>
    /// <param name="previousNonceHash">The hash of the nonce the client has now, or <c>null</c> if it has none</param>
    /// <returns>The JWT token and the nonce</returns>
    private (string RefreshToken, string? Nonce) CreateRefreshToken(string userId, string tokenFamilyId, int counter, bool shortLived, string? previousNonceHash)
    {
        var claims = new List<Claim>
        {
            new Claim(Claims.Type, TokenType.RefreshToken.ToString()),
            new Claim(Claims.UserId, userId),
            new Claim(Claims.Family, tokenFamilyId),
            new Claim(Claims.Counter, counter.ToString()),
            new Claim(Claims.IssuedAt, (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds.ToString())
        };

        string? nonce = null;
        if (shortLived || jWTConfig.RequireRefreshNonce)
        {
            nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            claims.Add(new Claim(Claims.Nonce, jWTConfig.PbkdfConfig.WithPassword(nonce).Hash));
            if (previousNonceHash != null)
                claims.Add(new Claim(Claims.PreviousNonce, previousNonceHash));
        }

        var refreshToken = GenerateToken(claims, DateTime.Now, expires: DateTime.Now.AddMinutes(shortLived ? jWTConfig.RefreshTokenShortLivedDurationInMinutes : jWTConfig.RefreshTokenDurationInMinutes));
        return (refreshToken, nonce);
    }

    private string GenerateToken(IEnumerable<Claim> claims, DateTime notBefore, DateTime expires)
    {
        var creds = new SigningCredentials(jWTConfig.SymmetricSecurityKey(), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(jWTConfig.Authority, jWTConfig.Audience, claims, notBefore: notBefore, expires: expires, signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public IJWTTokenProvider.SingleOperationToken ReadSingleOperationToken(string token)
    {
        var jwtToken = ParseAndValidateToken(token, TokenType.SingleOperationToken);

        return new IJWTTokenProvider.SingleOperationToken(
            jwtToken.ValidFrom,
            jwtToken.ValidTo,
            jwtToken.Claims.First(c => c.Type == Claims.UserId).Value,
            jwtToken.Claims.First(c => c.Type == Claims.Operation).Value,
            jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.ResourceId)?.Value,
            jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.Family)?.Value
        );
    }

    public IJWTTokenProvider.SigninToken ReadSigninToken(string token)
    {
        var jwtToken = ParseAndValidateToken(token, TokenType.SigninToken);

        // Tokens from before the unique ID was added are identified by their signature
        var tokenId = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.UniqueId)?.Value;
        if (string.IsNullOrWhiteSpace(tokenId))
            tokenId = jwtToken.RawSignature;

        return new IJWTTokenProvider.SigninToken(
            jwtToken.ValidFrom,
            jwtToken.ValidTo,
            jwtToken.Claims.First(c => c.Type == Claims.UserId).Value,
            tokenId
        );
    }

    public IJWTTokenProvider.AccessToken ReadAccessToken(string token)
    {
        var jwtToken = ParseAndValidateToken(token, TokenType.AccessToken);

        return new IJWTTokenProvider.AccessToken(
            jwtToken.ValidFrom,
            jwtToken.ValidTo,
            jwtToken.Claims.First(c => c.Type == Claims.Family).Value,
            jwtToken.Claims.First(c => c.Type == Claims.UserId).Value
        );
    }

    public IJWTTokenProvider.RefreshToken ReadRefreshToken(string token, string? nonce)
    {
        // We rely on the fact that the caller cannot remove or modify the nonce after creation.
        // If the token was created without a nonce, it will be accepted even with a mismatched nonce.
        var jwtToken = ParseAndValidateToken(token, TokenType.RefreshToken);
        var validateNonce = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.Nonce);
        string? nonceHash = null;
        if (validateNonce != null)
        {
            nonceHash = validateNonce.Value;
            if (!jWTConfig.PbkdfConfig.WithHash(nonceHash).VerifyPassword(nonce ?? ""))
            {
                // A browser stores the cookie of an answer even when the page that asked is gone
                // before it could read the nonce, such as when a page is reloaded while it loads.
                // The next page then sends the new token with the nonce from before. That is the
                // same lost answer as a token that is one step behind, so it is accepted for as long.
                var previousHash = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.PreviousNonce)?.Value;
                if (previousHash == null
                    || jWTConfig.MaxRefreshTokenDrift <= 0
                    || (DateTime.UtcNow - jwtToken.ValidFrom).TotalSeconds > jWTConfig.MaxRefreshTokenDriftSeconds
                    || !jWTConfig.PbkdfConfig.WithHash(previousHash).VerifyPassword(nonce ?? ""))
                    throw new SecurityTokenValidationException("Refresh nonce does not match the expected value");

                nonceHash = previousHash;
            }
        }

        return new IJWTTokenProvider.RefreshToken(
            jwtToken.ValidFrom,
            jwtToken.ValidTo,
            jwtToken.Claims.First(c => c.Type == Claims.Family).Value,
            jwtToken.Claims.First(c => c.Type == Claims.UserId).Value,
            int.Parse(jwtToken.Claims.First(c => c.Type == Claims.Counter).Value),
            nonceHash
        );
    }

    private JwtSecurityToken ParseAndValidateToken(string token, TokenType tokenType)
    {
        new JwtSecurityTokenHandler().ValidateToken(token, GetTokenValidationParameters(jWTConfig), out var securityToken);
        if (securityToken is JwtSecurityToken jwtToken && jwtToken.Claims.First(c => c.Type == Claims.Type).Value == tokenType.ToString())
            return jwtToken;

        throw new SecurityTokenValidationException("Invalid token type");
    }

    /// <summary>
    /// The time a token is accepted after it has expired
    /// </summary>
    public static readonly TimeSpan TokenClockSkew = TimeSpan.FromSeconds(5);

    public static TokenValidationParameters GetTokenValidationParameters(JWTConfig jWTConfig)
    {
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jWTConfig.Authority,
            ValidAudience = jWTConfig.Audience,
            IssuerSigningKey = jWTConfig.SymmetricSecurityKey(),
            ClockSkew = TokenClockSkew
        };
    }

    public static async Task ValidateAccessTokenAsync(TokenValidatedContext context, ITokenFamilyStore store)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var jwtToken = context.SecurityToken as JsonWebToken ?? throw new Exception("Invalid token");

        var tokenTypeClaim = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.Type);
        if (tokenTypeClaim == null || tokenTypeClaim.Value != TokenType.AccessToken.ToString())
        {
            context.Fail("Invalid token type.");
            return;
        }
        var tokenFamilyClaim = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.Family);
        if (tokenFamilyClaim == null || string.IsNullOrEmpty(tokenFamilyClaim.Value))
        {
            context.Fail("Invalid token.");
            return;
        }
        var userIdClaim = jwtToken.Claims.FirstOrDefault(c => c.Type == Claims.UserId);
        if (userIdClaim == null || string.IsNullOrEmpty(userIdClaim.Value))
        {
            context.Fail("Invalid token.");
            return;
        }

        if (tokenFamilyClaim.Value != TemporaryFamilyId)
        {
            var tokenFamily = await store.GetTokenFamilyAsync(userIdClaim.Value, tokenFamilyClaim.Value, context.HttpContext.RequestAborted);
            if (tokenFamily == null)
            {
                context.Fail("Invalid token.");
                return;
            }
        }
    }

    string IJWTTokenProvider.TemporaryFamilyId => TemporaryFamilyId;

    public IJWTTokenProvider.TokenFamilyReference? GetTokenFamily(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return null;

        // Only an access token is tied to a token family that can be revoked
        if (user.FindFirst(Claims.Type)?.Value != TokenType.AccessToken.ToString())
            return null;

        // The user ID claim is renamed if the handler maps inbound claims
        var userId = (user.FindFirst(Claims.UserId) ?? user.FindFirst(ClaimTypes.Sid))?.Value;
        var tokenFamilyId = user.FindFirst(Claims.Family)?.Value;
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(tokenFamilyId) || tokenFamilyId == TemporaryFamilyId)
            return null;

        return new IJWTTokenProvider.TokenFamilyReference(userId, tokenFamilyId);
    }

    private enum TokenType
    {
        AccessToken,
        RefreshToken,
        SigninToken,
        SingleOperationToken,
        McpToken
    }

    private static class Claims
    {
        public const string Type = "typ";
        public const string UserId = "sid";
        public const string Family = "fam";
        public const string Counter = "cnt";
        public const string IssuedAt = "iat";
        public const string Operation = "sop";
        public const string ResourceId = "rid";
        public const string Nonce = "nce";
        public const string PreviousNonce = "pnc";
        public const string TokenId = "mti";
        public const string UniqueId = "jti";
    }

}

