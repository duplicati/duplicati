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
using Duplicati.Library.Common.IO;
using Duplicati.Library.Utility;

namespace Duplicati.Server
{
    /// <summary>
    /// Tells whether the folder a backup writes to can be reached now, so a backup can run when the
    /// drive that holds it is connected (#6304). The folder is found as the file destination finds it:
    /// the path of the destination, or one of <c>--alternate-target-paths</c> (where <c>*:</c> stands
    /// for every drive letter on Windows), holding the file named by <c>--alternate-destination-marker</c>
    /// if there is one. The marker tells the right drive apart when drive letters change.
    /// </summary>
    public static class DestinationAvailability
    {
        /// <summary>
        /// The option of the file destination that lists other paths to look in
        /// </summary>
        private const string ALTERNATE_PATHS_OPTION = "alternate-target-paths";

        /// <summary>
        /// The option of the file destination that names a file the folder must hold
        /// </summary>
        private const string MARKER_OPTION = "alternate-destination-marker";

        /// <summary>
        /// Tells whether a destination is a local folder, which is the only kind this can tell about
        /// </summary>
        /// <param name="targetUrl">The destination of the backup</param>
        /// <returns>True if the destination is a local folder</returns>
        public static bool IsLocalFolder(string? targetUrl)
        {
            if (string.IsNullOrWhiteSpace(targetUrl))
                return false;

            try
            {
                return string.Equals(new RelaxedUri(targetUrl).Scheme, "file", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Tells whether the folder of a local destination can be reached now
        /// </summary>
        /// <param name="targetUrl">The destination of the backup</param>
        /// <param name="options">The options of the backup</param>
        /// <param name="drives">The roots of the drives, used for <c>*:</c> on Windows; null to read them from the system</param>
        /// <returns>True if the folder exists, and holds the marker file if there is one</returns>
        public static bool IsAvailable(string targetUrl, IReadOnlyDictionary<string, string?> options, IEnumerable<string>? drives = null)
        {
            if (!IsLocalFolder(targetUrl))
                return false;

            var systemIO = SystemIO.IO_OS;
            var path = new RelaxedUri(targetUrl).HostAndPath;
            if (!Path.IsPathRooted(path))
                path = systemIO.PathGetFullPath(path);

            var paths = new List<string> { path };
            var altPaths = options.GetValueOrDefault(ALTERNATE_PATHS_OPTION);
            if (!string.IsNullOrWhiteSpace(altPaths))
                paths.AddRange(altPaths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

            // On Windows, "*:" stands for every drive letter, as for the file destination. Elsewhere the
            // path separator is ":", so the option is split there and "*:" has no meaning.
            if (OperatingSystem.IsWindows())
            {
                var driveRoots = (drives ?? DriveInfo.GetDrives().Select(x => x.Name)).ToArray();
                paths = paths
                    .SelectMany(p => p.StartsWith("*:", StringComparison.Ordinal)
                        ? driveRoots.Select(d => d[0] + p[1..])
                        : [p])
                    .ToList();
            }

            var marker = options.GetValueOrDefault(MARKER_OPTION);
            foreach (var p in paths)
            {
                try
                {
                    if (systemIO.DirectoryExists(new PathString(p)) && (string.IsNullOrWhiteSpace(marker) || systemIO.FileExists(new PathString(systemIO.PathCombine(p, marker)))))
                        return true;
                }
                catch
                {
                    // A drive that is not ready, or a path that cannot be read, is not available
                }
            }

            return false;
        }
    }
}
