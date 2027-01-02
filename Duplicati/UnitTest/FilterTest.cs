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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using System.Threading.Tasks;

namespace Duplicati.UnitTest
{
    public class FilterTest : BasicSetupHelper
    {
        [Test]
        [Category("Filter")]
        public async Task TestEmptyFolderExcludeAsync()
        {
            var source = DATAFOLDER;
            // Top level folder with no contents
            Directory.CreateDirectory(Path.Combine(source, "empty-toplevel"));

            // Top level folder with contents in one leaf
            Directory.CreateDirectory(Path.Combine(source, "toplevel"));
            // Empty folder
            Directory.CreateDirectory(Path.Combine(source, "toplevel", "empty"));
            // Folder with an excluded file
            Directory.CreateDirectory(Path.Combine(source, "toplevel", "filteredempty"));
            // Folder with contents
            Directory.CreateDirectory(Path.Combine(source, "toplevel", "normal"));
            // Folder with excludefile
            Directory.CreateDirectory(Path.Combine(source, "toplevel", "excludefile"));

            // Write a file that we will use for exclude target
            File.WriteAllLines(Path.Combine(source, "toplevel", "excludefile", "exclude.me"), new string[] { });
            File.WriteAllLines(Path.Combine(source, "toplevel", "excludefile", "anyfile.txt"), new string[] { "data" });

            // Write a file that we will filter
            File.WriteAllLines(Path.Combine(source, "toplevel", "filteredempty", "myfile.txt"), new string[] { "data" });

            // Write a file that we will not filter
            File.WriteAllLines(Path.Combine(source, "toplevel", "normal", "standard.txt"), new string[] { "data" });

            // Get the default options
            var testopts = TestOptions;

            // Create a fileset with all data present
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var backupResults = await c.BackupAsync(new string[] { DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Check that we have 4 files and 7 folders
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { version = 0 }), null))
            {
                var r = await c.ListAsync("*");
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
                var folders = r.Files.Count(x => x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));
                var files = r.Files.Count(x => !x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));

                if (folders != 7)
                    throw new Exception($"Initial condition not satisfied, found {folders} folders, but expected 7");
                if (files != 4)
                    throw new Exception($"Initial condition not satisfied, found {files} files, but expected 4");
            }

            // Toggle the exclude file, and build a new fileset
            System.Threading.Thread.Sleep(2000);
            testopts["ignore-filenames"] = "exclude.me";
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var backupResults = await c.BackupAsync(new string[] { DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Check that we have 2 files and 6 folders after excluding the "excludefile" folder
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { version = 0 }), null))
            {
                var r = await c.ListAsync("*");
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
                var folders = r.Files.Count(x => x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));
                var files = r.Files.Count(x => !x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));

                if (folders != 6)
                    throw new Exception($"Initial condition not satisfied, found {folders} folders, but expected 6");
                if (files != 2)
                    throw new Exception($"Initial condition not satisfied, found {files} files, but expected 2");
            }

            // Toggle empty folder excludes, and run a new backup to remove them
            System.Threading.Thread.Sleep(2000);
            testopts["exclude-empty-folders"] = "true";
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var backupResults = await c.BackupAsync(new string[] { DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Check that the two empty folders are now removed
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { version = 0 }), null))
            {
                var r = await c.ListAsync("*");
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
                var folders = r.Files.Count(x => x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));
                var files = r.Files.Count(x => !x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));

                if (folders != 4)
                    throw new Exception($"Empty not satisfied, found {folders} folders, but expected 4");
                if (files != 2)
                    throw new Exception($"Empty not satisfied, found {files} files, but expected 2");
            }

            // Filter out one file and rerun the backup to exclude the folder
            System.Threading.Thread.Sleep(2000);
            var excludefilter = new Library.Utility.FilterExpression($"*{System.IO.Path.DirectorySeparatorChar}myfile.txt", false);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var backupResults = await c.BackupAsync(new string[] { DATAFOLDER }, excludefilter);
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Check that the empty folder is now removed
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { version = 0 }), null))
            {
                var r = await c.ListAsync("*");
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
                var folders = r.Files.Count(x => x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));
                var files = r.Files.Count(x => !x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));

                if (folders != 3)
                    throw new Exception($"Empty not satisfied, found {folders} folders, but expected 3");
                if (files != 1)
                    throw new Exception($"Empty not satisfied, found {files} files, but expected 1");
            }

            // Delete the one remaining file and check that we only have the top-level folder in the set
            System.Threading.Thread.Sleep(2000);
            File.Delete(Path.Combine(source, "toplevel", "normal", "standard.txt"));
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var backupResults = await c.BackupAsync(new string[] { DATAFOLDER }, excludefilter);
                Assert.AreEqual(0, backupResults.Errors.Count());
                // The source now contains no files, so the NoFilesInBackup warning is expected
                Assert.AreEqual(0, backupResults.Warnings.Count(x => !x.Contains("NoFilesInBackup")));
            }

            // Check we now have only one folder and no files
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { version = 0 }), null))
            {
                var r = await c.ListAsync("*");
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
                var folders = r.Files.Count(x => x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));
                var files = r.Files.Count(x => !x.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal));

                if (folders != 1)
                    throw new Exception($"Empty not satisfied, found {folders} folders, but expected 1");
                if (files != 0)
                    throw new Exception($"Empty not satisfied, found {files} files, but expected 0");
            }
        }

        [Test]
        [Category("Filter")]
        public static void WindowsDefaultExcludesDfsrPrivate()
        {
            if (!OperatingSystem.IsWindows())
                return;

            var expectedFilter = $"*{Util.DirectorySeparatorString}DfsrPrivate{Util.DirectorySeparatorString}";
            var systemFilters = FilterGroups.GetFilterStrings(FilterGroup.SystemFiles).ToList();
            Assert.IsTrue(systemFilters.Contains(expectedFilter, StringComparer.OrdinalIgnoreCase), $"Expected filter {expectedFilter} was not found.");

            IFilter defaultExcludes = new FilterExpression("{DefaultExcludes}");
            Assert.IsTrue(defaultExcludes.Matches(@"C:\Replicated\DfsrPrivate\", out _, out _));
            Assert.IsFalse(defaultExcludes.Matches(@"C:\Replicated\.DfsrPrivate\", out _, out _));
        }

        [Test]
        [Category("Filter")]
        // The rule for .tmp files is in the Windows list of the group only
        [Platform("Win")]
        public static void TemporaryFilesGroupExcludesTmpFilesByName()
        {
            // Programs such as Chrome write .tmp files without the Temporary attribute, so the
            // attribute based exclusion keeps them. The filter group excludes them by name (#1838).
            var folder = Path.Combine(Path.GetPathRoot(Path.GetTempPath()) ?? Util.DirectorySeparatorString, "Users", "me", "AppData", "Local", "Google", "Chrome", "User Data", "Default", "JumpListIcons");
            IFilter temporaryFiles = new FilterExpression("{TemporaryFiles}");

            Assert.IsTrue(temporaryFiles.Matches(Path.Combine(folder, "88BA.tmp"), out _, out _));
            Assert.IsFalse(temporaryFiles.Matches(Path.Combine(folder, "keep.txt"), out _, out _));
        }

        [Test]
        [Category("Filter")]
        public static void ControlDirectoryFilterUsesApplicationDataFolder()
        {
            var root = Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString();
            var dataFolder = Path.Combine(root, "OemDuplicati");
            var controlDirectory = Util.AppendDirSeparator(Path.Combine(dataFolder, "control_dir_v2"));
            var unrelatedControlDirectory = Util.AppendDirSeparator(Path.Combine(root, "OtherApplication", "control_dir_v2"));

            var cacheFilters = FilterGroups.GetFilterStrings(FilterGroup.CacheFiles, dataFolder).ToList();
            Assert.IsTrue(cacheFilters.Contains(controlDirectory, StringComparer.OrdinalIgnoreCase), $"Expected filter {controlDirectory} was not found.");

            IFilter defaultExcludes = new FilterExpression(FilterGroups.GetFilterStrings(FilterGroup.DefaultExcludes, dataFolder));
            Assert.IsTrue(defaultExcludes.Matches(controlDirectory, out _, out _));
            Assert.IsFalse(defaultExcludes.Matches(unrelatedControlDirectory, out _, out _));

            var fallbackFilter = $"*{Util.DirectorySeparatorString}Duplicati{Util.DirectorySeparatorString}control_dir_v2{Util.DirectorySeparatorString}";
            var fallbackFilters = FilterGroups.GetFilterStrings(FilterGroup.CacheFiles, null).ToList();
            Assert.IsTrue(fallbackFilters.Contains(fallbackFilter, StringComparer.OrdinalIgnoreCase), $"Expected fallback filter {fallbackFilter} was not found.");
        }

        [Test]
        [Category("Filter")]
        public static void ControlDirectoryFilterUsesResolvedDataFolder()
        {
            var dataFolder = DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly);
            var expectedFilter = Util.AppendDirSeparator(Path.Combine(dataFolder, "control_dir_v2"));
            var cacheFilters = FilterGroups.GetFilterStrings(FilterGroup.CacheFiles).ToList();

            Assert.IsTrue(cacheFilters.Contains(expectedFilter, StringComparer.OrdinalIgnoreCase), $"Expected filter {expectedFilter} was not found.");
        }

        [Test]
        [Category("Filter")]
        public static void WildcardPatterns()
        {
            // These examples were taken from https://www.c-sharpcorner.com/uploadfile/b81385/efficient-string-matching-algorithm-with-use-of-wildcard-characters/.
            Dictionary<string, string> shouldMatch = new Dictionary<string, string>
            {
                { @"*", "Something" },
                { @"S*eth??g", "Something" },
                { @"A *?string*", "A very long long long stringggggggg" },
                { @"Performance issue when using *,Window server ???? R? and java *.*.*_*", "Performance issue when using WebSphere MQ 7.1 ,Window server 2008 R2 and java 1.6.0_21" },
                { @"Performance* and java 1.6.0_21", "Performance issue when using WebSphere MQ 7.1 ,Window server 2008 R2 and java 1.6.0_21" }
            };

            Dictionary<string, string> shouldNotMatch = new Dictionary<string, string>
            {
                { @"Performance issue when using *,Window server ???? R? and java *.*.*_", "Performance issue when using WebSphere MQ 7.1 ,Window server 2008 R2 and java 1.6.0_21" }
            };

            foreach (KeyValuePair<string, string> entry in shouldMatch)
            {
                IFilter filter = new FilterExpression(entry.Key);
                Assert.IsTrue(filter.Matches(entry.Value, out _, out _));
            }

            foreach (KeyValuePair<string, string> entry in shouldNotMatch)
            {
                IFilter filter = new FilterExpression(entry.Key);
                Assert.IsFalse(filter.Matches(entry.Value, out _, out _));
            }
        }

        [Test]
        [Category("Filter")]
        public static void CombineRegexp()
        {
            FilterExpression f1 = new FilterExpression(@"[/(a|b)/]");
            FilterExpression f2 = new FilterExpression(@"[/a/c/]");
            FilterExpression f3 = new FilterExpression(@"/b/c/");
            FilterExpression f4 = new FilterExpression(@"[/b/c/d/]");
            // Combining non-null filters never gives null
            FilterExpression combined = FilterExpression.Combine(f1, FilterExpression.Combine(f2, FilterExpression.Combine(f3, f4)))!;

            List<string> shouldMatch = new List<string>()
            {
                "/a/",
                "/b/",
                "/a/c/",
                "/b/c/",
                "/b/c/d/"
            };
            List<string> shouldNotMatch = new List<string>()
            {
                "/b/d/",
                "/b/d/e",
                "/a/d/",
            };
            foreach (string s in shouldMatch)
            {
                Assert.IsTrue(combined.Matches(s, out _, out _));
            }
            foreach (string s in shouldNotMatch)
            {
                Assert.IsFalse(combined.Matches(s, out _, out _));
            }
        }

        [Test]
        [Category("Filter")]
        public static void SingleStringConstructorDoesNotSplitOnPathSeparator()
        {
            // Regression guard: the single-string constructor must treat the input as a single
            // filter entry and must NOT split it on System.IO.Path.PathSeparator. Previously the
            // constructor split the input, which broke Windows paths that contain a colon (the
            // platform's PathSeparator) or Unix paths that contain a semicolon.
            var sep = System.IO.Path.PathSeparator.ToString();

            // A path that contains the platform path separator should be matched as a single
            // literal entry, not as two separate entries.
            var literalWithSep = $"alpha{sep}beta";
            var filter = new FilterExpression(literalWithSep);

            Assert.IsFalse(filter.Empty, "Filter should not be empty");
            Assert.AreEqual(FilterType.Simple, filter.Type, "Filter should be a simple/literal entry");

            // The full string (including the separator) must match, proving it was not split.
            Assert.IsTrue(filter.Matches(literalWithSep, out _, out _));
            // Neither half should match on its own.
            Assert.IsFalse(filter.Matches("alpha", out _, out _));
            Assert.IsFalse(filter.Matches("beta", out _, out _));
        }

        [Test]
        [Category("Filter")]
        public static void SingleStringConstructorHandlesEmptyAndWhitespace()
        {
            Assert.IsTrue(new FilterExpression(string.Empty).Empty, "Empty string should produce an empty filter");
            Assert.IsTrue(new FilterExpression("   ").Empty, "Whitespace-only string should produce an empty filter");
            Assert.IsTrue(new FilterExpression("\t\n").Empty, "Tab/newline string should produce an empty filter");
        }

        [Test]
        [Category("Filter")]
        public static void MultiStringConstructorDoesNotSplitEntries()
        {
            var sep = System.IO.Path.PathSeparator.ToString();

            // When multiple entries are passed, each is treated as a distinct literal. Entries
            // containing the platform path separator must not be split further.
            var filter = new FilterExpression(new[] { $"foo{sep}bar", "baz" });

            Assert.IsFalse(filter.Empty);
            Assert.IsTrue(filter.Matches($"foo{sep}bar", out _, out _), "Composite entry should match as a whole");
            Assert.IsTrue(filter.Matches("baz", out _, out _));
            Assert.IsFalse(filter.Matches("foo", out _, out _), "Composite entry should not match its first half");
            Assert.IsFalse(filter.Matches("bar", out _, out _), "Composite entry should not match its second half");
        }

        [Test]
        [Category("Filter")]
        public static void ExpandFilterGroupsResolvesValidGroup()
        {
            // {DefaultExcludes} should expand into the underlying System/Cache/etc. filter strings.
            // Rather than asserting a specific platform-dependent path match, verify that the
            // expanded filter is non-empty and matches at least one of the strings produced by
            // FilterGroups.GetFilterStrings(FilterGroup.DefaultExcludes).
            var groupStrings = FilterGroups.GetFilterStrings(FilterGroup.DefaultExcludes).ToList();
            Assert.IsTrue(groupStrings.Count > 0, "DefaultExcludes group should produce filter strings");

            var defaultExcludes = new FilterExpression("{DefaultExcludes}");
            Assert.IsFalse(defaultExcludes.Empty, "DefaultExcludes group should expand to a non-empty filter");

            var anyMatched = groupStrings.Any(s => defaultExcludes.Matches(s, out _, out _));
            Assert.IsTrue(anyMatched, "Expanded filter should match at least one of the group's filter strings");
        }

        [Test]
        [Category("Filter")]
        public static void ExpandFilterGroupsDropsNoneResolvingGroup()
        {
            // DefaultIncludes resolves to FilterGroup.None, so the entry should be silently dropped
            // rather than producing an empty/throwing filter. Combined with another literal, the
            // literal must still match.
            var filter = new FilterExpression(new[] { "{DefaultIncludes}", "keepme" });
            Assert.IsFalse(filter.Empty, "Literal entry should survive even when a group entry is dropped");
            Assert.IsTrue(filter.Matches("keepme", out _, out _));
        }

        [Test]
        [Category("Filter")]
        public static void ExpandFilterGroupsThrowsOnUnknownGroup()
        {
            // An unknown group name is a user error; ParseFilterList throws ArgumentException,
            // which must propagate out of the constructor.
            Assert.Throws<ArgumentException>(() => new FilterExpression("{NoSuchGroup}"));
        }

        [Test]
        [Category("Filter")]
        public static void ExpandFilterGroupsDropsEmptyAndWhitespaceEntries()
        {
            var filter = new FilterExpression(new[] { "", "   ", "real" });
            Assert.IsFalse(filter.Empty);
            Assert.IsTrue(filter.Matches("real", out _, out _));
            Assert.IsFalse(filter.Matches("", out _, out _));
        }

        [Test]
        [Category("Filter")]
        public static void ExpandFilterGroupsReturnsEmptyWhenAllEntriesDropped()
        {
            // When every entry resolves to nothing (empty strings plus a None-resolving group),
            // the resulting filter should be Empty.
            var filter = new FilterExpression(new[] { "", "{DefaultIncludes}", "   " });
            Assert.IsTrue(filter.Empty, "Filter with only dropped entries should be empty");
        }

        [Test]
        [Category("Filter")]
        public static void FilterCollectorSkipsEmptyExpandedIncludeExclude()
        {
            // FilterCollector expands environment variables for --include/--exclude. If the
            // expanded value is empty or whitespace, no filter entry should be added, and the
            // resulting filter should be empty. Passing whitespace directly exercises the
            // IsNullOrWhiteSpace guard without depending on platform-specific env var syntax.
            var (_, filter) = FilterCollector.ExtractOptions(
                new List<string> { "--include=   " });
            Assert.IsTrue(filter.Empty, "Whitespace-only include should produce an empty filter");
        }

        [Test]
        [Category("Filter")]
        public static void FilterCollectorAcceptsNonWhitespaceInclude()
        {
            // A non-whitespace include value (with no env var references to expand) should
            // produce a usable literal filter.
            var (_, filter) = FilterCollector.ExtractOptions(
                new List<string> { "--include=target-file.txt" });
            Assert.IsFalse(filter.Empty);
            Assert.IsTrue(filter.Matches("target-file.txt", out var result, out _));
            Assert.IsTrue(result, "Include filter should report a positive match result");
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesDetectsWildcardExcludeAll()
        {
            // A "*" exclude with no includes is the canonical "exclude everything" misconfiguration
            var filter = new FilterExpression("*", false);
            Assert.IsTrue(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesDetectsRegexExcludeAll()
        {
            // A regex that matches everything, used as an exclude with no includes
            var filter = new FilterExpression("[.*]", false);
            Assert.IsTrue(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesNotTriggeredByIncludeAll()
        {
            // A "*" include is not an "exclude everything" filter
            var filter = new FilterExpression("*", true);
            Assert.IsFalse(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesNotTriggeredBySpecificExcludesOnly()
        {
            // Specific excludes without a catch-all are not "exclude everything"
            var filter = new FilterExpression("*.tmp", false);
            Assert.IsFalse(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesNotTriggeredByIncludesThenExcludeAll()
        {
            // Include rules BEFORE exclude-all is a valid default-deny pattern
            IFilter includeFilter = new FilterExpression("*.txt", true);
            IFilter excludeFilter = new FilterExpression("*", false);
            var filter = FilterExpression.Combine(includeFilter, excludeFilter);
            Assert.IsFalse(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesTriggeredByExcludeAllThenIncludes()
        {
            // Exclude-all BEFORE include rules is misconfigured — the exclude-all
            // swallows everything before includes can match
            IFilter excludeFilter = new FilterExpression("*", false);
            IFilter includeFilter = new FilterExpression("*.txt", true);
            var filter = FilterExpression.Combine(excludeFilter, includeFilter);
            Assert.IsTrue(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesNotTriggeredByEmptyFilter()
        {
            Assert.IsFalse(FilterExpression.IsExcludeAllBeforeIncludes(new FilterExpression()));
            Assert.IsFalse(FilterExpression.IsExcludeAllBeforeIncludes(null));
        }

        [Test]
        [Category("Filter")]
        public static void IsExcludeAllBeforeIncludesDetectsJoinedExcludeAll()
        {
            // Two specific excludes joined together, one of which is "*", with no includes
            var filter = FilterExpression.Combine(
                new FilterExpression("*.tmp", false),
                new FilterExpression("*", false));
            Assert.IsTrue(FilterExpression.IsExcludeAllBeforeIncludes(filter));
        }

        [Test]
        [Category("Filter")]
        public void TheMatchNamesOnlyTheFilterThatMatched()
        {
            // The log line "Excluding path due to filter" showed every filter of the run,
            // not the one that matched (#1910)
            var filter = new FilterExpression(new[] { "*.jpg", "*.mp4", "*/tmp/" }, false);

            Assert.IsTrue(filter.Matches("/x/a.mp4", out var result, out var match));
            Assert.IsFalse(result);
            // A matching filter always reports the entry that matched
            Assert.AreEqual("(*.mp4)", match!.ToString());

            // The filter that is named works like the entry it stands for
            Assert.IsTrue(match.Matches("/x/b.mp4", out var again, out var same));
            Assert.IsFalse(again);
            Assert.AreSame(match, same);
            Assert.IsFalse(match.Matches("/x/a.jpg", out _, out _));

            // The same entry is named the same way the next time
            Assert.IsTrue(filter.Matches("/y/c.mp4", out _, out var next));
            Assert.AreSame(match, next);

            Assert.IsTrue(filter.Matches("/x/tmp/", out _, out var folder));
            Assert.AreEqual("(*/tmp/)", folder!.ToString()); // Set, as the filter matched
        }

        [Test]
        [Category("Filter")]
        [TestCase("/data/**", "/data/")]
        [TestCase("/data/**", "/data/file.txt")]
        [TestCase("*/cache/**", "/home/cache/")]
        [TestCase("a***", "a")]
        public static void WildcardEndingInSeveralMultipleWildcardsMatchesEmptyRest(string filter, string path)
        {
            // Like a single trailing "*", a run of them also matches when nothing of the path is left
            Assert.IsTrue(new FilterExpression(filter, true, true).Matches(path, out var result, out _));
            Assert.IsTrue(result);
            Assert.IsTrue(new FilterExpression(filter, true, false).Matches(path.ToUpperInvariant(), out _, out _));
        }
    }
}
