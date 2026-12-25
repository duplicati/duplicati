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

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database.Local;

namespace Duplicati.Library.Main.Operation
{
    /// <summary>
    /// Lists the source paths the backup of a version failed on, as recorded with the version
    /// </summary>
    internal static class ListFailedPathsHandler
    {
        /// <summary>
        /// Lists the failed paths of the version selected with --version, or of the newest version
        /// </summary>
        /// <param name="options">The options to use</param>
        /// <param name="result">The result class</param>
        /// <returns>A task representing the asynchronous operation</returns>
        public static async Task RunAsync(Options options, ListFailedPathsResults result)
        {
            var token = result.TaskControl.ProgressToken;

            if (options.Version != null && options.Version.Length > 1)
                throw new UserInformationException("You can only list the failed paths of one version at a time", "MoreThanOneVersionForFailedPaths");

            if (string.IsNullOrWhiteSpace(options.Dbpath) || !File.Exists(options.Dbpath))
                throw new UserInformationException("The local database does not exist, the failed paths can only be listed from a local database (recreate it with the repair command)", "LocalDatabaseMissing");

            var version = options.Version?.FirstOrDefault() ?? 0;

            await using var db = await LocalListDatabase.CreateAsync(options.Dbpath, null, token)
                .ConfigureAwait(false);

            var filesets = await db
                .FilesetTimesAsync(token)
                .ToArrayAsync(cancellationToken: token)
                .ConfigureAwait(false);

            if (version < 0 || version >= filesets.Length)
                throw new UserInformationException($"No such version: {version}", "VersionNotFoundForFailedPaths");

            var fileset = filesets[version];
            result.BackupVersion = version;
            result.Time = fileset.Value;
            var paths = await db
                .GetFilesetFailedPathsAsync(fileset.Key, token)
                .Select(x => (IListFailedPathsResultPath)new ListFailedPathsResultPath(x.Path, x.Reason, x.InFileset))
                .ToListAsync(token)
                .ConfigureAwait(false);
            result.Paths = paths;

            // The counts are recorded whenever the paths are, but there are versions with only the counts
            var counts = await db.GetFilesetPathCountsAsync(fileset.Key, token).ConfigureAwait(false);
            result.Recorded = counts != null && (paths.Count > 0 || counts.Value.Skipped + counts.Value.Incomplete == 0);
        }
    }
}
