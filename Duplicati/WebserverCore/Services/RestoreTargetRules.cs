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

using Duplicati.Server;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// The rules for where a caller with limited access can restore files to
/// </summary>
public static class RestoreTargetRules
{
    /// <summary>
    /// Requires that a restore target is one the caller can write to, and returns the path to restore to.
    /// The caller can always restore files to where they were backed up from, and
    /// to other folders only below the restore roots it was given.
    /// </summary>
    /// <remarks>
    /// The path returned has its links replaced by what they point to, so the restore
    /// writes to the folder that was checked. This confines the path the restore is given, and no more.
    /// A link that is created in that path after this check, and before the restore runs, is not seen.
    /// Links inside the folder are handled by the check the restore makes of each path it writes
    /// (<see cref="Library.Common.IO.Util.IsPathInsideTarget"/>).
    /// The restore roots are therefore not a boundary against someone who can create links below them.
    /// </remarks>
    /// <param name="restorePath">The folder to restore into, or <c>null</c> for the original location</param>
    /// <param name="restoreRoots">The folders the caller can restore into</param>
    /// <param name="caller">The name of what limits the caller, at the start of a sentence</param>
    /// <returns>The folder to restore into, or <c>null</c> for the original location</returns>
    /// <exception cref="ForbiddenException">Thrown if the caller cannot restore to the path</exception>
    public static string? Resolve(string? restorePath, IReadOnlyCollection<string> restoreRoots, string caller)
    {
        if (string.IsNullOrWhiteSpace(restorePath))
            return restorePath;

        var expanded = SpecialFolders.ExpandEnvironmentVariables(restorePath);
        if (!Path.IsPathFullyQualified(expanded))
            throw new ForbiddenException("Give the restore path as a full path, or leave it out to restore to the original location.");

        string target;
        string[] roots;
        try
        {
            // Every folder of the path is examined
            target = Library.Common.IO.Util.ResolveAllLinks(expanded);
            roots = restoreRoots.Where(Path.IsPathFullyQualified).Select(Library.Common.IO.Util.ResolveAllLinks).ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ForbiddenException($"The restore path cannot be used: {ex.Message}");
        }

        // The restore expands environment variables in the path it is given, which must not change the checked path
        if (!string.Equals(SpecialFolders.ExpandEnvironmentVariables(target), target, StringComparison.Ordinal))
            throw new ForbiddenException("The restore path holds the name of an environment variable after its links are followed, which is not supported.");

        var comparable = Library.Common.IO.Util.AppendDirSeparator(target);
        if (!roots.Any(root => comparable.StartsWith(Library.Common.IO.Util.AppendDirSeparator(root), Library.Utility.Utility.ClientFilenameStringComparison)))
            throw new ForbiddenException(restoreRoots.Count == 0
                ? $"{caller} can only restore files to their original location. Leave the restore path out."
                : $"{caller} can only restore to the original location, or below: {string.Join(", ", restoreRoots)}");

        return target;
    }
}
