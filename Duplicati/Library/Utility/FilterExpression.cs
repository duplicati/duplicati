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
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Duplicati.Library.Utility
{
    /// <summary>
    /// Describes the different complexities of file lists
    ///</summary>
    public enum FilterType : int
    {
        /// <summary>
        /// No filter expression
        /// </summary>
        Empty,
        /// <summary>
        /// A simple list of names
        /// </summary>
        Simple,
        /// <summary>
        /// A list of files described with wildcards
        /// </summary>
        Wildcard,
        /// <summary>
        /// A list of files described with regular expressions
        /// </summary>
        Regexp,
        /// <summary>
        /// A built in set of filters
        /// </summary>
        Group,
    }

    /// <summary>
    /// Represents a filter that can comprise multiple filter strings
    /// </summary>    
    public class FilterExpression : IFilter
    {
        /// <summary>
        /// Implementation of a filter entry
        /// </summary>
        private struct FilterEntry
        {
            /// <summary>
            /// The type of the filter
            /// </summary>
            public readonly FilterType Type;
            /// <summary>
            /// The filter string
            /// </summary>
            public readonly string? Filter;
            /// <summary>
            /// The regular expression version of the filter
            /// </summary>
            public readonly Regex? Regexp;
            /// <summary>
            /// The filter string with the casing it was written with,
            /// where <see cref="Filter"/> is upper-cased for a wildcard filter that ignores case
            /// </summary>
            private readonly string? Original;
            /// <summary>
            /// A value indicating if the filter tells paths apart by their casing
            /// </summary>
            public readonly bool CaseSensitive;

            /// <summary>
            /// The single wildcard character
            /// </summary>
            private const char SINGLE_WILDCARD = '?';
            /// <summary>
            /// The multiple wildcard character
            /// </summary>
            private const char MULTIPLE_WILDCARD = '*';

            /// <summary>
            /// Gets the regular expression flags
            /// </summary>
            /// <param name="caseSensitive">A value indicating if the expression tells paths apart by their casing</param>
            /// <returns>The regular expression flags</returns>
            private static RegexOptions GetRegexOptions(bool caseSensitive)
                => RegexOptions.Compiled |
                    RegexOptions.ExplicitCapture |
                    RegexOptions.CultureInvariant |
                    (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) |
                    RegexOptions.Singleline;

            // Since we might need to get the regex for a particular filter group multiple times
            // (e.g., when combining multiple FilterExpressions together, which discards the existing FilterEntries and recreates them from the Filter representations),
            // and since they don't change (and compiling them isn't a super cheap operation), we keep a cache of the ones we've built for re-use.
            private static readonly Dictionary<(FilterGroup Group, bool CaseSensitive), Regex> filterGroupRegexCache = new Dictionary<(FilterGroup Group, bool CaseSensitive), Regex>();

            /// <summary>
            /// Initializes a new instance of the <see cref="T:Duplicati.Library.Utility.FilterExpression.FilterEntry"/> struct.
            /// </summary>
            /// <param name="filter">The filter string to use.</param>
            /// <param name="caseSensitive">A value indicating if the filter tells paths apart by their casing</param>
            public FilterEntry(string? filter, bool caseSensitive)
            {
                this.CaseSensitive = caseSensitive;
                var regexOptions = GetRegexOptions(caseSensitive);

                if (string.IsNullOrEmpty(filter))
                {
                    this.Type = FilterType.Empty;
                    this.Filter = null;
                    this.Regexp = null;
                }
                else if (filter.StartsWith("[", StringComparison.Ordinal) && filter.EndsWith("]", StringComparison.Ordinal))
                {
                    this.Type = FilterType.Regexp;
                    this.Filter = filter.Substring(1, filter.Length - 2);
                    if (Filter.StartsWith("^") && Filter.EndsWith("$"))
                    {
                        this.Regexp = new Regex(this.Filter, regexOptions);
                    }
                    else
                    {
                        this.Regexp = new Regex("^(" + this.Filter + ")$", regexOptions);
                    }
                }
                else if (filter.StartsWith("{", StringComparison.Ordinal) && filter.EndsWith("}", StringComparison.Ordinal))
                {
                    this.Type = FilterType.Group;
                    this.Filter = filter.Substring(1, filter.Length - 2);
                    this.Regexp = GetFilterGroupRegex(this.Filter, caseSensitive);
                }
                else if (filter.StartsWith("@", StringComparison.Ordinal))
                {
                    // Take filter literally; i.e., don't treat wildcard
                    // characters as globbing characters
                    this.Type = FilterType.Simple;
                    this.Filter = filter.Substring(1);
                    this.Regexp = new Regex(Utility.ConvertLiteralToRegExp(this.Filter), regexOptions);
                }
                else
                {
                    this.Type = (filter.Contains(MULTIPLE_WILDCARD) || filter.Contains(SINGLE_WILDCARD)) ? FilterType.Wildcard : FilterType.Simple;
                    this.Filter = (!caseSensitive && this.Type == FilterType.Wildcard) ? filter.ToUpper(CultureInfo.InvariantCulture) : filter;
                    this.Regexp = new Regex(Utility.ConvertGlobbingToRegExp(filter), regexOptions);
                    this.Original = filter;
                    return;
                }

                this.Original = this.Filter;
            }

            /// <summary>
            /// Gets the regex that represents the given filter group
            /// </summary>
            /// <param name="filterGroupName">Filter group name</param>
            /// <param name="caseSensitive">A value indicating if the regex tells paths apart by their casing</param>
            /// <returns>Group regex</returns>
            private static Regex GetFilterGroupRegex(string filterGroupName, bool caseSensitive)
            {
                FilterGroup filterGroup = FilterGroups.ParseFilterList(filterGroupName, FilterGroup.None);
                if (FilterEntry.filterGroupRegexCache.TryGetValue((filterGroup, caseSensitive), out var result))
                {
                    return result;
                }
                else
                {
                    // Get the filter strings for this filter group, and convert them to their regex forms
                    List<string> regexStrings = FilterGroups.GetFilterStrings(filterGroup)
                    .Select(filterString =>
                    {
                        if (filterString.StartsWith("[", StringComparison.Ordinal) && filterString.EndsWith("]", StringComparison.Ordinal))
                        {
                            return filterString.Substring(1, filterString.Length - 2);
                        }
                        else if (filterString.StartsWith("@", StringComparison.Ordinal))
                        {
                            return Utility.ConvertLiteralToRegExp(filterString.Substring(1));
                        }
                        else
                        {
                            return Utility.ConvertGlobbingToRegExp(filterString);
                        }
                    })
                    .ToList();

                    string regexString;
                    if (regexStrings.Count == 1)
                    {
                        regexString = regexStrings.Single();
                    }
                    else
                    {
                        // If there are multiple regex strings, then they need to be merged by wrapping each in parenthesis and ORing them together
                        regexString = "(" + string.Join(")|(", regexStrings) + ")";
                    }

                    result = new Regex("^(" + regexString + ")$", GetRegexOptions(caseSensitive));

                    FilterEntry.filterGroupRegexCache[(filterGroup, caseSensitive)] = result;

                    return result;
                }
            }

            /// <summary>
            /// Tests whether specified string can be matched against provided pattern string. Pattern may contain single- and multiple-replacing
            /// wildcard characters.
            /// </summary>
            /// <param name="input">String which is matched against the pattern.</param>
            /// <param name="pattern">Pattern against which string is matched.</param>
            /// <returns>true if <paramref name="pattern"/> matches the string <paramref name="input"/>; otherwise false.</returns>
            /// <note>From: http://www.c-sharpcorner.com/uploadfile/b81385/efficient-string-matching-algorithm-with-use-of-wildcard-characters/</note>
            private static bool IsWildcardMatch(string input, string pattern)
            {
                Stack<int> inputPosStack = new Stack<int>(); // Stack containing input positions that should be tested for further matching
                Stack<int> patternPosStack = new Stack<int>(); // Stack containing pattern positions that should be tested for further matching

                bool[,] pointTested = new bool[input.Length + 1, pattern.Length + 1];       // Each true value indicates that input position vs. pattern position has been tested
                int inputPos = 0;   // Position in input matched up to the first multiple wildcard in pattern
                int patternPos = 0; // Position in pattern matched up to the first multiple wildcard in pattern
                // Match beginning of the string until first multiple wildcard in pattern
                while (inputPos < input.Length && patternPos < pattern.Length && pattern[patternPos] != MULTIPLE_WILDCARD && (input[inputPos] == pattern[patternPos] || pattern[patternPos] == SINGLE_WILDCARD))
                {
                    inputPos++;
                    patternPos++;
                }

                // Push this position to stack if it points to end of pattern or to a general wildcard
                if (patternPos == pattern.Length || pattern[patternPos] == MULTIPLE_WILDCARD)
                {
                    pointTested[inputPos, patternPos] = true;
                    inputPosStack.Push(inputPos);
                    patternPosStack.Push(patternPos);
                }
                bool matched = false;
                // Repeat matching until either string is matched against the pattern or no more parts remain on stack to test
                while (inputPosStack.Count > 0 && !matched)
                {
                    inputPos = inputPosStack.Pop(); // Pop input and pattern positions from stack
                    patternPos = patternPosStack.Pop(); // Matching will succeed if rest of the input string matches rest of the pattern

                    // Modified from original version to match zero or more characters
                    //if (inputPos == input.Length && patternPos == pattern.Length)

                    // The rest of the pattern may also be a run of multiple wildcards, as in "folder/**",
                    // and these match the empty rest of the input
                    if (inputPos == input.Length && pattern.AsSpan(patternPos).TrimStart(MULTIPLE_WILDCARD).IsEmpty)
                        matched = true;     // Reached end of both pattern and input string, hence matching is successful
                    else
                    {
                        // First character in next pattern block is guaranteed to be multiple wildcard
                        // So skip it and search for all matches in value string until next multiple wildcard character is reached in pattern
                        for (int curInputStart = inputPos; curInputStart < input.Length; curInputStart++)
                        {
                            int curInputPos = curInputStart;
                            int curPatternPos = patternPos + 1;
                            if (curPatternPos == pattern.Length)
                            {   // Pattern ends with multiple wildcard, hence rest of the input string is matched with that character
                                curInputPos = input.Length;
                            }
                            else
                            {
                                while (curInputPos < input.Length && curPatternPos < pattern.Length && pattern[curPatternPos] != MULTIPLE_WILDCARD &&
                                    (input[curInputPos] == pattern[curPatternPos] || pattern[curPatternPos] == SINGLE_WILDCARD))
                                {
                                    curInputPos++;
                                    curPatternPos++;
                                }
                            }
                            // If we have reached next multiple wildcard character in pattern without breaking the matching sequence, then we have another candidate for full match
                            // This candidate should be pushed to stack for further processing
                            // At the same time, pair (input position, pattern position) will be marked as tested, so that it will not be pushed to stack later again
                            if (((curPatternPos == pattern.Length && curInputPos == input.Length) || (curPatternPos < pattern.Length && pattern[curPatternPos] == MULTIPLE_WILDCARD))
                                && !pointTested[curInputPos, curPatternPos])
                            {
                                pointTested[curInputPos, curPatternPos] = true;
                                inputPosStack.Push(curInputPos);
                                patternPosStack.Push(curPatternPos);
                            }
                        }
                    }
                }
                return matched;
            }

            /// <summary>
            /// Gets a value indicating if the filter matches the path
            /// </summary>
            /// <param name="path">The path to match</param>
            public bool Matches(string path)
            {
                switch (this.Type)
                {
                    case FilterType.Simple:
                        return string.Equals(this.Filter, path, this.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                    case FilterType.Wildcard:
                        return IsWildcardMatch(!this.CaseSensitive ? path.ToUpper(CultureInfo.InvariantCulture) : path, this.Filter!);
                    case FilterType.Regexp:
                    case FilterType.Group:
                        var m = this.Regexp!.Match(path);
                        return m.Success && m.Length == path.Length;
                    default:
                        return false;
                }
            }

            public override string? ToString()
            {
                switch (this.Type)
                {
                    case FilterType.Regexp:
                        return "[" + this.Filter + "]";
                    case FilterType.Group:
                        return "{" + this.Filter + "}";
                    case FilterType.Simple:
                        return "@" + this.Filter;
                    default:
                        // The casing the filter was written with, so the string gives
                        // the same filter back, also when it is read as case-sensitive
                        return this.Original;
                }
            }
        }

        /// <summary>
        /// The case-sensitivity that applies to filters created in the current operation,
        /// or <c>null</c> to use the case-sensitivity of the client filesystem
        /// </summary>
        private static readonly AsyncLocal<bool?> s_scopedCaseSensitivity = new AsyncLocal<bool?>();

        /// <summary>
        /// Gets the case-sensitivity used for a filter that is created without stating one.
        /// This is the case-sensitivity of the client filesystem, unless the filter is created
        /// inside a scope started with <see cref="StartCaseSensitivityScope(bool)"/>.
        /// </summary>
        public static bool DefaultCaseSensitive => s_scopedCaseSensitivity.Value ?? Utility.IsFSCaseSensitive;

        /// <summary>
        /// Sets the case-sensitivity used for the filters created in the current operation,
        /// including the code it calls and awaits, until the returned instance is disposed.
        /// </summary>
        /// <param name="caseSensitive">A value indicating if filters tell paths apart by their casing</param>
        /// <returns>An instance that restores the previous setting when disposed</returns>
        public static IDisposable StartCaseSensitivityScope(bool caseSensitive)
        {
            var previous = s_scopedCaseSensitivity.Value;
            s_scopedCaseSensitivity.Value = caseSensitive;
            return new CaseSensitivityScope(previous);
        }

        /// <summary>
        /// Restores the case-sensitivity that applied before a scope was started
        /// </summary>
        /// <param name="previous">The setting to restore</param>
        private sealed class CaseSensitivityScope(bool? previous) : IDisposable
        {
            /// <inheritdoc />
            public void Dispose() => s_scopedCaseSensitivity.Value = previous;
        }

        /// <summary>
        /// Returns a filter that matches the same expressions with the given case-sensitivity
        /// </summary>
        /// <param name="filter">The filter to convert</param>
        /// <param name="caseSensitive">A value indicating if the filter tells paths apart by their casing</param>
        /// <returns>The filter with the given case-sensitivity; the same instance if nothing changes</returns>
        [return: NotNullIfNotNull("filter")]
        public static IFilter? WithCaseSensitivity(IFilter? filter, bool caseSensitive)
        {
            if (filter is FilterExpression expression)
            {
                if (expression.m_filters == null || expression.CaseSensitive == caseSensitive)
                    return expression;

                return new FilterExpression(expression.m_filters.Select(x => x.ToString()).WhereNotNull(), expression.Result, caseSensitive);
            }

            if (filter is JoinedFilterExpression joined)
            {
                var first = WithCaseSensitivity(joined.First, caseSensitive);
                var second = WithCaseSensitivity(joined.Second, caseSensitive);
                if (ReferenceEquals(first, joined.First) && ReferenceEquals(second, joined.Second))
                    return joined;

                return new JoinedFilterExpression(first, second);
            }

            return filter;
        }

        /// <summary>
        /// The internal list of expressions
        /// </summary>
        private readonly List<FilterEntry>? m_filters;

        /// <summary>
        /// Gets the type of the filter
        /// </summary>
        public readonly FilterType Type;

        /// <summary>
        /// Gets the result returned if an entry matches
        /// </summary>        
        public readonly bool Result;

        /// <summary>
        /// Gets a value indicating if the filter tells paths apart by their casing
        /// </summary>
        public readonly bool CaseSensitive;

        /// <summary>
        /// Gets a value indicating whether this <see cref="FilterExpression"/> is empty.
        /// </summary>
        /// <value><c>true</c> if empty; otherwise, <c>false</c>.</value>
        public bool Empty => Type == FilterType.Empty;

        /// <summary>
        /// Gets the simple list, if the type is simple, named or wildcard
        /// </summary>
        /// <returns>The simple list</returns>
        public string[] GetSimpleList()
        {
            if (this.Type == FilterType.Simple || this.Type == FilterType.Wildcard)
                return (from n in m_filters select n.Filter).ToArray();
            else
                throw new InvalidOperationException($"Cannot extract simple list when the type is: {this.Type}");
        }

        /// <summary>
        /// Gets a value indicating if the filter matches the path
        /// </summary>
        /// <param name="result">The match result</param>
        /// <param name="match">The filter that matched</param>
        public bool Matches(string path, out bool result, out IFilter? match)
        {
            result = false;
            if (this.Type == FilterType.Empty)
            {
                match = null;
                return false;
            }

            if (m_filters != null)
            {
                for (var i = 0; i < m_filters.Count; i++)
                {
                    if (m_filters[i].Matches(path))
                    {
                        match = GetEntryFilter(i);
                        result = this.Result;
                        return true;
                    }
                }
            }

            match = null;
            return false;
        }

        /// <summary>
        /// The filters made of one entry each, so a match can name the entry that matched;
        /// built when they are first needed
        /// </summary>
        private IFilter?[]? m_entryFilters;

        /// <summary>
        /// Gets a filter that holds only the entry at <paramref name="index"/>
        /// </summary>
        /// <param name="index">The index of the entry in <see cref="m_filters"/></param>
        /// <returns>The filter with the one entry</returns>
        private IFilter GetEntryFilter(int index)
        {
            if (m_filters!.Count == 1)
                return this;

            var filters = m_entryFilters ??= new IFilter?[m_filters.Count];
            return filters[index] ??= new FilterExpression(m_filters[index], this.Result, this.CaseSensitive);
        }

        /// <summary>
        /// Creates a filter from one entry of another filter, which keeps its compiled expression
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <param name="result">Return value of <see cref="Matches(string,out bool,out IFilter)"/> in case of match</param>
        /// <param name="caseSensitive">A value indicating if the filter tells paths apart by their casing</param>
        private FilterExpression(FilterEntry entry, bool result, bool caseSensitive)
        {
            this.Result = result;
            this.CaseSensitive = caseSensitive;
            m_filters = [entry];
            this.Type = entry.Type;
        }

        /// <inheritdoc />
        public string GetFilterHash()
        {
            // Empty entries are left out of a filter, and only they have no text
            var hash = MD5HashHelper.GetHash(m_filters?.Select(x => x.Filter!));
            return Utility.ByteArrayAsHexString(hash);
        }

        /// <summary>
        /// Creates a new <see cref="FilterExpression"/> instance, representing an empty filter.
        /// </summary>
        public FilterExpression()
            : this((IEnumerable<string>?)null, true)
        {
        }

        /// <summary>
        /// Creates a new <see cref="FilterExpression"/> instance from a single filter string.
        /// </summary>
        /// <param name="filter">The filter string that represents the filter</param>
        public FilterExpression(string filter, bool result = true)
            : this([filter], result)
        {
        }

        /// <summary>
        /// Creates a new <see cref="FilterExpression"/> instance from one or more filter strings.
        /// </summary>
        /// <param name="filter">The filter strings that represent the filter</param>
        /// <param name="result">Return value of <see cref="Matches(string,out bool,out IFilter)"/> in case of match</param>
        public FilterExpression(IEnumerable<string>? filter, bool result = true)
            : this(filter, result, DefaultCaseSensitive)
        {
        }

        /// <summary>
        /// Creates a new <see cref="FilterExpression"/> instance from a single filter string.
        /// </summary>
        /// <param name="filter">The filter string that represents the filter</param>
        /// <param name="result">Return value of <see cref="Matches(string,out bool,out IFilter)"/> in case of match</param>
        /// <param name="caseSensitive">A value indicating if the filter tells paths apart by their casing</param>
        public FilterExpression(string filter, bool result, bool caseSensitive)
            : this([filter], result, caseSensitive)
        {
        }

        /// <summary>
        /// Creates a new <see cref="FilterExpression"/> instance from one or more filter strings.
        /// </summary>
        /// <param name="filter">The filter strings that represent the filter</param>
        /// <param name="result">Return value of <see cref="Matches(string,out bool,out IFilter)"/> in case of match</param>
        /// <param name="caseSensitive">A value indicating if the filter tells paths apart by their casing</param>
        public FilterExpression(IEnumerable<string>? filter, bool result, bool caseSensitive)
        {
            this.Result = result;
            this.CaseSensitive = caseSensitive;

            filter = ExpandFilterGroups(filter);

            if (filter == null)
            {
                this.Type = FilterType.Empty;
                return;
            }

            m_filters = Compact(
                filter
                    .Select(x => new FilterEntry(x, caseSensitive))
                    .Where(x => x.Type != FilterType.Empty),
                caseSensitive
            );

            if (m_filters.Count == 0)
                this.Type = FilterType.Empty;
            else
                this.Type = m_filters.Max((a) => a.Type);
        }

        /// <summary>
        /// Expands any <c>{GroupName}</c> entries in <paramref name="filters"/> into the underlying
        /// filter strings provided by <see cref="FilterGroups.GetFilterStrings(FilterGroup)"/>.
        /// </summary>
        /// <param name="filters">The raw filter strings to inspect. May be <see langword="null"/>.</param>
        /// <returns>
        /// A new sequence with group references replaced by their constituent filter strings, or
        /// <see langword="null"/> when <paramref name="filters"/> is <see langword="null"/> or all
        /// entries are empty/whitespace and/or reference unknown groups.
        /// </returns>
        private static IEnumerable<string>? ExpandFilterGroups(IEnumerable<string>? filters)
        {
            if (filters == null)
                return null;

            var result = new List<string>();
            foreach (var f in filters)
            {
                if (string.IsNullOrWhiteSpace(f))
                    continue;

                if (f.StartsWith("{", StringComparison.Ordinal) && f.EndsWith("}", StringComparison.Ordinal))
                {
                    string groupName = f.Substring(1, f.Length - 2);
                    FilterGroup filterGroup = FilterGroups.ParseFilterList(groupName, FilterGroup.None);
                    if (filterGroup != FilterGroup.None)
                        result.AddRange(FilterGroups.GetFilterStrings(filterGroup));
                }
                else
                {
                    result.Add(f);
                }
            }
            return result.Count > 0 ? result : null;
        }

        private static List<FilterEntry> Compact(IEnumerable<FilterEntry> items, bool caseSensitive)
        {
            var r = new List<FilterEntry>();
            System.Text.StringBuilder combined = new System.Text.StringBuilder();
            bool first = false;
            foreach (var f in items)
            {
                if (combined.Length == 0)
                {
                    // Note that even though group filters may include regexes, we don't want to merge them together and compact them,
                    // since that would make their names much more difficult to interpret on the command line.
                    if (f.Type == FilterType.Simple || f.Type == FilterType.Wildcard || f.Type == FilterType.Group)
                        r.Add(f);
                    else if (f.Type != FilterType.Empty && f.Regexp != null)
                    {
                        combined.Append(f.Regexp.ToString());
                        first = true;
                    }
                }
                else
                {
                    if (f.Type == FilterType.Simple || f.Type == FilterType.Wildcard || f.Type == FilterType.Group)
                    {
                        r.Add(new FilterEntry("[" + combined.Append("]"), caseSensitive));
                        r.Add(f);
                        combined.Clear();
                    }
                    else if (f.Type != FilterType.Empty)
                    {
                        if (first)
                        {
                            combined.Insert(0, "(").Append(")");
                            first = false;
                        }

                        combined.Append("|(" + f.Regexp + ")");
                    }
                }
            }

            if (combined.Length > 0)
                r.Add(new FilterEntry("[" + combined.Append("]"), caseSensitive));

            return r;
        }

        /// <summary>
        /// A cache for computing the fallback strategy for a filter
        /// </summary>
        private static readonly Dictionary<IFilter, Tuple<bool, bool>> _matchFallbackLookup = new Dictionary<IFilter, Tuple<bool, bool>>();

        /// <summary>
        /// The lock object for protecting access to the lookup table
        /// </summary>
        private readonly static object _matchLock = new object();

        /// <summary>
        /// Utility function to match a filter with a default fall-through value
        /// </summary>
        /// <param name="filter">The filter to evaluate</param>
        /// <param name="path">The path to evaluate</param>
        public static bool Matches(IFilter? filter, string path)
        {
            return Matches(filter, path, out _);
        }

        /// <summary>
        /// Examines a list of filters and returns flags indicating if the list contains excludes and includes
        /// </summary>
        /// <param name="filter">The filter to examine</param>
        /// <param name="includes">True if the filter contains includes, false otherwise.</param>
        /// <param name="excludes">True if the filter contains excludes, false otherwise.</param>
        public static void AnalyzeFilters(IFilter? filter, out bool includes, out bool excludes)
        {
            includes = false;
            excludes = false;

            Tuple<bool, bool>? cacheLookup = null;

            // Check for cached results
            if (filter != null)
                lock (_matchLock)
                    if (_matchFallbackLookup.TryGetValue(filter, out cacheLookup))
                    {
                        includes = cacheLookup.Item1;
                        excludes = cacheLookup.Item2;
                    }

            // Figure out what components are in the filter
            if (cacheLookup == null)
            {
                var q = new Queue<IFilter?>();
                q.Enqueue(filter);

                while (q.Count > 0)
                {
                    var p = q.Dequeue();
                    if (p == null || p.Empty)
                        continue;
                    else if (p is FilterExpression expression)
                    {
                        if (expression.Result)
                            includes = true;
                        else
                            excludes = true;
                    }
                    else if (p is JoinedFilterExpression filterExpression)
                    {
                        q.Enqueue(filterExpression.First);
                        q.Enqueue(filterExpression.Second);
                    }
                }

                // Populate the cache
                lock (_matchLock)
                {
                    if (_matchFallbackLookup.Count > 10)
                        _matchFallbackLookup.Remove(_matchFallbackLookup.Keys.Skip(new Random().Next(0, _matchFallbackLookup.Count)).First());
                    if (filter != null)
                        _matchFallbackLookup[filter] = new Tuple<bool, bool>(includes, excludes);
                }
            }
        }

        /// <summary>
        /// Checks if the filter has an "exclude everything" rule (e.g. <c>*</c>) that
        /// appears before any include rules in the evaluation order, which would cause
        /// all files to be excluded regardless of later includes. This is typically a
        /// misconfiguration.
        /// </summary>
        /// <param name="filter">The filter to examine</param>
        /// <returns>
        /// <c>true</c> if an exclude-all rule is encountered before any include rule
        /// in the filter's evaluation order; <c>false</c> otherwise.
        /// </returns>
        public static bool IsExcludeAllBeforeIncludes(IFilter? filter)
        {
            return CheckExcludeAllBeforeIncludes(filter);
        }

        /// <summary>
        /// Recursively walks the filter tree in evaluation order (First before Second
        /// in <see cref="JoinedFilterExpression"/>). Returns <c>true</c> if an
        /// exclude-all expression is found before any include expression.
        /// </summary>
        private static bool CheckExcludeAllBeforeIncludes(IFilter? filter)
        {
            if (filter == null || filter.Empty)
                return false;

            if (filter is FilterExpression expression)
            {
                if (expression.Result)
                    return false; // Include expression — not misconfigured from here
                else
                    return IsExcludeAllExpression(expression); // Exclude expression — check if it matches everything
            }

            if (filter is JoinedFilterExpression joined)
            {
                // First is evaluated before Second (short-circuit OR).
                // If First is an exclude-all, it swallows everything before Second can match.
                if (CheckExcludeAllBeforeIncludes(joined.First))
                    return true;

                // If First contains includes, they are evaluated first and the
                // exclude-all in Second is a valid default-deny, not a misconfiguration.
                AnalyzeFilters(joined.First, out var firstHasIncludes, out _);
                if (firstHasIncludes)
                    return false;

                // First has no includes, so check Second
                return CheckExcludeAllBeforeIncludes(joined.Second);
            }

            return false;
        }

        /// <summary>
        /// Checks if a <see cref="FilterExpression"/> with <c>Result = false</c> (exclude)
        /// contains an entry that matches every path (e.g. <c>*</c>).
        /// </summary>
        private static bool IsExcludeAllExpression(FilterExpression expression)
        {
            if (expression.Type == FilterType.Empty || expression.m_filters == null)
                return false;

            foreach (var entry in expression.m_filters)
            {
                // A "*" wildcard matches every path
                if (entry.Type == FilterType.Wildcard && entry.Filter == "*")
                    return true;
                // A regex that matches everything also excludes all
                if (entry.Type == FilterType.Regexp && entry.Filter == "^(.*)$")
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Utility function to match a filter with a default fall-through value
        /// </summary>
        /// <param name="filter">The filter to evaluate</param>
        /// <param name="path">The path to evaluate</param>
        /// <param name="match">The filter that matched</param>
        public static bool Matches(IFilter? filter, string path, out IFilter? match)
        {
            if (filter == null || filter.Empty)
            {
                match = null;
                return true;
            }

            if (filter.Matches(path, out bool result, out match))
                return result;


            AnalyzeFilters(filter, out bool includes, out bool excludes);
            match = null;

            // We have only include filters, we exclude files by default
            if (includes && !excludes)
            {
                return false;
            }
            // Otherwise we include by default
            else
            {
                return true;
            }

        }

        /// <summary>
        /// Checks if an exclude rule of the filter decides for the path. Unlike <see cref="Matches(IFilter, string)"/>,
        /// this is <c>false</c> for a path that is left out only because nothing includes it.
        /// </summary>
        /// <param name="filter">The filter to evaluate</param>
        /// <param name="path">The path to evaluate</param>
        /// <returns><c>true</c> if an exclude rule leaves the path out</returns>
        public static bool IsExcludedByRule(IFilter? filter, string path)
        {
            if (filter == null || filter.Empty)
                return false;

            if (filter is PathSelectionFilter selection)
                return IsExcludedByRule(selection.Filter, path);

            // The first match decides, so the second filter is only used if the first has no answer
            if (filter is JoinedFilterExpression joined)
                return IsExcludedByRule(joined.First, path)
                    || (!joined.First.Matches(path, out _, out _) && IsExcludedByRule(joined.Second, path));

            return filter.Matches(path, out var result, out _) && !result;
        }

        /// <summary>
        /// Combine the specified filter expressions.
        /// </summary>
        /// <param name="first">First.</param>
        /// <param name="second">Second.</param>
        public static FilterExpression? Combine(FilterExpression? first, FilterExpression? second)
        {
            if (first?.m_filters == null || first.Empty)
                return second;
            if (second?.m_filters == null || second.Empty)
                return first;

            if (first.Result != second.Result)
                throw new ArgumentException("Both filters must have the same result property");
            return new FilterExpression(first.m_filters.Union(second.m_filters).Select(x => x.ToString()).WhereNotNull(), first.Result, first.CaseSensitive);
        }

        /// <summary>
        /// Combine the specified filter expressions.
        /// </summary>
        /// <param name="first">First.</param>
        /// <param name="second">Second.</param>
        public static IFilter? Combine(IFilter? first, IFilter? second)
        {
            if (second == null || second.Empty)
                return first;
            if (first == null || first.Empty)
                return second;

            if (first is FilterExpression expression && second is FilterExpression filterExpression && expression.Result == filterExpression.Result)
                return Combine(expression, filterExpression);

            return new JoinedFilterExpression(first, second);
        }

        /// <summary>
        /// Returns a <see cref="System.String"/> that represents the current <see cref="FilterExpression"/>.
        /// </summary>
        /// <returns>A <see cref="System.String"/> that represents the current <see cref="FilterExpression"/>.</returns>
        public override string ToString()
        {
            if (this.Empty)
                return "";

            return
                "(" +
                string.Join(") || (",
                    (from n in m_filters
                     select n.ToString())
                ) +
                ")";
        }

        /// <summary>
        /// Serializes the filter instance into a list of strings 
        /// that can be passed to the deserialize method
        /// </summary>
        [return: NotNullIfNotNull("m_filters")]
        public string[]? Serialize()
        {
            if (this.Empty || m_filters == null)
                return null;

            return m_filters.Select(n => $"{(this.Result ? "+" : "-")}{n.ToString()}").ToArray();
        }

        /// <summary>
        /// Serializes the filter instance into a list of strings 
        /// that can be passed to the deserialize method
        /// </summary>
        public static string[] Serialize(IFilter filter)
        {
            if (filter == null || filter.Empty)
                return new string[0];

            IEnumerable<string> res = new string[0];
            var work = new Stack<IFilter>();
            work.Push(filter);

            while (work.Count > 0)
            {
                var f = work.Pop();

                if (f is FilterExpression expression)
                    res = res.Union(expression.Serialize() ?? []);
                else if (f is JoinedFilterExpression filterExpression)
                {
                    work.Push(filterExpression.Second);
                    work.Push(filterExpression.First);
                }
                else
                    throw new Exception(string.Format("Cannot serialize filter instance of type: {0}", f.GetType()));

            }
            return res.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        }

        /// <summary>
        /// Gets a text that is the same for two filters only if they select the same entries:
        /// the rules in the order they are evaluated, each with whether it includes or excludes
        /// and whether it tells paths apart by their casing. <see cref="ToString"/> and
        /// <see cref="GetFilterHash"/> leave both out, so they cannot be used to detect that
        /// a filter has changed.
        /// </summary>
        /// <param name="filter">The filter to describe, if any</param>
        /// <returns>The text, which is empty for no filter and for an empty filter</returns>
        public static string GetSelectionIdentity(IFilter? filter)
        {
            if (filter == null || filter.Empty)
                return string.Empty;

            var res = new List<string>();
            var work = new Stack<IFilter>();
            work.Push(filter);

            while (work.Count > 0)
            {
                var f = work.Pop();

                if (f is FilterExpression expression)
                {
                    // The markers have a fixed width and come first, so they cannot be mistaken for the rule text
                    if (expression.m_filters != null)
                        res.AddRange(expression.m_filters.Select(n => $"{(expression.CaseSensitive ? "=" : "~")}{(expression.Result ? "+" : "-")}{n.ToString()}"));
                }
                else if (f is JoinedFilterExpression joined)
                {
                    work.Push(joined.Second);
                    work.Push(joined.First);
                }
                else
                    // Other filters have no rules to list, and this is the only description they give
                    res.Add($"#{f.GetType().FullName}:{f.GetFilterHash()}");
            }

            return string.Join("\n", res);
        }

        /// <summary>
        /// Builds a filter expression from a list of strings
        /// prefixed with either minus or plus
        /// </summary>
        /// <param name="filters">The filters to deserialize from.</param>
        public static IFilter? Deserialize(string[] filters)
        {
            if (filters == null || filters.Length == 0)
                return null;

            IFilter? res = null;
            foreach (var n in filters)
            {
                bool include;
                if (n.StartsWith("+", StringComparison.Ordinal))
                    include = true;
                else if (n.StartsWith("-", StringComparison.Ordinal))
                    include = false;
                else
                    continue;

                res = Combine(res, new FilterExpression(n.Substring(1), include));
            }

            return res;
        }

        /// <summary>
        /// Parses a log filter string, and returns the filter instance
        /// </summary>
        /// <returns>The log filter.</returns>
        /// <param name="value">The filter string to parse.</param>
        public static IFilter ParseLogFilter(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new FilterExpression();

            // A log filter matches log tags, not paths, so it is not changed by the
            // case-sensitivity that applies to the path filters of an operation
            return value
                .Split(new char[] { System.IO.Path.PathSeparator, ':', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => WithCaseSensitivity(StringToIFilter(x), Utility.IsFSCaseSensitive))
                .Cast<IFilter>()
                .Aggregate((a, b) => FilterExpression.Combine(a, b)!);
        }

        /// <summary>
        /// Helper method to support filters with either a + or - prefix
        /// </summary>
        /// <returns>The IFilter instance.</returns>
        /// <param name="msg">The filter string to parse.</param>
        public static IFilter StringToIFilter(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg))
                return new FilterExpression();
            if (msg[0] == '+')
                return new FilterExpression(msg.Substring(1), true);
            if (msg[0] == '-')
                return new FilterExpression(msg.Substring(1), false);
            return new FilterExpression(msg, true);
        }
    }
}

