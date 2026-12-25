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

using Duplicati.Library.Logging;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Middlewares;
using Duplicati.WebserverCore.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace Duplicati.WebserverCore.Endpoints.V1;

public partial class Auth : IEndpointV1
{
    private static readonly string LOGTAG = Log.LogTagFromType<Auth>();

    private const string COOKIE_NAME = "RefreshToken";

    private static string GetCookieName(IHttpContextAccessor httpContextAccessor)
        => $"{COOKIE_NAME}_{httpContextAccessor.HttpContext?.Request.Host.Port ?? 0}";

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("auth/refresh", async ([FromServices] ILoginProvider loginProvider, [FromServices] JWTConfig jWTConfig, [FromServices] IHttpContextAccessor httpContextAccessor, [FromBody] Dto.RefreshTokenInputDto? input, CancellationToken ct) =>
        {
            var cookieName = GetCookieName(httpContextAccessor);
            if (httpContextAccessor.HttpContext!.Request.Cookies.TryGetValue(cookieName, out var refreshTokenString))
            {
                try
                {
                    var result = await loginProvider.PerformLoginWithRefreshTokenAsync(refreshTokenString, input?.Nonce ?? "", ct);
                    AddCookie(httpContextAccessor.HttpContext, cookieName, result.RefreshToken, DateTimeOffset.UtcNow.AddMinutes(jWTConfig.RefreshTokenDurationInMinutes));
                    return new Dto.AccessTokenOutputDto(result.AccessToken, result.Nonce);
                }
                catch (Exception ex)
                {
                    // A refresh token that has expired, was signed with an older key, or was
                    // already used is an expected answer, such as for a page loaded with an old cookie
                    if (ex is UnauthorizedException || ex is SecurityTokenException || ex is SecurityTokenArgumentException)
                        Log.WriteVerboseMessage(LOGTAG, "RefreshTokenRejected", ex, "Refresh token rejected: {0}", ex.Message);
                    else
                        Log.WriteErrorMessage(LOGTAG, "RefreshTokenError", ex, "Failed to refresh token");
                    // Any error with the refresh token should be treated as unauthorized
                    throw new UnauthorizedException("Failed to refresh token");
                }
            }

            throw new UnauthorizedException("Authorization failed due to missing cookie.");
        });

        group.MapPost("auth/signin", async ([FromServices] ILoginProvider loginProvider, [FromServices] JWTConfig jWTConfig, [FromServices] IHttpContextAccessor httpContextAccessor, [FromServices] Connection connection, [FromBody] Dto.SigninInputDto input, CancellationToken ct) =>
        {
            if (connection.ApplicationSettings.DisableSigninTokens)
                throw new UnauthorizedException("Signin tokens are disabled");

            var cookieName = GetCookieName(httpContextAccessor);
            try
            {
                var result = await loginProvider.PerformLoginWithSigninTokenAsync(input.SigninToken, !(input.RememberMe ?? false), ct);
                if (!string.IsNullOrWhiteSpace(result.RefreshToken))
                    AddCookie(httpContextAccessor.HttpContext!, cookieName, result.RefreshToken, DateTimeOffset.UtcNow.AddMinutes(jWTConfig.RefreshTokenDurationInMinutes));
                return new Dto.AccessTokenOutputDto(result.AccessToken, result.Nonce);
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "SigninTokenError", ex, "Failed to sign in");

                // Any error with the signin token should be treated as unauthorized
                if (ex is SecurityTokenExpiredException)
                    throw new UnauthorizedException("Signin token expired");
                if (ex is UnauthorizedException)
                    throw;

                throw new UnauthorizedException("Failed to sign in");
            }
        });

        group.MapPost("auth/login", async ([FromServices] ILoginProvider loginProvider, [FromServices] JWTConfig jWTConfig, [FromServices] IHttpContextAccessor httpContextAccessor, [FromBody] Dto.LoginInputDto input, CancellationToken ct) =>
        {
            var cookieName = GetCookieName(httpContextAccessor);
            try
            {
                var result = await loginProvider.PerformLoginWithPasswordAsync(input.Password, !(input.RememberMe ?? false), ct);
                if (!string.IsNullOrWhiteSpace(result.RefreshToken))
                    AddCookie(httpContextAccessor.HttpContext!, cookieName, result.RefreshToken, DateTimeOffset.UtcNow.AddMinutes(jWTConfig.RefreshTokenDurationInMinutes));
                return new Dto.AccessTokenOutputDto(result.AccessToken, result.Nonce);
            }
            catch (TooManyRequestsException)
            {
                // Let the client know it is being throttled
                throw;
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "PasswordLoginError", ex, "Failed to log in");
                // Any error with the password should be treated as unauthorized
                throw new UnauthorizedException("Failed to log in");
            }
        });

        group.MapPost("auth/issuesignintoken", async ([FromServices] Connection connection, [FromServices] IJWTTokenProvider tokenProvider, [FromServices] ILoginAttemptThrottle loginThrottle, [FromBody] Dto.IssueSigninTokenInputDto input, CancellationToken ct) =>
        {
            if (connection.ApplicationSettings.DisableSigninTokens)
                throw new UnauthorizedException("Signin tokens are disabled");

            if (!await loginThrottle.VerifyAsync(() => connection.ApplicationSettings.VerifyWebserverPassword(input.Password), ct))
                throw new UnauthorizedException("Incorrect password");

            var signinToken = tokenProvider.CreateSigninToken("web-api", true);
            return new Dto.SigninTokenOutputDto(signinToken);
        });

        group.MapPost("auth/refresh/logout", ([FromServices] ILoginProvider loginProvider, [FromServices] IHttpContextAccessor httpContextAccessor, [FromBody] Dto.RefreshTokenInputDto? input) =>
            PerformLogout(loginProvider, httpContextAccessor, input));

        group.MapPost("auth/issuetoken/{operation}", ([FromServices] Connection connection, [FromServices] IJWTTokenProvider tokenProvider, [FromServices] IHttpContextAccessor httpContextAccessor, [FromServices] RestrictedAccess access, [FromRoute] string operation, [FromQuery] long? id) =>
        {
            // The download has no login, so what the login can download is decided when the token is issued
            if (operation == RestoreDownload.TokenOperation)
                access.RequireLevel(RestrictedLoginLevel.Restore);
            else if (operation != "websocket")
                access.RequireFullAccess();

            string? resourceId;
            switch (operation)
            {
                case "bugreport":
                case RestoreDownload.TokenOperation:
                    // A download token only works for the one file it is issued for
                    if (id == null)
                        throw new BadRequestException("The id of the file to download is required");
                    resourceId = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;

                case "websocket":
                    resourceId = null;
                    break;

                default:
                    throw new BadRequestException("Invalid operation");
            }
            var singleOperationToken = CreateSingleOperationToken(tokenProvider, httpContextAccessor.HttpContext?.User, operation, resourceId);
            return new Dto.SingleOperationTokenOutputDto(singleOperationToken);
        }).RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapPost("auth/issue-forever-token", ([FromServices] Connection connection, [FromServices] IJWTTokenProvider tokenProvider) =>
        {
            var res = connection.ApplicationSettings.ConsumeForeverToken();
            if (res == null)
                throw new UnauthorizedException("Forever tokens are not enabled");
            if (!res.Value)
                throw new UnauthorizedException("Cannot generate multiple forever tokens, restart the server to generate a new one");

            return new Dto.AccessTokenOutputDto(tokenProvider.CreateForeverToken(), null);
        }).RequireAuthorization();

        group.MapPost("auth/status", ([FromServices] IHttpContextAccessor httpContextAccessor, [FromServices] IJWTTokenProvider tokenProvider, [FromServices] RestrictedAccess access) =>
        {
            var httpContext = httpContextAccessor.HttpContext;
            var user = httpContext?.User;
            var isAuthenticated = user?.Identity?.IsAuthenticated ?? false;

            // Return 200, to avoid showing this probe as an error in browser devtools and logs
            if (!isAuthenticated)
                return Results.Ok(new
                {
                    authorized = false,
                    message = "Not authorized",
                });

            var restricted = access.Current;

            // If we are authenticated, we can return the socket token
            return Results.Ok(new
            {
                authorized = true,
                message = "Authorized",
                socketToken = CreateSingleOperationToken(tokenProvider, user, "websocket", null),
                accessLevel = restricted?.Level.ToString() ?? "Full",
                restoreRoots = restricted?.RestoreRoots ?? [],
            });
        });
    }

    /// <summary>
    /// The user ID of a single operation token that is not issued to a login with a token family
    /// </summary>
    private const string SingleOperationTokenUserId = "web-api";

    /// <summary>
    /// Creates a single operation token that is tied to the login of the request, so the token
    /// and what it gives access to stops working when that login is revoked
    /// </summary>
    /// <param name="tokenProvider">The token provider</param>
    /// <param name="user">The user of the request asking for the token</param>
    /// <param name="operation">The operation the token is for</param>
    /// <param name="resourceId">The id of the one item the token works for, or <c>null</c> if the operation has no item</param>
    /// <returns>The single operation token</returns>
    private static string CreateSingleOperationToken(IJWTTokenProvider tokenProvider, System.Security.Claims.ClaimsPrincipal? user, string operation, string? resourceId)
    {
        var tokenFamily = tokenProvider.GetTokenFamily(user);
        return tokenProvider.CreateSingleOperationToken(tokenFamily?.UserId ?? SingleOperationTokenUserId, operation, resourceId, tokenFamily?.TokenFamilyId);
    }

    /// <summary>
    /// The path of the refresh token cookie, relative to the prefix the server is served under
    /// </summary>
    private const string CookiePath = "/api/v1/auth/refresh";

    /// <summary>
    /// Gets the path of the refresh token cookie as the browser sees it. Behind a reverse proxy
    /// that serves the server under a prefix, the browser requests the refresh endpoint below that
    /// prefix, so the cookie must be set for it; the prefix is the same one the index page uses
    /// for the base href.
    /// </summary>
    private static string GetCookiePath(HttpContext context)
    {
        var prefix = StaticFilesExtensions.GetForwardedPrefix(context.Request).Trim().TrimEnd('/');

        // The prefix comes from a header, so only a plain absolute path is used, as anything else
        // would not match the request path, or could add attributes to the cookie
        if (prefix.Length == 0 || !prefix.StartsWith('/') || prefix.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == ';' || c == ','))
            return CookiePath;

        return prefix + CookiePath;
    }

    /// <summary>
    /// Sets the refresh token cookie. It has no domain, so it is for the host the browser asked
    /// for. The host the server sees can be another one, behind a reverse proxy that does not
    /// pass the Host header on, and the browser rejects a cookie for a domain it did not ask for.
    /// </summary>
    private static void AddCookie(HttpContext context, string name, string value, DateTimeOffset expires)
    {
        // Earlier versions set the cookie for the domain, which the browser keeps as a separate
        // cookie of the same name; it would be sent along with this one, holding a refresh token
        // that has been replaced
        DeleteDomainCookie(context, name);

        context.Response.Cookies.Append(name, value, new CookieOptions
        {
            Expires = expires,
            Path = GetCookiePath(context),
            Secure = context.Request.IsHttps,
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            IsEssential = true
        });
    }

    /// <summary>
    /// Removes the refresh token cookie that earlier versions set for the domain of the request
    /// </summary>
    private static void DeleteDomainCookie(HttpContext context, string name)
        => context.Response.Cookies.Delete(name, new CookieOptions
        {
            Path = GetCookiePath(context),
            Domain = context.Request.Host.Host
        });

    private static async Task<object> PerformLogout(ILoginProvider loginProvider, IHttpContextAccessor httpContextAccessor, Dto.RefreshTokenInputDto? input)
    {
        var context = httpContextAccessor.HttpContext!;
        var cookieName = GetCookieName(httpContextAccessor);
        if (context.Request.Cookies.TryGetValue(cookieName, out var refreshTokenString))
        {
            try
            {
                // Must be awaited, otherwise exceptions from the async call are
                // never observed by the catch below and the intended
                // "ignore invalid refresh tokens" handling does not run.
                await loginProvider.PerformLogoutWithRefreshTokenAsync(refreshTokenString, input?.Nonce, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore invalid refresh tokens
            }
        }

        // Also remove the cookie, in case we failed to delete it.
        // The Path and Domain must match the values used when the cookie was
        // created (see AddCookie), otherwise the browser will not match and
        // remove the stored cookie. One set by an earlier version, for the
        // domain, is removed as well.
        context.Response.Cookies.Delete(cookieName, new CookieOptions
        {
            Path = GetCookiePath(context)
        });
        DeleteDomainCookie(context, cookieName);
        return new { success = true };
    }

}
