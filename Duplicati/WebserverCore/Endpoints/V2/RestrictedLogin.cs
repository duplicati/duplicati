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

using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V2;

/// <summary>
/// Endpoints for managing the restricted login, a second password that gives access to a part of the API.
/// They are not open to the restricted login itself.
/// </summary>
public class RestrictedLogin : IEndpointV2
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/restricted-login", ([FromServices] IRestrictedLoginStore store)
            => ExecuteGet(store))
            .RequireAuthorization();

        group.MapPut("/restricted-login", ([FromServices] IRestrictedLoginStore store, [FromServices] ILoginProvider loginProvider, [FromServices] Connection connection, [FromBody] SetRestrictedLoginInputDto input, CancellationToken ct)
            => ExecuteSetAsync(store, loginProvider, connection, input, ct))
            .RequireAuthorization();

        group.MapDelete("/restricted-login", ([FromServices] IRestrictedLoginStore store, [FromServices] ILoginProvider loginProvider, CancellationToken ct)
            => ExecuteDeleteAsync(store, loginProvider, ct))
            .RequireAuthorization();
    }

    private static ResponseEnvelope<RestrictedLoginDto> ExecuteGet(IRestrictedLoginStore store)
    {
        var entry = store.Get();
        return ResponseEnvelope.Result(new RestrictedLoginDto(entry != null, entry?.Level, entry?.RestoreRoots ?? []));
    }

    private static async Task<ResponseEnvelope<RestrictedLoginDto>> ExecuteSetAsync(IRestrictedLoginStore store, ILoginProvider loginProvider, Connection connection, SetRestrictedLoginInputDto input, CancellationToken ct)
    {
        if (!Enum.IsDefined(input.Level))
            throw new BadRequestException("Unknown permission level");

        // The password decides which login it is, so the two must differ
        if (!string.IsNullOrWhiteSpace(input.Password) && connection.ApplicationSettings.VerifyWebserverPassword(input.Password))
            throw new BadRequestException("The restricted login needs another password than the one of the server");

        var restoreRoots = (input.RestoreRoots ?? []).Select(x => x?.Trim() ?? string.Empty).Where(x => x.Length > 0).Distinct().ToArray();
        if (restoreRoots.Length > 0 && input.Level < RestrictedLoginLevel.Restore)
            throw new BadRequestException("Restore folders can only be given with the Restore level");
        var relative = restoreRoots.Where(x => !Path.IsPathFullyQualified(x)).ToList();
        if (relative.Count > 0)
            throw new BadRequestException($"Restore folders must be full paths: {string.Join(", ", relative)}");

        if (!store.Set(input.Password, new RestrictedLoginEntry(input.Level, restoreRoots)))
            throw new BadRequestException("The restricted login needs a password");

        // The open sessions have to log in again, as the password or the rules have changed
        await loginProvider.PerformCompleteLogoutAsync(IRestrictedLoginStore.UserId, ct);
        return ExecuteGet(store);
    }

    private static async Task<ResponseEnvelope<object>> ExecuteDeleteAsync(IRestrictedLoginStore store, ILoginProvider loginProvider, CancellationToken ct)
    {
        if (!store.Remove())
            throw new NotFoundException("There is no restricted login");

        await loginProvider.PerformCompleteLogoutAsync(IRestrictedLoginStore.UserId, ct);
        return ResponseEnvelope.Result<object>(null);
    }
}
