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
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// The rules of one exclusion file, written like a <c>.gitignore</c> file (#5934). The rules apply
    /// to the entries below the folder that holds the file, and the last rule that matches decides.
    /// </summary>
    internal sealed class ExclusionFileRules
    {
        /// <summary>
        /// One line of an exclusion file
        /// </summary>
        /// <param name="Pattern">The pattern, matched against the path relative to the folder of the file, or the name if not anchored</param>
        /// <param name="Negated">The rule includes what it matches again, as it started with <c>!</c></param>
        /// <param name="FoldersOnly">The rule only matches folders, as it ended with <c>/</c></param>
        /// <param name="Anchored">The rule is matched against the relative path, as it held a <c>/</c>, and not against the name at any depth</param>
        private sealed record Rule(Regex Pattern, bool Negated, bool FoldersOnly, bool Anchored);

        /// <summary>
        /// The rules with nothing in them
        /// </summary>
        public static readonly ExclusionFileRules Empty = new([]);

        /// <summary>
        /// The rules, in the order of the file
        /// </summary>
        private readonly Rule[] m_rules;

        private ExclusionFileRules(Rule[] rules)
            => m_rules = rules;

        /// <summary>
        /// True if the file has no rules
        /// </summary>
        public bool IsEmpty => m_rules.Length == 0;

        /// <summary>
        /// Reads the rules of an exclusion file. Blank lines and lines starting with <c>#</c> are skipped.
        /// A line starting with <c>!</c> includes again what an earlier rule excluded, a line ending with
        /// <c>/</c> only matches folders, and a line with a <c>/</c> at the start or in the middle is
        /// matched from the folder of the file, while other lines match the name at any depth.
        /// <c>*</c> and <c>?</c> do not match <c>/</c>, <c>**</c> matches any number of folders,
        /// <c>[...]</c> matches one of the characters, and <c>\</c> takes the next character as it is.
        /// </summary>
        /// <param name="text">The contents of the file</param>
        /// <param name="caseSensitive">True if the names are compared with case</param>
        /// <returns>The rules</returns>
        public static ExclusionFileRules Parse(string text, bool caseSensitive)
        {
            var rules = new List<Rule>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');

                // Trailing spaces are dropped, unless escaped
                var end = line.Length;
                while (end > 0 && line[end - 1] == ' ' && !(end > 1 && line[end - 2] == '\\'))
                    end--;
                line = line[..end];

                if (line.Length == 0 || line[0] == '#')
                    continue;

                var negated = line[0] == '!';
                if (negated)
                    line = line[1..];
                else if (line.StartsWith("\\!", StringComparison.Ordinal) || line.StartsWith("\\#", StringComparison.Ordinal))
                    line = line[1..];

                var foldersOnly = line.EndsWith('/');
                if (foldersOnly)
                    line = line.TrimEnd('/');

                var anchored = line.Contains('/');
                if (line.StartsWith('/'))
                    line = line[1..];

                if (line.Length == 0)
                    continue;

                var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                rules.Add(new Rule(new Regex("^" + GlobToRegex(line) + "$", options), negated, foldersOnly, anchored));
            }

            return rules.Count == 0 ? Empty : new ExclusionFileRules(rules.ToArray());
        }

        /// <summary>
        /// Turns a pattern of an exclusion file into a regular expression
        /// </summary>
        /// <param name="glob">The pattern, without a leading or trailing <c>/</c></param>
        /// <returns>The regular expression, without anchors</returns>
        private static string GlobToRegex(string glob)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < glob.Length; i++)
            {
                var c = glob[i];
                if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    var atStart = i == 0 || glob[i - 1] == '/';
                    var atEnd = i + 2 == glob.Length;
                    var followedBySlash = i + 2 < glob.Length && glob[i + 2] == '/';
                    if (atStart && followedBySlash)
                    {
                        // "**/" is any number of folders, also none
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else if (atStart && atEnd)
                    {
                        // "/**" at the end is everything inside
                        sb.Append(".*");
                        i += 1;
                    }
                    else
                    {
                        sb.Append("[^/]*");
                        i += 1;
                    }
                }
                else if (c == '*')
                    sb.Append("[^/]*");
                else if (c == '?')
                    sb.Append("[^/]");
                else if (c == '\\' && i + 1 < glob.Length)
                    sb.Append(Regex.Escape(glob[++i].ToString()));
                else if (c == '[' && glob.IndexOf(']', i + 1) is var close && close > i + 1)
                {
                    var set = glob.Substring(i + 1, close - i - 1);
                    if (set[0] == '!')
                        set = "^" + set[1..];
                    sb.Append('[').Append(set.Replace("\\", "\\\\").Replace("[", "\\[")).Append(']');
                    i = close;
                }
                else
                    sb.Append(Regex.Escape(c.ToString()));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Finds the last rule that matches an entry below the folder of the file
        /// </summary>
        /// <param name="relativePath">The path from the folder of the file, with <c>/</c> between the names and no trailing <c>/</c></param>
        /// <param name="isFolder">True if the entry is a folder</param>
        /// <returns><c>true</c> if it is excluded, <c>false</c> if it is included again, and <c>null</c> if no rule matches</returns>
        public bool? Match(string relativePath, bool isFolder)
        {
            var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
            for (var i = m_rules.Length - 1; i >= 0; i--)
            {
                var rule = m_rules[i];
                if (rule.FoldersOnly && !isFolder)
                    continue;
                if (rule.Pattern.IsMatch(rule.Anchored ? relativePath : name))
                    return !rule.Negated;
            }
            return null;
        }
    }

    /// <summary>
    /// Reads the exclusion files of the folders as the backup lists them, and tells whether an entry
    /// is excluded by them. A folder is always listed before what is inside it, also for a change
    /// list, where the folders above a changed entry are checked first, so the rules of every folder
    /// above an entry are known when the entry is checked.
    /// </summary>
    internal sealed class ExclusionFileTracker
    {
        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<ExclusionFileTracker>();

        /// <summary>
        /// The source the files are read from
        /// </summary>
        private readonly ISourceProvider m_provider;

        /// <summary>
        /// The name of the exclusion file
        /// </summary>
        private readonly string m_fileName;

        /// <summary>
        /// True if the names are compared with case
        /// </summary>
        private readonly bool m_caseSensitive;

        /// <summary>
        /// The rules of each folder that was listed, by its path with a trailing separator
        /// </summary>
        private readonly Dictionary<string, ExclusionFileRules> m_folders = new(Library.Utility.Utility.ClientFilenameStringComparer);

        /// <summary>
        /// Creates a tracker that reads the exclusion files with the given name
        /// </summary>
        /// <param name="provider">The source the files are read from</param>
        /// <param name="fileName">The name of the exclusion file</param>
        public ExclusionFileTracker(ISourceProvider provider, string fileName)
        {
            m_provider = provider;
            m_fileName = fileName;
            m_caseSensitive = Library.Utility.Utility.IsFSCaseSensitive;
        }

        /// <summary>
        /// Tells whether the exclusion files of the folders above an entry exclude it
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <returns>True if the entry is excluded</returns>
        public bool IsExcluded(ISourceProviderEntry entry)
        {
            var path = entry.Path.TrimEnd(Path.DirectorySeparatorChar);
            bool? excluded = null;

            // The innermost folder with a rule that matches decides, so the folders are
            // read from the entry outwards, and the first match is the answer
            var cut = path.LastIndexOf(Path.DirectorySeparatorChar);
            while (cut >= 0)
            {
                var folder = path[..(cut + 1)];
                if (!m_folders.TryGetValue(folder, out var rules))
                    break;

                if (!rules.IsEmpty)
                {
                    excluded = rules.Match(path[folder.Length..].Replace(Path.DirectorySeparatorChar, '/'), entry.IsFolder);
                    if (excluded.HasValue)
                        break;
                }

                cut = cut == 0 ? -1 : path.LastIndexOf(Path.DirectorySeparatorChar, cut - 1);
            }

            return excluded == true;
        }

        /// <summary>
        /// Reads the exclusion file of a folder that is included in the backup, if it has one
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <param name="cancellationToken">The cancellation token</param>
        public async Task LoadAsync(ISourceProviderEntry folder, CancellationToken cancellationToken)
        {
            var path = Library.Common.IO.Util.AppendDirSeparator(folder.Path);
            if (m_folders.ContainsKey(path))
                return;

            var rules = ExclusionFileRules.Empty;
            try
            {
                if (await folder.FileExists(m_fileName, cancellationToken).ConfigureAwait(false)
                    && await m_provider.GetEntryAsync(path + m_fileName, false, cancellationToken).ConfigureAwait(false) is { } file)
                {
                    using var stream = await file.OpenRead(cancellationToken).ConfigureAwait(false);
                    using var reader = new StreamReader(stream, Encoding.UTF8, true);
                    rules = ExclusionFileRules.Parse(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false), m_caseSensitive);
                    Logging.Log.WriteVerboseMessage(LOGTAG, "ReadExclusionFile", "Read the exclusion file in {0}", path);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "ExclusionFileReadError", ex, "Failed to read the exclusion file {0}{1}: {2}", path, m_fileName, ex.Message);
            }

            m_folders[path] = rules;
        }
    }
}
