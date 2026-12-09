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
    /// Returns true if <paramref name="packageTypeId"/> denotes a system-level package format
    /// (.deb, .rpm, .pkg, or .msi) whose install directory is expected to contain a matching package_type_id.txt marker.
    /// </summary>
    /// <param name="packageTypeId">The package type identifier</param>
    /// <returns>True for system package types</returns>
    internal static bool IsSystemPackageType(string? packageTypeId)
        => !string.IsNullOrWhiteSpace(packageTypeId)
           && (packageTypeId.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Validates <paramref name="installDir"/> and resolves the OEM signing key path when present and safe to trust.
    /// Rejects relative paths, symlinks/reparse points (even with trailing separators), world-writable paths on Unix
    /// (and group-writable paths for system packages or privileged runs), and missing/mismatched package_type_id.txt
    /// markers for system packages.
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

            var isSystemPackage = IsSystemPackageType(packageTypeId);
            if (!OperatingSystem.IsWindows())
            {
                var unsafeWrite = isSystemPackage || ProcessInfo.IsPrivileged()
                    ? UnixFileMode.GroupWrite | UnixFileMode.OtherWrite
                    : UnixFileMode.OtherWrite;

                if ((File.GetUnixFileMode(fullInstallDir) & unsafeWrite) != 0
                    || (File.GetUnixFileMode(oem) & unsafeWrite) != 0)
                {
                    log.Write($"Ignoring OEM key with insecure write permissions: {oem}");
                    return false;
                }
            }

            if (isSystemPackage)
            {
                var marker = Path.Combine(fullInstallDir, "package_type_id.txt");
                if (!File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                {
                    log.Write($"Ignoring OEM key for system package {packageTypeId}: install folder has no valid package_type_id.txt");
                    return false;
                }

                if (!OperatingSystem.IsWindows())
                {
                    const UnixFileMode unsafeMarkerWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
                    if ((File.GetUnixFileMode(marker) & unsafeMarkerWrite) != 0)
                    {
                        log.Write($"Ignoring OEM key for system package {packageTypeId}: package_type_id.txt has insecure write permissions");
                        return false;
                    }
                }

                var installedType = File.ReadAllText(marker).Trim();
                if (!string.Equals(installedType, packageTypeId, StringComparison.OrdinalIgnoreCase))
                {
                    log.Write($"Ignoring OEM key for system package {packageTypeId}: install folder marker is {installedType}");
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
