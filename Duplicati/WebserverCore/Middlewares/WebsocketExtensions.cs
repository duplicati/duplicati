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
using Duplicati.Library.Logging;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Abstractions.Notifications;
using Duplicati.WebserverCore.Mcp;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;

namespace Duplicati.WebserverCore.Middlewares;

public static class WebsocketExtensions
{
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(WebsocketExtensions));

    /// <summary>
    /// The time a client is given to answer the close message when the server stops
    /// </summary>
    private static readonly TimeSpan StopCloseTimeout = TimeSpan.FromSeconds(2);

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
                var rejection = McpServerSetup.GetRejection(context.Request, hostnameValidator, PreSharedKeyFilter.PreSharedKey, corsPolicy);
                if (rejection != null)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "text/plain";
                    await context.Response.WriteAsync(rejection);
                    return;
                }

                if (context.User.Identity?.IsAuthenticated == false)
                {
                    if (context.WebSockets.IsWebSocketRequest)
                    {
                        await HandleWebSocketAsync(context, webSocket =>
                            context.RequestServices.GetRequiredService<IWebsocketAuthenticator>().AddConnectionAsync(webSocket));
                    }
                    else
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    }
                    return;
                }

                if (context.WebSockets.IsWebSocketRequest)
                {
                    var tokenFamily = context.RequestServices.GetRequiredService<IJWTTokenProvider>().GetTokenFamily(context.User);
                    await HandleWebSocketAsync(context, webSocket =>
                        context.RequestServices.GetRequiredService<IWebsocketAccessor>().AddConnectionAsync(webSocket, true, tokenFamily));
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
            }
        });
    }

    /// <summary>
    /// Accepts the websocket and handles it until it is closed or the server stops.
    /// The web server waits for its open requests when it stops, and a websocket is a request
    /// that is open until the client leaves, so it has to be closed here.
    /// </summary>
    /// <param name="context">The context of the upgrade request</param>
    /// <param name="handler">Handles the connection, and returns when it is closed</param>
    private static async Task HandleWebSocketAsync(HttpContext context, Func<WebSocket, Task> handler)
    {
        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
        using var handled = new CancellationTokenSource();
        var handledToken = handled.Token;
        using var registration = stopping.Register(() => _ = CloseForStopAsync(webSocket, handledToken));

        try
        {
            await handler(webSocket);
        }
        catch (Exception ex) when (stopping.IsCancellationRequested)
        {
            Log.WriteVerboseMessage(LOGTAG, "WebsocketClosedByStop", ex, "The websocket connection was closed because the server is stopping");
        }
        finally
        {
            handled.Cancel();
        }
    }

    /// <summary>
    /// Tells the client that the server is stopping, and drops the connection if the client does not answer
    /// </summary>
    /// <param name="webSocket">The connection to close</param>
    /// <param name="handled">Cancelled when the connection is no longer handled</param>
    private static async Task CloseForStopAsync(WebSocket webSocket, CancellationToken handled)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(handled);
            timeout.CancelAfter(StopCloseTimeout);
            await webSocket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "The server is stopping", timeout.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
        }
        catch (Exception ex)
        {
            // The wait always ends here, either as the client answered, or as the time is up
            if (handled.IsCancellationRequested)
                return;

            Log.WriteVerboseMessage(LOGTAG, "WebsocketStopCloseFailed", ex, "The websocket client did not answer the close message, dropping the connection");
            webSocket.Abort();
        }
    }
}
