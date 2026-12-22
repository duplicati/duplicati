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
using System.Linq;

namespace Duplicati.Library.Snapshots;

/// <summary>
/// Finds the snapshot that holds a path
/// </summary>
internal static class SnapshotLookup
{
    /// <summary>
    /// Finds the snapshot that holds a path. The longest path that has a snapshot and contains the path is used.
    /// </summary>
    /// <typeparam name="T">The snapshot type</typeparam>
    /// <param name="entries">The paths that a snapshot was made for, and their snapshots</param>
    /// <param name="localPath">The path to find the snapshot for</param>
    /// <returns>The snapshot, or <c>null</c> if no snapshot holds the path</returns>
    public static T? FindByLocalPath<T>(IReadOnlyCollection<KeyValuePair<string, T>> entries, string localPath)
        where T : class
    {
        var match = entries
            .Where(x => localPath == x.Key || localPath.StartsWith(x.Key.EndsWith('/') ? x.Key : x.Key + "/", StringComparison.Ordinal))
            .OrderByDescending(x => x.Key.Length)
            .FirstOrDefault()
            .Value;
        if (match != null)
            return match;

        // The folder of a source file is read as well (see ParentFolderSourceEntry), and marker files are looked up in it.
        // Both are on the volume of the file.
        return FindBySourceFileIn(entries, localPath.EndsWith('/') ? localPath : localPath + "/")
            ?? FindBySourceFileIn(entries, localPath[..(localPath.LastIndexOf('/') + 1)]);
    }

    /// <summary>
    /// Finds the snapshot of a source file that is directly in a folder
    /// </summary>
    /// <typeparam name="T">The snapshot type</typeparam>
    /// <param name="entries">The paths that a snapshot was made for, and their snapshots</param>
    /// <param name="folder">The folder, with a trailing slash</param>
    /// <returns>The snapshot, or <c>null</c> if no source file is directly in the folder</returns>
    private static T? FindBySourceFileIn<T>(IReadOnlyCollection<KeyValuePair<string, T>> entries, string folder)
        where T : class
        => entries
            .FirstOrDefault(x => x.Key.StartsWith(folder, StringComparison.Ordinal) && !x.Key[folder.Length..].Contains('/'))
            .Value;
}
