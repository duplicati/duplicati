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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Duplicati.Library.AutoUpdater;

namespace Duplicati.UpdateHelper;

/// <summary>
/// The keys that may sign update manifests: the keys built into the helper, or the OEM
/// key file in the install folder when present, mirroring the server's AutoUpdateSettings
/// </summary>
internal static class TrustedKeys
{
    /// <summary>
    /// The embedded resource holding the built-in keys, one RSAKeyValue XML string per line
    /// </summary>
    public const string EmbeddedResourceName = "AutoUpdateSignKeys.txt";
    /// <summary>
    /// The OEM key file that replaces the built-in keys, located in the install folder
    /// </summary>
    public const string OemKeyFilename = "oem-update-key.txt";

    /// <summary>
    /// Loads the trusted keys for an installation
    /// </summary>
    /// <param name="log">The log</param>
    /// <param name="installDir">The install folder, searched for the OEM key file</param>
    /// <param name="packageTypeId">Optional package type ID of the job being verified</param>
    /// <returns>The keys</returns>
    public static IReadOnlyList<RsaPublicKey> Load(HelperLog log, string installDir, string? packageTypeId = null)
    {
        var text = ReadEmbedded();

        if (TryGetValidatedOemKeyPath(log, installDir, packageTypeId, out var oem))
        {
            log.Write($"Using the signing keys from {oem}");
            text = File.ReadAllText(oem);
        }

        return Parse(text);
    }

    /// <summary>
    /// Returns true if <paramref name="packageTypeId"/> denotes a Unix system-level package format
    /// (.deb, .rpm, or .pkg) whose install directory is expected to be root-owned and not group-writable.
    /// </summary>
    /// <param name="packageTypeId">The package type identifier</param>
    /// <returns>True for Unix system package types</returns>
    internal static bool IsSystemPackageType(string? packageTypeId)
        => !string.IsNullOrWhiteSpace(packageTypeId)
           && (packageTypeId.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns true if a Unix file or directory owned by <paramref name="ownerUid"/> may be trusted
    /// for loading an OEM signing key. When <paramref name="requireRoot"/> is true (system package
    /// formats or a privileged helper), only root (UID 0) is trusted; otherwise root or the current
    /// user (<paramref name="currentUid"/>) is accepted.
    /// </summary>
    /// <param name="ownerUid">The numeric owner UID of the path</param>
    /// <param name="currentUid">The numeric UID of the current process</param>
    /// <param name="requireRoot">True if only root ownership is acceptable</param>
    /// <returns>True if the owner is trusted</returns>
    internal static bool IsTrustedUnixOwner(int ownerUid, int currentUid, bool requireRoot)
    {
        if (ownerUid < 0)
            return false;

        if (ownerUid == 0)
            return true;

        if (requireRoot)
            return false;

        return currentUid >= 0 && ownerUid == currentUid;
    }

    /// <summary>
    /// Reads the numeric owner UID of <paramref name="path"/> on Unix without following symlinks,
    /// using the system <c>stat</c> utility from fixed system paths. Returns null on Windows or on failure.
    /// </summary>
    /// <param name="log">The helper log</param>
    /// <param name="path">The fully qualified path to inspect</param>
    /// <returns>The owner UID, or null if it could not be determined</returns>
    internal static int? GetUnixFileOwnerId(HelperLog log, string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;

        var stat = File.Exists("/usr/bin/stat")
            ? "/usr/bin/stat"
            : (!OperatingSystem.IsMacOS() && File.Exists("/bin/stat") ? "/bin/stat" : null);

        if (stat == null)
            return null;

        var target = Path.TrimEndingDirectorySeparator(path);
        var formatFlag = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? "-f" : "-c";
        var result = Shell.Run(log, stat, [formatFlag, "%u", target], null, TimeSpan.FromSeconds(5));
        if (!result.Success)
            return null;

        return int.TryParse(result.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            ? uid
            : null;
    }

    /// <summary>
    /// Validates <paramref name="installDir"/> and resolves the OEM signing key path when present and safe to trust.
    /// Rejects relative paths, symlinks/reparse points (even with trailing separators), and on Unix rejects
    /// world-writable paths, group-writable paths for system packages or privileged runs, and untrusted owners
    /// (requiring root for system packages or privileged runs, and root or the current user otherwise).
    /// </summary>
    /// <param name="log">The helper log</param>
    /// <param name="installDir">The installation directory from the job</param>
    /// <param name="packageTypeId">Optional package type identifier of the job being verified</param>
    /// <param name="oemPath">The validated path to <see cref="OemKeyFilename"/> on success</param>
    /// <returns>True if a validated OEM key file exists and should be loaded</returns>
    internal static bool TryGetValidatedOemKeyPath(HelperLog log, string installDir, string? packageTypeId, out string oemPath)
    {
        oemPath = "";
        if (string.IsNullOrWhiteSpace(installDir))
            return false;

        if (!Path.IsPathFullyQualified(installDir))
        {
            log.Write($"Ignoring OEM key in non-rooted install folder: {installDir}");
            return false;
        }

        // Trim any trailing directory separator so File.GetAttributes does not dereference a symlink/junction installDir
        var fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        var oem = Path.Combine(fullInstallDir, OemKeyFilename);
        if (!File.Exists(oem))
            return false;

        try
        {
            if ((File.GetAttributes(fullInstallDir) & FileAttributes.ReparsePoint) != 0
                || (File.GetAttributes(oem) & FileAttributes.ReparsePoint) != 0)
            {
                log.Write($"Ignoring OEM key because install folder or key file is a symbolic link/reparse point: {oem}");
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                var requireRoot = IsSystemPackageType(packageTypeId) || ProcessInfo.IsPrivileged();
                var unsafeWrite = requireRoot
                    ? UnixFileMode.GroupWrite | UnixFileMode.OtherWrite
                    : UnixFileMode.OtherWrite;

                if ((File.GetUnixFileMode(fullInstallDir) & unsafeWrite) != 0
                    || (File.GetUnixFileMode(oem) & unsafeWrite) != 0)
                {
                    log.Write($"Ignoring OEM key with insecure write permissions: {oem}");
                    return false;
                }

                var currentUid = ProcessInfo.UnixUserId();
                var dirOwner = GetUnixFileOwnerId(log, fullInstallDir);
                var oemOwner = GetUnixFileOwnerId(log, oem);
                if (dirOwner == null || oemOwner == null
                    || !IsTrustedUnixOwner(dirOwner.Value, currentUid, requireRoot)
                    || !IsTrustedUnixOwner(oemOwner.Value, currentUid, requireRoot))
                {
                    log.Write($"Ignoring OEM key with untrusted owner (dir uid={dirOwner?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, key uid={oemOwner?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}): {oem}");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            log.Write($"Ignoring OEM key due to validation error ({oem}): {ex.Message}");
            return false;
        }

        oemPath = oem;
        return true;
    }

    /// <summary>
    /// Parses keys from text, one RSAKeyValue XML string per line; the whole text is also tried as one key
    /// </summary>
    /// <param name="text">The text</param>
    /// <returns>The keys found</returns>
    public static IReadOnlyList<RsaPublicKey> Parse(string? text)
    {
        var keys = new List<RsaPublicKey>();
        if (string.IsNullOrWhiteSpace(text))
            return keys;

        var candidates = new List<string> { text.Trim() };
        candidates.AddRange(text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        foreach (var c in candidates)
        {
            var key = RsaPublicKey.ParseXml(c);
            if (key != null && !keys.Exists(k => k.Matches(key)))
                keys.Add(key);
        }

        return keys;
    }

    private static string? ReadEmbedded()
    {
        try
        {
            using var rs = typeof(TrustedKeys).Assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (rs == null)
                return null;
            using var rd = new StreamReader(rs);
            return rd.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
