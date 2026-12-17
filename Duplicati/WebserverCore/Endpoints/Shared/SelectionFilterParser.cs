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

using Duplicati.Library.Utility;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Endpoints.Shared;

/// <summary>
/// Parses the filters that are applied inside the selected paths of a restore or a purge
/// </summary>
internal static class SelectionFilterParser
{
    /// <summary>
    /// Parses the filters
    /// </summary>
    /// <param name="filters">The filters, each prefixed with plus or minus</param>
    /// <returns>The filter, or <c>null</c> if there are none</returns>
    internal static Library.Utility.IFilter? Parse(string[]? filters)
    {
        if (filters == null || filters.Length == 0)
            return null;

        // An entry that is ignored would restore or purge files that were meant to be left out
        var invalid = filters.FirstOrDefault(x => x == null || x.Length < 2 || (x[0] != '+' && x[0] != '-'));
        if (invalid != null || filters.Contains(null))
            throw new BadRequestException($"A filter must be an expression that starts with + or -: \"{invalid}\"");

        try
        {
            return FilterExpression.Deserialize(filters.Select(ExpandExcludedFolder).ToArray());
        }
        catch (ArgumentException ex)
        {
            throw new BadRequestException($"A filter is not valid: {ex.Message}");
        }
    }

    /// <summary>
    /// Makes an excluded folder cover its contents. A backup does not enter an excluded folder, but
    /// a restore or a purge evaluates every entry on its own, so the folder alone would leave out nothing else.
    /// </summary>
    /// <param name="filter">The filter, prefixed with plus or minus</param>
    /// <returns>The filter to use</returns>
    private static string ExpandExcludedFolder(string filter)
    {
        if (filter[0] != '-' || !(filter.EndsWith('/') || filter.EndsWith('\\')))
            return filter;

        return filter[1] == '@'
            ? $"-[{Library.Utility.Utility.ConvertLiteralToRegExp(filter[2..])}.*]"
            : filter + "*";
    }
}
