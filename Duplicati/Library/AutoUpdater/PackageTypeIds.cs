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

namespace Duplicati.Library.AutoUpdater;

/// <summary>
/// Helpers for package type ids, such as <c>macos-arm64-gui.dmg</c>
/// </summary>
/// <remarks>
/// macOS packages were originally identified with the .NET runtime identifier prefix <c>osx</c>.
/// Packages now use the <c>macos</c> prefix, but installations and update manifests with the
/// legacy prefix are still accepted. The <c>osx</c> runtime identifier itself is unaffected.
/// </remarks>
public static class PackageTypeIds
{
    /// <summary>
    /// The current prefix for macOS package type ids
    /// </summary>
    private const string MacOSPrefix = "macos-";

    /// <summary>
    /// The legacy prefix for macOS package type ids
    /// </summary>
    private const string LegacyMacOSPrefix = "osx-";

    /// <summary>
    /// Converts a package type id with the legacy macOS prefix to the current prefix
    /// </summary>
    /// <param name="packageTypeId">The package type id</param>
    /// <returns>The package type id with the current prefix; other ids are returned unchanged</returns>
    public static string Normalize(string packageTypeId)
        => packageTypeId.StartsWith(LegacyMacOSPrefix, StringComparison.OrdinalIgnoreCase)
            ? MacOSPrefix + packageTypeId[LegacyMacOSPrefix.Length..]
            : packageTypeId;

    /// <summary>
    /// Checks if two package type ids refer to the same package type, treating the legacy and current macOS prefix as equal
    /// </summary>
    /// <param name="a">The first package type id</param>
    /// <param name="b">The second package type id</param>
    /// <returns><c>true</c> if the ids match; <c>false</c> otherwise</returns>
    public static bool AreEquivalent(string? a, string? b)
    {
        if (a == null || b == null)
            return a == b;

        return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    }
}
