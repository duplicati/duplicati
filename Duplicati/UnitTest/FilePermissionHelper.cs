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
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Duplicati.UnitTest;

/// <summary>
/// Reads who can access a file, for the tests of files that hold restored data
/// </summary>
internal static class FilePermissionHelper
{
    /// <summary>
    /// Whether only the current user can access the file: mode 0600, or on Windows
    /// protected rules for the current user, SYSTEM and Administrators alone
    /// </summary>
    /// <param name="path">The file</param>
    /// <returns><c>true</c> if nobody else has access</returns>
    public static bool IsLimitedToOwner(string path)
        => OperatingSystem.IsWindows()
            ? IsLimitedToOwnerWindows(path)
            : File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);

    /// <summary>
    /// Describes who can access the file, in a form that is the same for two files with the same access
    /// </summary>
    /// <param name="path">The file</param>
    /// <returns>The mode, or on Windows the access rules and whether they are inherited</returns>
    public static string DescribeAccess(string path)
        => OperatingSystem.IsWindows()
            ? DescribeAccessWindows(path)
            : File.GetUnixFileMode(path).ToString();

    /// <summary>
    /// Describes the access a new file gets in a folder
    /// </summary>
    /// <param name="folder">The folder</param>
    /// <returns>The description, as <see cref="DescribeAccess"/> gives it</returns>
    public static string DescribeNewFileAccess(string folder)
    {
        var probe = Path.Combine(folder, "access-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(probe, []);
        try
        {
            return DescribeAccess(probe);
        }
        finally
        {
            File.Delete(probe);
        }
    }

    /// <summary>
    /// Lets other users read the new files in a folder, as in a shared folder. Elsewhere than
    /// on Windows the umask decides, and nothing is changed.
    /// </summary>
    /// <param name="folder">The folder</param>
    public static void LetOthersReadNewFiles(string folder)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
            AddInheritedReadForUsers(folder);
    }

    [SupportedOSPlatform("windows")]
    private static void AddInheritedReadForUsers(string folder)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsLimitedToOwnerWindows(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        if (!security.AreAccessRulesProtected)
            return false;

        var allowed = new[]
        {
            WindowsIdentity.GetCurrent().User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        return rules.Count > 0 && rules.All(x => allowed.Contains((SecurityIdentifier)x.IdentityReference));
    }

    [SupportedOSPlatform("windows")]
    private static string DescribeAccessWindows(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(x => $"{x.IdentityReference.Value}:{x.AccessControlType}:{x.FileSystemRights}:{(x.IsInherited ? "inherited" : "own")}")
            .OrderBy(x => x, StringComparer.Ordinal);
        return $"protected={security.AreAccessRulesProtected};" + string.Join(";", rules);
    }
}
