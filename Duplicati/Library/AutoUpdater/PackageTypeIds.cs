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
/// Compatibility helpers for package type IDs.
/// </summary>
public static class PackageTypeIds
{
    /// <summary>
    /// Converts the legacy macOS package prefix to the current spelling.
    /// The <c>osx</c> spelling remains the .NET runtime identifier and must
    /// not be changed in build paths or publish commands.
    /// </summary>
    public static string Normalize(string packageTypeId)
    {
        const string legacyPrefix = "osx-";
        if (packageTypeId.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            return $"macos-{packageTypeId[legacyPrefix.Length..]}";

        return packageTypeId;
    }

    /// <summary>
    /// Compares package IDs while accepting the legacy macOS prefix.
    /// </summary>
    public static bool Equals(string left, string right)
        => string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
}
