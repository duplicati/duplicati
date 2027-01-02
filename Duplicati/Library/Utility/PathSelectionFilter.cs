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

using System.Collections.Generic;
using System.Linq;

namespace Duplicati.Library.Utility
{
    /// <summary>
    /// A selection of paths with a filter applied inside it, the way the sources and filters of a
    /// backup work: an entry is selected if it matches one of the paths, and the filter does not
    /// leave it out. The filter never adds an entry that is outside the paths.
    /// </summary>
    public class PathSelectionFilter : IFilter
    {
        /// <summary>
        /// The paths that are selected
        /// </summary>
        public readonly IFilter Paths;

        /// <summary>
        /// The filter that is applied to the entries matching the paths
        /// </summary>
        public readonly IFilter Filter;

        /// <summary>
        /// Creates a new selection
        /// </summary>
        /// <param name="paths">The paths that are selected</param>
        /// <param name="filter">The filter that is applied to the entries matching the paths</param>
        private PathSelectionFilter(IFilter paths, IFilter filter)
        {
            Paths = paths;
            Filter = filter;
        }

        /// <summary>
        /// Creates the filter for a selection of paths with a filter applied inside it
        /// </summary>
        /// <param name="paths">The paths to select; none selects everything</param>
        /// <param name="filter">The filter to apply to the selected entries, if any</param>
        /// <returns>The filter for the selection</returns>
        public static IFilter Create(IEnumerable<string>? paths, IFilter? filter)
        {
            var selection = new FilterExpression(paths?.SelectMany(ExpandFolderPath), true);
            if (filter == null || filter.Empty)
                return selection;
            if (selection.Empty)
                return filter;

            return new PathSelectionFilter(selection, filter);
        }

        /// <summary>
        /// Makes a folder path cover its contents as well as the folder itself. Entries are
        /// evaluated one by one, so a path that ends with a separator would otherwise select
        /// only the folder entry and restore or purge none of the files inside it.
        /// </summary>
        /// <param name="path">The path that is selected</param>
        /// <returns>The path, and the expression covering its contents for a folder path</returns>
        private static IEnumerable<string> ExpandFolderPath(string path)
        {
            yield return path;

            if (string.IsNullOrEmpty(path) || !(path.EndsWith('/') || path.EndsWith('\\')))
                yield break;

            // A regular expression or a filter group is left as it is, as its meaning is
            // already exactly what was written
            if (path.StartsWith('[') || path.StartsWith('{'))
                yield break;

            yield return path.StartsWith('@')
                ? $"[{Utility.ConvertLiteralToRegExp(path[1..])}.*]"
                : path + "*";
        }

        /// <inheritdoc />
        public bool Empty => false;

        /// <summary>
        /// Evaluates the entry. The selection decides for every entry, so this always returns <c>true</c>
        /// </summary>
        /// <param name="entry">The entry to match</param>
        /// <param name="result">A value indicating if the entry is selected</param>
        /// <param name="match">The filter that decided, or <c>null</c> if no expression matched</param>
        /// <returns><c>true</c></returns>
        public bool Matches(string entry, out bool result, out IFilter? match)
        {
            result = FilterExpression.Matches(Paths, entry, out match)
                && FilterExpression.Matches(Filter, entry, out match);
            return true;
        }

        /// <inheritdoc />
        public string GetFilterHash()
            => Utility.ByteArrayAsHexString(MD5HashHelper.GetHash([Paths.GetFilterHash(), Filter.GetFilterHash()]));

        /// <inheritdoc />
        public override string ToString()
            => $"({Paths}) && ({Filter})";
    }
}
