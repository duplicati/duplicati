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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Duplicati.Library.AutoUpdater;
using Microsoft.Win32;

namespace Duplicati.Server;

/// <summary>
/// Locates the home folders of the users of the computer. A server that runs as a service has
/// the home folder of the service account, which is not where the files of the users are, so
/// the home folder of each user is exposed as a special folder of its own.
/// </summary>
public static class UserHomeFolders
{
    /// <summary>
    /// The prefix of the special folder tokens for the home folders
    /// </summary>
    public const string TokenPrefix = "%USER_HOME_";

    /// <summary>
    /// The node kind for the home folder of a user
    /// </summary>
    public const string NodeKind = "special:user_home";

    /// <summary>
    /// The first user id that Linux distributions give to people rather than to services
    /// </summary>
    private const uint FirstRegularUserId = 1000;

    /// <summary>
    /// The user id of "nobody"
    /// </summary>
    private const uint NobodyUserId = 65534;

    /// <summary>
    /// The home folder of a user
    /// </summary>
    /// <param name="Name">The name of the user</param>
    /// <param name="Path">The home folder</param>
    public sealed record UserHome(string Name, string Path);

    /// <summary>
    /// Gets the special folder token for the home folder of a user
    /// </summary>
    /// <param name="name">The name of the user</param>
    /// <returns>The token, such as <c>%USER_HOME_alice%</c></returns>
    public static string TokenFor(string name)
        => TokenPrefix + name + "%";

    /// <summary>
    /// Checks if the server runs as the account of the system, which has no files of its own to
    /// back up, but can read those of the users
    /// </summary>
    /// <returns>True for LocalSystem on Windows, and for root elsewhere</returns>
    public static bool RunsAsSystemAccount()
    {
        if (!OperatingSystem.IsWindows())
            return ProcessInfo.IsPrivileged();

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.IsSystem;
    }

    /// <summary>
    /// Lists the home folders of the users of this computer, sorted by name
    /// </summary>
    /// <returns>The home folders</returns>
    public static IEnumerable<UserHome> Enumerate()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return FromWindowsProfiles(ReadWindowsProfiles());
            if (OperatingSystem.IsMacOS())
                return FromMacOSUsersFolder("/Users");
            return FromPasswd(File.ReadLines("/etc/passwd"));
        }
        catch
        {
            // Without the list, the folders can still be picked from the root of the file system
            return [];
        }
    }

    /// <summary>
    /// Reads the user profiles known to Windows
    /// </summary>
    /// <returns>The security identifier and the folder of each profile</returns>
    [SupportedOSPlatform("windows")]
    private static List<(string Sid, string? Path)> ReadWindowsProfiles()
    {
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (list == null)
            return [];

        var result = new List<(string, string?)>();
        foreach (var sid in list.GetSubKeyNames())
        {
            using var profile = list.OpenSubKey(sid);
            result.Add((sid, profile?.GetValue("ProfileImagePath") as string));
        }
        return result;
    }

    /// <summary>
    /// Picks the home folders of people from the Windows profiles
    /// </summary>
    /// <param name="profiles">The security identifier and the folder of each profile</param>
    /// <returns>The home folders</returns>
    public static IEnumerable<UserHome> FromWindowsProfiles(IEnumerable<(string Sid, string? Path)> profiles)
        => ToUserHomes(profiles
            // Local and domain accounts, and Microsoft Entra ID accounts. The others are service accounts
            .Where(x => x.Sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || x.Sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
            .Select(x => x.Path?.TrimEnd('\\'))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => new UserHome(x!.Substring(x.LastIndexOf('\\') + 1), x)));

    /// <summary>
    /// Picks the home folders of people from the lines of a passwd file
    /// </summary>
    /// <param name="lines">The lines of the file</param>
    /// <returns>The home folders</returns>
    public static IEnumerable<UserHome> FromPasswd(IEnumerable<string> lines)
        => ToUserHomes(lines
            .Select(x => x.Split(':'))
            .Where(x => x.Length >= 7 && uint.TryParse(x[2], out var id) && id >= FirstRegularUserId && id != NobodyUserId)
            .Select(x => new UserHome(x[0], x[5])));

    /// <summary>
    /// Lists the home folders in the folder where macOS keeps them
    /// </summary>
    /// <param name="usersFolder">The folder holding the home folders</param>
    /// <returns>The home folders</returns>
    public static IEnumerable<UserHome> FromMacOSUsersFolder(string usersFolder)
        => ToUserHomes(Directory.EnumerateDirectories(usersFolder)
            .Select(x => new UserHome(Path.GetFileName(x), x))
            .Where(x => !x.Name.StartsWith('.') && x.Name != "Shared"));

    /// <summary>
    /// Keeps one home folder per user and folder, and leaves out those that cannot be a special folder
    /// </summary>
    /// <param name="homes">The home folders</param>
    /// <returns>The home folders, sorted by name</returns>
    private static List<UserHome> ToUserHomes(IEnumerable<UserHome> homes)
        => homes
            // A name with the token delimiter cannot be expressed as a special folder
            .Where(x => x.Name.Length > 0 && !x.Name.Contains('%') && x.Path.Length > 0 && x.Path != "/")
            .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
