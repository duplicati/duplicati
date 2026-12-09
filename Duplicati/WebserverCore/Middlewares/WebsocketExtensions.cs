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
using System.Net.WebSockets;
using System.Text;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Abstractions.Notifications;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;

namespace Duplicati.WebserverCore.Middlewares;

public static class WebsocketExtensions
{
    internal static bool IsRequestAllowed(HttpContext context, IHostnameValidator hostnameValidator, CorsPolicy? corsPolicy = null)
    {
        if (!string.IsNullOrEmpty(PreSharedKeyFilter.PreSharedKey)
            && !PreSharedKeyFilter.HasValidPreSharedKey(context.Request, PreSharedKeyFilter.PreSharedKey))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return false;
        }

        var hostname = context.Request.Host.Host;
        if (!hostnameValidator.IsValidHostname(hostname))
            throw new InvalidHostnameException(hostname);

        // Non-browser clients send no Origin header; browsers send one and every value must be valid
        // against either the allowed hostnames or the configured CORS policy.
        foreach (var origin in context.Request.Headers.Origin)
        {
            if (string.IsNullOrWhiteSpace(origin)
                || !Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                || (!hostnameValidator.IsValidHostname(originUri.Host) && !(corsPolicy?.IsOriginAllowed(origin) ?? false)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
        }

        return true;
    }

    public static IApplicationBuilder UseNotifications(this IApplicationBuilder app, string notificationPath)
    {
        var opts = new WebSocketOptions();

        app.UseWebSockets(opts);
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path != notificationPath)
            {
                // TODO: Exceptions have a stack trace pointing to here,
                // if the exception is thrown in the next middleware.
                await next(context);
            }
            else
            {
                var hostnameValidator = context.RequestServices.GetRequiredService<IHostnameValidator>();
                var corsPolicy = context.RequestServices.GetService<IOptions<CorsOptions>>()?.Value.GetPolicy(DuplicatiWebserver.CorsPolicyName);
                if (!IsRequestAllowed(context, hostnameValidator, corsPolicy))
                    return;

                if (context.User.Identity?.IsAuthenticated == false)
                {
                    if (context.WebSockets.IsWebSocketRequest)
                    {
                        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                        await context.RequestServices.GetRequiredService<IWebsocketAuthenticator>().AddConnectionAsync(webSocket);
                    }
                    else
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    }
                    return;
                }

                if (context.WebSockets.IsWebSocketRequest)
                {
                    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                    await context.RequestServices.GetRequiredService<IWebsocketAccessor>().AddConnectionAsync(webSocket, true);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
            }
        });
    }
}