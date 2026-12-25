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
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;

namespace Duplicati.WebserverCore.Endpoints.V1;

public class Notification : IEndpointV1
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/notification/{id}", ([FromRoute] long id, [FromServices] INotificationService notificationService)
            => notificationService.GetNotification(id))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapGet("/notifications", ([FromServices] INotificationService notificationService)
            => notificationService.GetNotifications())
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapDelete("/notification/{id}", ([FromRoute] long id, [FromServices] INotificationService notificationService)
            => notificationService.DeleteNotification(id))
            .RequireAuthorization();

        group.MapDelete("/notifications", ([FromServices] INotificationService notificationService)
            => notificationService.DeleteAllNotifications())
            .RequireAuthorization();
    }
}
