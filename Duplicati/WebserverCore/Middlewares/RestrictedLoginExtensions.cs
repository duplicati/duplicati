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

using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using Microsoft.AspNetCore.Authorization;

namespace Duplicati.WebserverCore.Middlewares;

/// <summary>
/// Limits the requests that a session of the restricted login can make
/// </summary>
public static class RestrictedLoginExtensions
{
    /// <summary>
    /// Marks an endpoint that the restricted login can use
    /// </summary>
    /// <param name="Level">The level the login needs</param>
    public sealed record AllowRestrictedLoginMetadata(RestrictedLoginLevel Level);

    /// <summary>
    /// Lets the restricted login use an endpoint. An endpoint without this is refused, so a new
    /// endpoint is only open to the restricted login if it is decided that it should be.
    /// </summary>
    /// <param name="builder">The endpoint</param>
    /// <param name="level">The level the login needs</param>
    /// <returns>The endpoint</returns>
    public static RouteHandlerBuilder AllowRestrictedLogin(this RouteHandlerBuilder builder, RestrictedLoginLevel level)
        => builder.WithMetadata(new AllowRestrictedLoginMetadata(level));

    /// <summary>
    /// Refuses the requests of the restricted login to the endpoints that are not marked for it.
    /// The endpoints that need no login are not limited, as they can be called without one.
    /// </summary>
    /// <param name="app">The application</param>
    /// <returns>The application</returns>
    public static IApplicationBuilder UseRestrictedLoginAccessControl(this IApplicationBuilder app)
        => app.Use((context, next) =>
        {
            var metadata = context.GetEndpoint()?.Metadata;
            if (metadata?.GetMetadata<IAuthorizeData>() != null)
            {
                var access = context.RequestServices.GetRequiredService<RestrictedAccess>();
                if (metadata.GetMetadata<AllowRestrictedLoginMetadata>() is { } allowed)
                    access.RequireLevel(allowed.Level);
                else
                    access.RequireFullAccess();
            }

            return next(context);
        });
}
