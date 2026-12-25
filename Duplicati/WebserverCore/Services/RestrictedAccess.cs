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

using System.Security.Claims;
using Duplicati.Library.Utility;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// What the caller of the current request is allowed to do.
/// A caller with the restricted login is limited by its rules; all others are not limited.
/// </summary>
/// <param name="httpContextAccessor">The accessor of the current request</param>
/// <param name="store">The store of the restricted login</param>
public class RestrictedAccess(IHttpContextAccessor httpContextAccessor, IRestrictedLoginStore store)
{
    /// <summary>
    /// The restore options the restricted login can set, which only make a restore write less
    /// </summary>
    private static readonly HashSet<string> AllowedRestoreOptions = new(StringComparer.OrdinalIgnoreCase) { "skip-existing-files" };

    /// <summary>
    /// The rules the caller is limited by, or <c>null</c> if the caller has full access
    /// </summary>
    public RestrictedLoginEntry? Current
        => !IsRestricted(httpContextAccessor.HttpContext?.User)
            ? null
            : store.Get() ?? throw new UnauthorizedException("The restricted login has been removed");

    /// <summary>
    /// Checks if a user has a session that was started with the restricted login
    /// </summary>
    /// <param name="user">The user of a request</param>
    /// <returns><c>true</c> if the user is limited</returns>
    private static bool IsRestricted(ClaimsPrincipal? user)
        // The type of the user ID claim depends on whether the handler maps inbound claims
        => user != null && user.Claims.Any(x => x.Type is "sid" or ClaimTypes.Sid && x.Value == IRestrictedLoginStore.UserId);

    /// <summary>
    /// Requires that the caller has at least the given level
    /// </summary>
    /// <param name="level">The level that is needed</param>
    public void RequireLevel(RestrictedLoginLevel level)
    {
        var current = Current;
        if (current != null && current.Level < level)
            throw new ForbiddenException($"This login has the permission level {current.Level}, and the request needs {level}");
    }

    /// <summary>
    /// Requires that the caller has full access
    /// </summary>
    public void RequireFullAccess()
    {
        if (Current != null)
            throw new ForbiddenException("This login is not allowed to make this request");
    }

    /// <summary>
    /// Checks a restore against the rules of the caller
    /// </summary>
    /// <param name="input">The restore the caller asks for</param>
    /// <returns>The restore to make</returns>
    public RestoreInputDto CheckRestore(RestoreInputDto input)
    {
        var current = Current;
        if (current == null)
            return input;

        // An option can do anything, such as running a script or sending the files elsewhere
        if (input.options?.Keys.Any(x => !AllowedRestoreOptions.Contains(x)) == true)
            throw new ForbiddenException("This login is not allowed to set these options for a restore");

        return input with
        {
            restore_path = RestoreTargetRules.Resolve(input.restore_path, current.RestoreRoots, "This login"),
            // These are only used for a remote destination, which is never one of the folders
            connection_string_id = null,
            source_prefix = null
        };
    }

    /// <summary>
    /// Removes what the caller must not see from a list of backups
    /// </summary>
    /// <param name="backups">The backups</param>
    /// <returns>The backups to return</returns>
    public IEnumerable<BackupAndScheduleOutputDto> Redact(IEnumerable<BackupAndScheduleOutputDto> backups)
        => Current == null ? backups : RedactAll(backups);

    /// <summary>
    /// Removes what the caller must not see from a backup
    /// </summary>
    /// <param name="backup">The backup</param>
    /// <returns>The backup to return</returns>
    public BackupDto Redact(BackupDto backup)
        => Current == null ? backup : RedactBackup(backup);

    /// <summary>
    /// Removes what the restricted login must not see from a list of backups
    /// </summary>
    /// <param name="backups">The backups</param>
    /// <returns>The backups without the setup of them</returns>
    public static IEnumerable<BackupAndScheduleOutputDto> RedactAll(IEnumerable<BackupAndScheduleOutputDto> backups)
        => backups.Select(x => x with { Backup = RedactBackup(x.Backup) }).ToArray();

    /// <summary>
    /// Removes the destination, apart from the type of it, and the settings from a backup.
    /// Masking the passwords is not enough, as the address and the user name are left in the URL.
    /// </summary>
    /// <param name="backup">The backup</param>
    /// <returns>The backup without the setup of it</returns>
    private static BackupDto RedactBackup(BackupDto backup)
        => backup with
        {
            TargetURL = RedactUrl(backup.TargetURL),
            ConnectionStringID = -1,
            DBPath = string.Empty,
            // The source of a remote backup holds a URL after the name it is mounted as
            Sources = (backup.Sources ?? []).Select(x => x.StartsWith('@') ? x.Split('|')[0] : x).ToArray(),
            Settings = backup.Settings == null ? null : [],
            AdditionalTargetURLs = (backup.AdditionalTargetURLs ?? []).Select(x => x with
            {
                TargetUrl = RedactUrl(x.TargetUrl),
                ConnectionStringID = -1,
                Options = null
            }).ToArray()
        };

    /// <summary>
    /// Removes all but the scheme from a URL
    /// </summary>
    /// <param name="url">The URL</param>
    /// <returns>The scheme, in the form of a URL</returns>
    private static string RedactUrl(string? url)
        => $"{Utility.GuessScheme(url) ?? "file"}://";
}
