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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Utility;

namespace Duplicati.CommandLine
{
    public static class Commands
    {
        private class PeriodicOutput : IDisposable
        {
            public event Action<float, long, long, bool>? WriteOutput;

            private readonly System.Threading.ManualResetEvent m_readyEvent;
            private readonly System.Threading.ManualResetEvent m_finishEvent;
            private readonly ConsoleOutput m_output;
            private readonly TimeSpan m_updateFrequency;
            private Task? m_task;
            private readonly CancellationTokenSource m_cancellationTokenSource;

            public PeriodicOutput(ConsoleOutput messageSink, TimeSpan updateFrequency)
            {
                m_output = messageSink;
                m_readyEvent = new System.Threading.ManualResetEvent(false);
                m_finishEvent = new System.Threading.ManualResetEvent(false);
                m_updateFrequency = updateFrequency;
                m_cancellationTokenSource = new CancellationTokenSource();
                m_task = Task.Run(() => this.ThreadMain(m_cancellationTokenSource.Token), m_cancellationTokenSource.Token);
            }

            public void SetReady() { m_readyEvent.Set(); }
            public void SetFinished() { m_finishEvent.Set(); }

            public bool Join(TimeSpan wait)
            {
                if (m_task != null)
                    try
                    {
                        this.m_task.WaitAsync(wait).Await();
                    }
                    catch
                    {
                        return false;
                    }

                return true;
            }

            private void ThreadMain(CancellationToken cancellationToken)
            {
                m_readyEvent.WaitOne();
                if (m_finishEvent.WaitOne(TimeSpan.FromMilliseconds(10), true))
                    return;

                var last_count = -1L;
                var finished = false;

                while (!cancellationToken.IsCancellationRequested)
                {
                    // SetReady is called on a phase change, which comes from the operation progress
                    m_output.OperationProgress!.UpdateOverall(
                        out _,
                        out var progress,
                        out var filesprocessed,
                        out var filesizeprocessed,
                        out var filecount,
                        out var filesize,
                        out var counting);


                    var files = Math.Max(0, filecount - filesprocessed);
                    var size = Math.Max(0, filesize - filesizeprocessed);

                    if (finished)
                    {
                        files = 0;
                        size = 0;
                    }
                    else if (size > 0)
                        files = Math.Max(1, files);

                    if (last_count < 0 || files != last_count)
                        if (WriteOutput != null)
                            WriteOutput(progress, files, size, counting);

                    if (!counting)
                        last_count = files;

                    if (finished)
                        return;

                    finished = m_finishEvent.WaitOne(m_updateFrequency, true);
                }
            }

            public void Dispose()
            {
                if (m_task != null)
                {
                    try
                    {
                        m_finishEvent.Set();
                        m_readyEvent.Set();

                        if (m_task != null)
                        {
                            m_cancellationTokenSource.Cancel();
                            try
                            {
                                m_task.WaitAsync(TimeSpan.FromMilliseconds(500)).Await();
                            }
                            // The output is disposed while the command ends, also with an error, so
                            // it must not throw and hide that error. The task is cancelled if the
                            // thread pool had not started it yet, and the wait times out if it is
                            // still waiting for a thread; it then ends without writing anything.
                            catch (OperationCanceledException)
                            {
                            }
                            catch (TimeoutException)
                            {
                            }
                        }
                    }
                    finally
                    {
                        m_task = null;
                    }
                }
            }
        }

        public static int Examples(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            using (new Duplicati.Library.Main.LocaleChange(options))
                Duplicati.CommandLine.Help.PrintUsage(outwriter, "example", options);
            return 0;
        }

        public static int Help(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            using (new Duplicati.Library.Main.LocaleChange(options))
                Duplicati.CommandLine.Help.PrintUsage(outwriter, args.Count > 1 ? args[1] : "help", options);
            return 0;
        }

        public static int Affected(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            var fullresult = Duplicati.Library.Utility.Utility.ParseBoolOption(options, "full-result");
            var backend = args[0];
            args.RemoveAt(0);

            if (args.Count == 0)
            {
                outwriter.WriteLine("You must specify at least a remote filename");
                return 200;
            }

            // Support for not adding the --auth-username if possible
            string? dbpath;
            options.TryGetValue("dbpath", out dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backend, new Library.Main.Options(options), false, true, false);
                if (dbpath != null)
                    options["dbpath"] = dbpath;
            }

            // Don't ask for passphrase if we have a local db
            if (!string.IsNullOrEmpty(dbpath) && System.IO.File.Exists(dbpath) && !options.ContainsKey("no-encryption") && !Duplicati.Library.Utility.Utility.ParseBoolOption(options, "no-local-db"))
            {
                string? passphrase;
                options.TryGetValue("passphrase", out passphrase);
                if (string.IsNullOrEmpty(passphrase))
                    options["no-encryption"] = "true";
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(backend, options, console))
            {
                setup(i);
                i.ListAffectedAsync(args, res =>
                {
                    if (res.Filesets != null && res.Filesets.Any())
                    {
                        outwriter.WriteLine("The following filesets are affected:");
                        foreach (var e in res.Filesets)
                            outwriter.WriteLine("{0}\t: {1}", e.Version, e.Time);
                        outwriter.WriteLine();
                    }

                    if (res.Files != null)
                    {
                        var filecount = res.Files.Count();
                        if (filecount == 0)
                        {
                            outwriter.WriteLine("No files are affected");
                        }
                        else
                        {
                            var c = 0;
                            outwriter.WriteLine("A total of {0} file(s) are affected:", filecount);
                            foreach (var file in res.Files)
                            {
                                c++;
                                outwriter.WriteLine(file.Path);
                                if (c > 10 && filecount > 10 && !fullresult)
                                {
                                    outwriter.WriteLine("  ... and {0} more (use --{1} to see all filenames)", filecount - c, "full-result");
                                    break;
                                }
                            }

                        }

                        outwriter.WriteLine();
                    }

                    if (res.LogMessages != null)
                    {
                        var logcount = res.LogMessages.Count();
                        if (logcount == 0 || (logcount > 10 && !fullresult))
                            outwriter.WriteLine("Found {0} related log messages (use --{1} to see the data)", logcount, "full-result");
                        else
                        {
                            outwriter.WriteLine("The following related log messages were found:");
                            foreach (var log in res.LogMessages)
                                if (log.Message.Length > 100 && !fullresult)
                                    outwriter.WriteLine("{0}: {1}", log.Timestamp, log.Message.Substring(0, 96) + " ...");
                                else
                                    outwriter.WriteLine("{0}: {1}", log.Timestamp, log.Message);
                        }

                        outwriter.WriteLine();
                    }
                }).Await();



                return 0;
            }
        }

        /// <summary>
        /// Lists the remote volumes a restore of the selected files reads, so files kept in
        /// archive storage can be brought back before the restore is run
        /// </summary>
        public static int ListRestoreVolumes(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            var backend = args[0];
            args.RemoveAt(0);

            // The same selection as the restore command makes
            args = SuffixArgsWithAsterisk(PrefixArgsWithAsterisk(args)).ToList();

            options.TryGetValue("dbpath", out var dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backend, new Library.Main.Options(options), false, true, false);
                if (dbpath != null)
                    options["dbpath"] = dbpath;
            }

            // Only the local database is read, so there is nothing to decrypt
            if (!string.IsNullOrEmpty(dbpath) && System.IO.File.Exists(dbpath) && !options.ContainsKey("no-encryption"))
            {
                options.TryGetValue("passphrase", out var passphrase);
                if (string.IsNullOrEmpty(passphrase))
                    options["no-encryption"] = "true";
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(backend, options, console))
            {
                setup(i);
                var res = i.ListRestoreVolumesAsync(args.ToArray(), filter).Await();
                var volumes = res.Volumes.ToList();

                if (res.FileCount == 0)
                {
                    outwriter.WriteLine("No files match the selection");
                    return 0;
                }

                var knownSizes = volumes.Where(x => x.Size >= 0).Sum(x => x.Size);
                outwriter.WriteLine("Restoring {0} file(s) ({1}) reads {2} remote volume(s) ({3}):",
                    res.FileCount,
                    Library.Utility.Utility.FormatSizeString(res.FileSize),
                    volumes.Count,
                    Library.Utility.Utility.FormatSizeString(knownSizes));
                foreach (var volume in volumes)
                    outwriter.WriteLine(volume.Size < 0 ? volume.Name : $"{volume.Name}\t{Library.Utility.Utility.FormatSizeString(volume.Size)}");

                return 0;
            }
        }

        /// <summary>
        /// Asks the destination to bring back the remote volumes a restore of the selected files
        /// reads, when they are in archive storage
        /// </summary>
        public static int Unfreeze(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            var backend = args[0];
            args.RemoveAt(0);

            // The same selection as the restore command makes
            args = SuffixArgsWithAsterisk(PrefixArgsWithAsterisk(args)).ToList();

            options.TryGetValue("dbpath", out var dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backend, new Library.Main.Options(options), false, true, false);
                if (dbpath != null)
                    options["dbpath"] = dbpath;
            }

            // The remote volumes are not read, so there is nothing to decrypt
            if (!string.IsNullOrEmpty(dbpath) && System.IO.File.Exists(dbpath) && !options.ContainsKey("no-encryption"))
            {
                options.TryGetValue("passphrase", out var passphrase);
                if (string.IsNullOrEmpty(passphrase))
                    options["no-encryption"] = "true";
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(backend, options, console))
            {
                setup(i);
                var res = i.UnfreezeAsync(args.ToArray(), filter).Await();
                var volumes = res.Volumes.ToList();

                if (res.FileCount == 0)
                {
                    outwriter.WriteLine("No files match the selection");
                    return 0;
                }

                foreach (var volume in volumes)
                {
                    var state = volume.Requested
                        ? "asked to be brought back"
                        : volume.State switch
                        {
                            Library.Interface.ArchiveRestoreState.Available => "available",
                            Library.Interface.ArchiveRestoreState.RestoreInProgress => "being brought back",
                            _ => "archived"
                        };
                    outwriter.WriteLine("{0}\t{1}\t{2}", volume.Name, volume.Size < 0 ? "" : Library.Utility.Utility.FormatSizeString(volume.Size), state);
                }

                var available = volumes.Count(x => x.State == Library.Interface.ArchiveRestoreState.Available);
                outwriter.WriteLine();
                outwriter.WriteLine("{0} of {1} remote volume(s) can be read now, {2} were asked to be brought back.", available, volumes.Count, volumes.Count(x => x.Requested));
                if (available == volumes.Count)
                    outwriter.WriteLine("The restore can be run now.");
                else
                    outwriter.WriteLine("Run this command again to see the progress, and run the restore once all are available.");

                return available == volumes.Count ? 0 : 2;
            }
        }

        /// <summary>
        /// For bare file names with no wildcards, replace argument with
        /// the equivalent of prefixing with "*/" so we search all folders.
        /// </summary>
        public static IEnumerable<string> PrefixArgsWithAsterisk(IEnumerable<string> argList) => argList.Select(PrefixArgWithAsterisk);

        /// <summary>
        /// For bare file names with no wildcards, return argument with
        /// the equivalent of prefixing with "*/" so we search all folders.
        /// </summary>
        private static string PrefixArgWithAsterisk(string arg)
        {
            var containsSeparators = ContainsDirectorySeparators(arg);
            var containsWildcards = ContainsWildcards(arg);

            if (!containsSeparators && arg.StartsWith("@", StringComparison.Ordinal))
            {
                // Convert to Regexp filter and prefix with ".*/"
                return $"[.*{Library.Utility.Utility.ConvertLiteralToRegExp(Util.DirectorySeparatorString + arg.Substring(1))}]";
            }
            else if (!containsSeparators && !containsWildcards && !arg.StartsWith("[", StringComparison.Ordinal))
            {
                // Prefix files with "*/"
                return "*" + Util.DirectorySeparatorString + arg;
            }
            else
            {
                return arg;
            }
        }

        /// <summary>
        /// For folders, replace argument with the equivalent of suffixing
        /// with "*" so we restore contents in the folder.
        /// </summary>
        public static IEnumerable<string> SuffixArgsWithAsterisk(IEnumerable<string> argList) => argList.Select(SuffixArgWithAsterisk);

        /// <summary>
        /// For folders, return argument with the equivalent of suffixing
        /// with "*" so we restore contents in the folder.
        /// </summary>
        private static string SuffixArgWithAsterisk(string arg)
        {
            var containsWildcards = ContainsWildcards(arg);
            var endsWithSeparator = arg.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal);

            if (endsWithSeparator && arg.StartsWith("@", StringComparison.Ordinal))
            {
                // Convert to Regexp filter and suffix with ".*"
                return $"[{Library.Utility.Utility.ConvertLiteralToRegExp(arg.Substring(1))}.*]";
            }
            else if (endsWithSeparator && !containsWildcards && !arg.StartsWith("[", StringComparison.Ordinal))
            {
                // Suffix with "*"
                return arg + "*";
            }
            else
            {
                return arg;
            }
        }

        private static readonly char[] pathSeparatorsCharacters = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        /// <summary>
        /// Returns true if <paramref name="s"/> contains directory separator characters.
        /// </summary>
        public static bool ContainsDirectorySeparators(string s) => s.IndexOfAny(pathSeparatorsCharacters) >= 0;

        private static readonly char[] wildcardCharacters = new[] { '*', '?' };

        /// <summary>
        /// Returns true if <paramref name="s"/> contains wildcard characters.
        /// </summary>
        public static bool ContainsWildcards(string s) => s.IndexOfAny(wildcardCharacters) >= 0;

        private static void HandleDbAccessWithoutPassphrase(string backend, Dictionary<string, string?> options)
        {
            // Support for not adding the --auth-username if possible
            string? dbpath;
            options.TryGetValue("dbpath", out dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backend, new Duplicati.Library.Main.Options(options), false, true, false);
                if (dbpath != null)
                    options["dbpath"] = dbpath;
            }

            // Don't ask for passphrase if we have a local db
            if (!string.IsNullOrEmpty(dbpath) && System.IO.File.Exists(dbpath) && !options.ContainsKey("no-encryption") && !Duplicati.Library.Utility.Utility.ParseBoolOption(options, "no-local-db"))
            {
                string? passphrase;
                options.TryGetValue("passphrase", out passphrase);
                if (string.IsNullOrEmpty(passphrase))
                {
                    string? existing;
                    options.TryGetValue("disable-module", out existing);
                    if (string.IsNullOrWhiteSpace(existing))
                        options["disable-module"] = "console-password-input";
                    else
                        options["disable-module"] = string.Join(",", new string[] { existing, "console-password-input" });
                }
            }
        }

        /// <summary>
        /// Describes why a version may not have everything from the source, to show after it in a list
        /// </summary>
        /// <param name="isFullBackup">False if the backup was interrupted</param>
        /// <param name="skippedPaths">The number of source paths left out of the version, if recorded</param>
        /// <param name="incompletePaths">The number of source paths in the version that had a problem, if recorded</param>
        /// <returns>The text to append, which is empty if there is nothing to tell</returns>
        private static string DescribeProblems(bool isFullBackup, long? skippedPaths, long? incompletePaths)
            => (isFullBackup ? "" : ", partial")
                + (skippedPaths > 0 ? $", {skippedPaths} skipped" : "")
                + (incompletePaths > 0 ? $", {incompletePaths} with warnings" : "");

        public static int ListFilesets(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? _)
        {
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                var backend = args[0];
                args.RemoveAt(0);

                HandleDbAccessWithoutPassphrase(backend, options);

                if (args.Count != 0)
                {
                    outwriter.WriteLine("You cannot specify any arguments for the list-filesets command");
                    return 200;
                }

                if (options.ContainsKey("version"))
                {
                    outwriter.WriteLine("You cannot specify a version for the list-filesets command");
                    return 200;
                }

                if (options.ContainsKey("time"))
                {
                    outwriter.WriteLine("You cannot specify a time for the list-filesets command");
                    return 200;
                }

                var res = i.ListFilesetsAsync().Await();
                outwriter.WriteLine("Listing filesets:");
                foreach (var e in res.Filesets)
                {
                    var label = string.IsNullOrWhiteSpace(e.Label) ? "" : $" [{e.Label}]";
                    if (e.FileCount != null && e.FileSizes != null && e.IsFullBackup != null)
                        outwriter.WriteLine($"{e.Version}\t: {e.Time}{label} ({e.FileCount.Value} files, {Library.Utility.Utility.FormatSizeString(e.FileSizes.Value)}){DescribeProblems(e.IsFullBackup.Value, e.SkippedPaths, e.IncompletePaths)}");
                    else
                        outwriter.WriteLine($"{e.Version}\t: {e.Time}{label}");
                }
            }

            return 0;
        }

        public static int ListFolderContent(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? _)
        {
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                var backend = args[0];
                args.RemoveAt(0);

                HandleDbAccessWithoutPassphrase(backend, options);

                if (options.ContainsKey("all-versions"))
                {
                    outwriter.WriteLine("You cannot specify all-versions for the list-folder command");
                    return 200;
                }

                var res = i.ListFolderAsync(args.ToArray(), 0, 0, false).Await();
                outwriter.WriteLine("Folder contents:");
                foreach (var e in res.Entries.Items)
                {
                    if (e.IsDirectory)
                        outwriter.WriteLine($"{e.Path}: (directory)");
                    else if (e.IsSymlink)
                        outwriter.WriteLine($"{e.Path}: (symlink)");
                    else
                        outwriter.WriteLine($"{e.Path}: ({Library.Utility.Utility.FormatSizeString(e.Size)})");
                }
            }

            return 0;
        }

        public static int ListFileVersions(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? _)
        {
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                var backend = args[0];
                args.RemoveAt(0);

                HandleDbAccessWithoutPassphrase(backend, options);

                var res = i.ListFileVersionsAsync(args.ToArray(), 0, 0).Await();
                outwriter.WriteLine("File versions:");
                var prevFile = string.Empty;
                foreach (var e in res.FileVersions.Items)
                {
                    if (e.Path != prevFile)
                    {
                        outwriter.WriteLine($"{e.Path}:");
                        prevFile = e.Path;
                    }
                    if (e.IsDirectory)
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: (directory)");
                    else if (e.IsSymlink)
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: (symlink)");
                    else
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: ({Library.Utility.Utility.FormatSizeString(e.Size)})");
                }
            }

            return 0;
        }

        public static int SearchEntries(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                var backend = args[0];
                args.RemoveAt(0);

                HandleDbAccessWithoutPassphrase(backend, options);

                var res = i.SearchEntriesAsync(args.ToArray(), filter, false, 0, 0, false, false).Await();
                outwriter.WriteLine("File versions:");
                var prevFile = string.Empty;
                foreach (var e in res.FileVersions.Items)
                {
                    if (e.Path != prevFile)
                    {
                        outwriter.WriteLine($"{e.Path}:");
                        prevFile = e.Path;
                    }
                    if (e.IsDirectory)
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: (directory)");
                    else if (e.IsSymlink)
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: (symlink)");
                    else
                        outwriter.WriteLine($"  [{e.Version}] {e.Time}: ({Library.Utility.Utility.FormatSizeString(e.Size)})");
                }
            }

            return 0;
        }

        public static int Find(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            // Unlike "list" (which shows only the newest version by default), "find" searches every
            // backup version, so a file is located regardless of which version it appears in.
            // Respect an explicit --all-versions / --version / --time supplied by the user.
            if (!options.ContainsKey("all-versions") && !options.ContainsKey("version") && !options.ContainsKey("time"))
                options["all-versions"] = "true";

            return List(outwriter, setup, args, options, filter);
        }

        public static int List(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            filter = filter ?? new Duplicati.Library.Utility.FilterExpression();
            if (Duplicati.Library.Utility.Utility.ParseBoolOption(options, "list-sets-only"))
                filter = new Duplicati.Library.Utility.FilterExpression();

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                var backend = args[0];
                args.RemoveAt(0);

                if (args.Count == 1)
                {
                    long v;
                    if (long.TryParse(args[0], out v))
                    {
                        if (!options.ContainsKey("version"))
                        {
                            args.RemoveAt(0);
                            args.Add("*");
                            options["version"] = v.ToString();
                        }
                    }
                    else if (!ContainsWildcards(args[0]) && !args[0].StartsWith("[", StringComparison.Ordinal) && !args[0].StartsWith("@", StringComparison.Ordinal))
                    {
                        try
                        {
                            var t = Library.Utility.Timeparser.ParseTimeInterval(args[0], DateTime.Now, true);
                            args.RemoveAt(0);
                            args.Add("*");
                            options["time"] = t.ToString();
                        }
                        catch
                        {
                        }
                    }
                }

                args = PrefixArgsWithAsterisk(args).ToList();

                HandleDbAccessWithoutPassphrase(backend, options);

                bool controlFiles = Library.Utility.Utility.ParseBoolOption(options, "control-files");
                options.Remove("control-files");

                var res = controlFiles ? i.ListControlFilesAsync(args, filter).Await() : i.ListAsync(args, filter).Await();

                //If there are no files matching, and we are looking for one or more files,
                // try again with all-versions set
                var compareFilter = Library.Utility.JoinedFilterExpression.Join(new Library.Utility.FilterExpression(args), filter);
                var isRequestForFiles =
                    !controlFiles && res.Filesets.Any() &&
                    (res.Files == null || !res.Files.Any()) &&
                    !compareFilter.Empty;

                if (isRequestForFiles && !Library.Utility.Utility.ParseBoolOption(options, "all-versions"))
                {
                    outwriter.WriteLine("No files matching, looking in all versions");
                    options["all-versions"] = "true";
                    options.Remove("time");
                    options.Remove("version");
                    res = i.ListAsync(args, filter).Await();
                }

                if (res.Filesets.Any() && (res.Files == null || !res.Files.Any()) && compareFilter.Empty)
                {
                    outwriter.WriteLine("Listing filesets:");

                    foreach (var e in res.Filesets)
                    {
                        var label = string.IsNullOrWhiteSpace(e.Label) ? "" : $" [{e.Label}]";
                        var problems = DescribeProblems(e.IsFullBackup != Library.Main.Database.Local.BackupType.PARTIAL_BACKUP, e.SkippedPaths, e.IncompletePaths);
                        if (e.FileCount >= 0)
                            outwriter.WriteLine("{0}\t: {1}{2} ({3} files, {4}){5}", e.Version, e.Time, label, e.FileCount, Library.Utility.Utility.FormatSizeString(e.FileSizes), problems);
                        else
                            outwriter.WriteLine("{0}\t: {1}{2}{3}", e.Version, e.Time, label, problems);
                    }
                }
                else if (isRequestForFiles)
                {
                    outwriter.WriteLine("No files matched expression");
                }
                else
                {
                    if (!res.Filesets.Any())
                    {
                        outwriter.WriteLine("No time or version matched a fileset");
                    }
                    else if (res.Files == null || !res.Files.Any())
                    {
                        outwriter.WriteLine("Found {0} filesets, but no files matched", res.Filesets.Count());
                    }
                    else if (res.Filesets.Count() == 1)
                    {
                        var f = res.Filesets.First();
                        outwriter.WriteLine("Listing contents {0} ({1}):", f.Version, f.Time);
                        // The list operation always fills in the sizes
                        foreach (var e in res.Files)
                            outwriter.WriteLine("{0} {1}", e.Path, e.Path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal) ? "" : "(" + Library.Utility.Utility.FormatSizeString(e.Sizes!.First()) + ")");
                    }
                    else
                    {
                        outwriter.WriteLine("Listing files and versions:");
                        foreach (var e in res.Files)
                        {
                            outwriter.WriteLine(e.Path);
                            // The list operation always fills in the sizes
                            foreach (var nx in res.Filesets.Zip(e.Sizes!, (a, b) => new { Index = a.Version, Time = a.Time, Size = b }))
                                outwriter.WriteLine("{0}\t: {1} {2}", nx.Index, nx.Time, nx.Size < 0 ? " - " : Library.Utility.Utility.FormatSizeString(nx.Size));

                            outwriter.WriteLine();
                        }

                    }
                }
            }

            return 0;
        }

        public static int Delete(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            var requiredOptions = new string[] { "keep-time", "keep-versions", "version", "retention-policy" };

            if (!options.Keys.Any(x => requiredOptions.Contains(x, StringComparer.OrdinalIgnoreCase)))
            {
                outwriter.WriteLine(Strings.Program.DeleteCommandNeedsOptions("delete", requiredOptions));
                return 200;
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                args.RemoveAt(0);
                var res = i.DeleteAsync().Await();

                var deletedSets = res.DeletedSets ?? [];
                if (!deletedSets.Any())
                {
                    outwriter.WriteLine(Strings.Program.NoFilesetsMatching);
                }
                else
                {
                    if (res.Dryrun)
                        outwriter.WriteLine(Strings.Program.WouldDeleteBackups);
                    else
                        outwriter.WriteLine(Strings.Program.DeletedBackups);

                    foreach (var f in deletedSets)
                        outwriter.WriteLine("{0}: {1}", f.Item1, f.Item2);
                }
            }

            return 0;

        }

        public static int Repair(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Duplicati.Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                i.RepairAsync(filter).Await();
            }

            return 0;
        }

        public static int Restore(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            string backend = args[0];
            args.RemoveAt(0);

            bool controlFiles = Library.Utility.Utility.ParseBoolOption(options, "control-files");
            options.Remove("control-files");

            args = SuffixArgsWithAsterisk(PrefixArgsWithAsterisk(args)).ToList();

            using (var output = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(backend, options, output))
            {
                output.MessageEvent(string.Format("Restore started at {0}", DateTime.Now));
                setup(i);
                if (controlFiles)
                {
                    var res = i.RestoreControlFilesAsync(args.ToArray(), filter).Await();
                    output.MessageEvent("Restore control files completed:");
                    foreach (var s in res.Files)
                        outwriter.WriteLine(s);
                }
                else
                {
                    using (var periodicOutput = new PeriodicOutput(output, TimeSpan.FromSeconds(5)))
                    {
                        output.PhaseChanged += (phase, previousPhase) =>
                        {
                            switch (phase)
                            {
                                case Duplicati.Library.Main.OperationPhase.Restore_PreRestoreVerify:
                                    output.MessageEvent("Checking remote backup ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_ScanForExistingFiles:
                                    output.MessageEvent("Checking existing target files ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_PatchWithLocalBlocks:
                                    output.MessageEvent("Updating target files with local data ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_PostRestoreVerify:
                                    periodicOutput.SetFinished();
                                    periodicOutput.Join(TimeSpan.FromMilliseconds(100));
                                    output.MessageEvent("Verifying restored files ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_Finalize:
                                    output.MessageEvent("Completing restore on destination ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_ScanForLocalBlocks:
                                    output.MessageEvent("Scanning local files for needed data ...");
                                    break;
                                case Duplicati.Library.Main.OperationPhase.Restore_CreateTargetFolders:
                                    periodicOutput.SetReady();
                                    break;
                            }
                        };

                        periodicOutput.WriteOutput += (progress, files, size, counting) =>
                        {
                            output.MessageEvent(string.Format("  {0} files need to be restored ({1})", files, Library.Utility.Utility.FormatSizeString(size)));
                        };

                        var res = i.RestoreAsync(args.ToArray(), filter).Await();
                        string? restorePath;
                        options.TryGetValue("restore-path", out restorePath);

                        if (string.IsNullOrWhiteSpace(restorePath))
                            restorePath = "original location";
                        if (restorePath.StartsWith("@"))
                            restorePath = "remote destination";


                        output.MessageEvent(string.Format("Restored {0} ({1}) files to {2}", res.RestoredFiles, Library.Utility.Utility.FormatSizeString(res.SizeOfRestoredFiles), restorePath));
                        output.MessageEvent(string.Format("Duration of restore: {0:hh\\:mm\\:ss}", res.Duration));

                        if (output.FullResults)
                            Library.Utility.Utility.PrintSerializeObject(res, outwriter);

                        // Files that could not be restored are reported as errors, while the other files are restored
                        if (res.ParsedResult == Library.Interface.ParsedResultType.Error)
                            return 3;

                        if (res.Warnings.Any())
                            return 2;
                    }
                }
            }

            return 0;
        }

        public static int Backup(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 2)
                return PrintWrongNumberOfArguments(outwriter, args, 2);

            var backend = args[0];
            args.RemoveAt(0);
            var dirs = args.ToArray();
            Library.Interface.IBackupResults result;
            using (var output = new ConsoleOutput(outwriter, options))
            {
                using (var periodicOutput = new PeriodicOutput(output, TimeSpan.FromSeconds(5)))
                {
                    output.MessageEvent(string.Format("Backup started at {0}", DateTime.Now));

                    output.PhaseChanged += (phase, previousPhase) =>
                    {
                        if (previousPhase == Duplicati.Library.Main.OperationPhase.Backup_PostBackupTest)
                            output.MessageEvent("Remote backup verification completed");

                        switch (phase)
                        {
                            case Duplicati.Library.Main.OperationPhase.Backup_ProcessingFiles:
                                output.MessageEvent("Scanning source files ...");
                                periodicOutput.SetReady();
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_Finalize:
                                periodicOutput.SetFinished();
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_VerifyDatabase:
                                output.MessageEvent("Checking local database ...");
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_PreBackupVerify:
                                output.MessageEvent("Checking remote backup ...");
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_PostBackupVerify:
                                output.MessageEvent("Checking remote backup ...");
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_PostBackupTest:
                                output.MessageEvent("Verifying remote backup ...");
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_Compact:
                                output.MessageEvent("Compacting remote backup ...");
                                break;
                            case Duplicati.Library.Main.OperationPhase.Backup_PostBackupRestoreTest:
                                output.MessageEvent(Strings.Program.BackupRestoreTestStarting);
                                break;
                        }
                    };

                    periodicOutput.WriteOutput += (progress, files, size, counting) =>
                    {
                        output.MessageEvent(string.Format("  {0} files need to be examined ({1}){2}", files, Library.Utility.Utility.FormatSizeString(size), counting ? " (still counting)" : ""));
                    };

                    using (var i = new Library.Main.Controller(backend, options, output))
                    {
                        setup(i);
                        result = i.BackupAsync(dirs, filter).Await();
                    }
                }

                if (output.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(result, outwriter);
                    outwriter.WriteLine();
                }

                var parsedStats = result.BackendStatistics as Duplicati.Library.Interface.IParsedBackendStatistics;
                output.MessageEvent(string.Format("  Duration of backup: {0:c}", result.Duration));
                if (parsedStats != null)
                {
                    if (parsedStats.KnownFileCount > 0)
                    {
                        output.MessageEvent(string.Format("  Remote files: {0}", parsedStats.KnownFileCount));
                        output.MessageEvent(string.Format("  Remote filesets: {0}", parsedStats.KnownFilesets));
                        output.MessageEvent(string.Format("  Remote size: {0}", Library.Utility.Utility.FormatSizeString(parsedStats.KnownFileSize)));
                    }

                    if (parsedStats.TotalQuotaSpace >= 0)
                    {
                        output.MessageEvent(string.Format("  Total remote quota: {0}", Library.Utility.Utility.FormatSizeString(parsedStats.TotalQuotaSpace)));
                    }

                    if (parsedStats.FreeQuotaSpace >= 0)
                    {
                        output.MessageEvent(string.Format("  Available remote quota: {0}", Library.Utility.Utility.FormatSizeString(parsedStats.FreeQuotaSpace)));
                    }
                }

                output.MessageEvent(string.Format("  Files added: {0}", result.AddedFiles));
                output.MessageEvent(string.Format("  Files deleted: {0}", result.DeletedFiles));
                output.MessageEvent(string.Format("  Files changed: {0}", result.ModifiedFiles));

                // A backup result always has backend statistics
                output.MessageEvent(string.Format("  Data uploaded: {0}", Library.Utility.Utility.FormatSizeString(result.BackendStatistics!.BytesUploaded)));
                output.MessageEvent(string.Format("  Data downloaded: {0}", Library.Utility.Utility.FormatSizeString(result.BackendStatistics.BytesDownloaded)));

                if (result.RestoreTestResults != null)
                    output.MessageEvent(Strings.Program.BackupRestoreTestSummary(result.RestoreTestResults.FilesTested, result.RestoreTestResults.FilesPassed, result.RestoreTestResults.FilesFailed, result.RestoreTestResults.FilesSkipped));

                if (result.ExaminedFiles == 0 && (filter != null && !filter.Empty))
                    output.MessageEvent("No files were processed. If this was not intentional you may want to use the \"test-filters\" command");

                // A script or a stop request can end the backup early, and it can end with errors
                if (result.Interrupted)
                    output.MessageEvent("Backup was stopped before it completed");
                else if (result.ParsedResult == Library.Interface.ParsedResultType.Error)
                    output.MessageEvent("Backup completed with errors");
                else
                    output.MessageEvent("Backup completed successfully!");

                //Interrupted = 50
                if (result.PartialBackup)
                    return 50;

                //Completed with errors = 3
                if (result.ParsedResult == Library.Interface.ParsedResultType.Error)
                    return 3;

                //Completed with warnings = 2
                if (result.ParsedResult == Library.Interface.ParsedResultType.Warning)
                    return 2;

                //Success, but no upload = 1
                if (result.BackendStatistics.BytesUploaded == 0)
                    return 1;

                return 0;
            }
        }

        public static int Compact(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                i.CompactAsync().Await();
            }

            return 0;
        }

        public static int Test(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            var fullResults = Duplicati.Library.Utility.Utility.ParseBoolOption(options, "full-result");
            if (args.Count != 1 && args.Count != 2)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            var tests = 1L;
            if (args.Count == 2)
            {
                if (new string[] { "all", "everything" }.Contains(args[1], StringComparer.OrdinalIgnoreCase))
                    tests = long.MaxValue;
                // The Commandline page of the UI can leave the backup sources here, so say what is wrong instead of crashing
                else if (!long.TryParse(args[1], out tests))
                {
                    outwriter.WriteLine(Strings.Program.InvalidTestSampleCountError(args[1]));
                    return 200;
                }
            }

            Library.Interface.ITestResults result;
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                result = i.TestAsync(tests).Await();
            }

            var totalFiles = result.Verifications.Count();
            if (totalFiles == 0)
            {
                outwriter.WriteLine("No files examined, is the remote destination is empty?");
                return 100;
            }
            else
            {
                var filtered = from n in result.Verifications where n.Value.Any() select n;
                if (!filtered.Any())
                {
                    outwriter.WriteLine("Examined {0} files and found no errors", totalFiles);
                    return 0;
                }
                else
                {
                    foreach (var n in result.Verifications)
                    {
                        var changecount = n.Value.Count();
                        if (changecount == 0)
                        {
                            if (fullResults)
                                outwriter.WriteLine("{0}: No errors", n.Key);
                        }
                        else
                        {
                            outwriter.WriteLine("{0}: {1} errors", n.Key, changecount);
                            var count = 0;
                            foreach (var c in n.Value)
                            {
                                count++;
                                outwriter.WriteLine("\t{0}: {1}", c.Key, c.Value);
                                if (!fullResults && count == 10 && changecount > 10)
                                {
                                    outwriter.WriteLine("\t... and {0} more", changecount - count);
                                    break;
                                }
                            }

                            outwriter.WriteLine();
                        }
                    }

                    return 3;
                }
            }
        }

        public static int RestoreTest(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            const int maxListed = 10;
            Library.Interface.IRestoreTestResults result;
            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                console.MessageEvent(Strings.Program.RestoreTestStarted(DateTime.Now));
                setup(i);
                result = i.RestoreTestAsync(filter).Await();

                if (console.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(result, outwriter);
                    outwriter.WriteLine();
                }
                else
                {
                    console.MessageEvent(Strings.Program.RestoreTestSummary(result.Mode.ToString(), result.Version, result.Seed));
                    console.MessageEvent(Strings.Program.RestoreTestFilesSummary(result.FilesTested, result.FilesPassed, result.FilesFailed, result.FilesSkipped));
                    if (result.DiskImagesTested > 0 || result.DiskImagesSkipped > 0)
                        console.MessageEvent(Strings.Program.RestoreTestDiskImagesSummary(result.DiskImagesTested, result.DiskImagesFailed, result.DiskImagesSkipped));
                    console.MessageEvent(Strings.Program.RestoreTestDataSummary(Library.Utility.Utility.FormatSizeString(result.BytesRestored), Library.Utility.Utility.FormatSizeString(result.BytesDownloaded), result.RemoteVolumesDownloaded));
                    console.MessageEvent(result.DatabaseRecreated ? Strings.Program.RestoreTestDatabaseRecreated : Strings.Program.RestoreTestDatabaseReused);
                    console.MessageEvent(Strings.Program.RestoreTestDuration(result.Duration));

                    if (result.Budget != null && result.Budget.Exceeded)
                        console.MessageEvent(Strings.Program.RestoreTestBudgetExceeded(result.Budget.Reason.ToString()));

                    var failures = result.Failures?.ToList() ?? new List<Library.Interface.IRestoreTestFailure>();
                    if (failures.Count > 0)
                    {
                        console.MessageEvent(Strings.Program.RestoreTestFailuresHeader(failures.Count));
                        foreach (var f in failures.Take(maxListed))
                            console.MessageEvent(Strings.Program.RestoreTestFailureLine(f.Path, f.Reason.ToString(), f.Expected, f.Actual));
                        if (failures.Count > maxListed)
                            console.MessageEvent(Strings.Program.RestoreTestAndMore(failures.Count - maxListed, "full-result"));
                    }

                    var differences = result.SourceDifferences?.ToList() ?? new List<Library.Interface.IRestoreTestSourceDifference>();
                    if (differences.Count > 0)
                    {
                        console.MessageEvent(Strings.Program.RestoreTestSourceDifferencesHeader(differences.Count));
                        foreach (var d in differences.Take(maxListed))
                            console.MessageEvent(Strings.Program.RestoreTestSourceDifferenceLine(d.Path, d.Reason));
                        if (differences.Count > maxListed)
                            console.MessageEvent(Strings.Program.RestoreTestAndMore(differences.Count - maxListed, "full-result"));
                    }

                    if (result.FilesTested == 0)
                        console.MessageEvent(Strings.Program.RestoreTestNoFilesTested);
                    else if (failures.Count == 0 && result.FilesSkipped == 0 && !(result.Budget?.Exceeded ?? false))
                        console.MessageEvent(Strings.Program.RestoreTestAllPassed(result.FilesPassed));
                }
            }

            // Follow the common convention: 0 success, 2 warnings, 3 errors, 100 fatal
            switch (result.ParsedResult)
            {
                case Library.Interface.ParsedResultType.Fatal:
                    return 100;
                case Library.Interface.ParsedResultType.Error:
                    return 3;
                case Library.Interface.ParsedResultType.Warning:
                    return 2;
                default:
                    return 0;
            }
        }

        private static int PrintWrongNumberOfArguments(TextWriter outwriter, List<string> args, int expected)
        {
            outwriter.WriteLine(Strings.Program.WrongNumberOfCommandsError_v2(args.Count, expected, args.Select(n => "\"" + n + "\"").ToArray()));
            return 200;
        }

        /// <summary>
        /// The number of blocks the background pass of serve-disk-image restores at a time
        /// </summary>
        private const int BackgroundRestoreBatchSize = 16;
        /// <summary>
        /// The number of passes the background restore makes over blocks that fail to restore
        /// </summary>
        private const int BackgroundRestoreAttempts = 3;
        /// <summary>
        /// The time the background restore waits before another pass over blocks that failed
        /// </summary>
        private static readonly TimeSpan BackgroundRestoreRetryDelay = TimeSpan.FromSeconds(10);
        /// <summary>
        /// The number of NBD connections serve-disk-image serves at a time
        /// </summary>
        private const int NbdMaximumConnections = 8;
        /// <summary>
        /// The time an NBD client has to finish the handshake
        /// </summary>
        private static readonly TimeSpan NbdHandshakeTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Exports a disk from a disk image backup over NBD while it is restored
        /// into an image file, so a virtual machine can start from it right away.
        /// </summary>
        public static int ServeDiskImage(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 2)
                return PrintWrongNumberOfArguments(outwriter, args, 2);

            var backend = args[0];
            var diskRoot = args[1];
            if (!diskRoot.EndsWith('/') && !diskRoot.EndsWith('\\'))
                diskRoot += diskRoot.StartsWith('/') ? "/" : "\\";

            string TakeOption(string name, string defaultValue)
            {
                options.Remove(name, out var value);
                return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
            }

            // Flags are false by default, so giving a flag without a value turns it on
            bool TakeFlag(string name)
            {
                var value = Library.Utility.Utility.ParseBoolOption(options, name);
                options.Remove(name);
                return value;
            }

            var listen = TakeOption("nbd-listen", "127.0.0.1:10809");
            var imagePath = TakeOption("nbd-image", "");
            var readOnly = !TakeFlag("nbd-allow-write");
            var background = !TakeFlag("nbd-no-background-restore");
            var exitWhenRestored = TakeFlag("nbd-exit-when-restored");

            if (!System.Net.IPEndPoint.TryParse(listen, out var endpoint))
            {
                outwriter.WriteLine("The address to listen on is not valid: {0}", listen);
                return 200;
            }
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                outwriter.WriteLine("Set --nbd-image to the image file the disk is restored into.");
                return 200;
            }
            imagePath = Path.GetFullPath(imagePath);

            using var output = new ConsoleOutput(outwriter, options);

            // The version is listed once, and every later restore picks exactly that
            // version, even if a backup adds a newer one while the disk is served
            Library.Interface.IListResults list;
            var listOptions = new Dictionary<string, string?>(options)
            {
                ["list-prefix-only"] = "false",
                ["list-folder-contents"] = "false",
                ["all-versions"] = "false"
            };
            using (var c = new Library.Main.Controller(backend, listOptions, output))
            {
                setup(c);
                list = c.ListAsync([diskRoot + "*"], null).Await();
            }

            var fileset = list.Filesets?.FirstOrDefault();
            var items = list.Files?
                .Select(f => (f.Path, Size: f.Sizes?.FirstOrDefault() ?? -1))
                .Where(f => f.Size >= 0)
                .ToList() ?? [];
            if (fileset == null || items.Count == 0)
            {
                outwriter.WriteLine("The backup version has no disk at {0}", diskRoot);
                return 100;
            }

            // The device runs one restore at a time and puts the blocks a client waits for first;
            // the lock also covers the restore of the geometry before the device exists
            var restoreLock = new SemaphoreSlim(1, 1);
            async Task RestoreItemsAsync(IReadOnlyList<string> paths, string folder, CancellationToken cancellationToken)
            {
                var restoreOptions = new Dictionary<string, string?>(options)
                {
                    ["restore-path"] = folder,
                    ["time"] = Library.Utility.Utility.SerializeDateTime(fileset.Time),
                    ["restore-exact-time"] = "true",
                    ["overwrite"] = "true",
                    ["no-local-blocks"] = "true",
                    ["restore-permissions"] = "false",
                    ["skip-metadata"] = "true",
                    ["disable-ads-restore"] = "true",
                    ["restore-legacy"] = "false",
                    ["restore-all-files"] = "false"
                };
                restoreOptions.Remove("version");

                // A plain path is matched directly; one with wildcard characters is matched exactly with a regular expression
                var exactPaths = paths.Select(p => p.IndexOfAny(['*', '?', '[', '{']) < 0 ? p : $@"[\A{System.Text.RegularExpressions.Regex.Escape(p)}\z]").ToArray();

                // Restores share the local database, so they run one at a time
                await restoreLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var c = new Library.Main.Controller(backend, restoreOptions, null);
                    setup(c);
                    // Stopping the export aborts the running restore, so Ctrl+C or SIGTERM
                    // does not wait for the restore to download its volumes
                    using var abort = cancellationToken.Register(() => c.AbortAsync());
                    var result = await c.RestoreAsync(exactPaths).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Errors.Any())
                        throw new IOException($"Restoring blocks from the backup failed: {result.Errors.First()}");
                }
                finally
                {
                    restoreLock.Release();
                }
            }

            // Removed with everything restored into it when the command ends
            using var tempFolder = new TempFolder();
            var geometryFolder = Path.Combine(tempFolder, "geometry");
            Directory.CreateDirectory(geometryFolder);

            var geometryPath = diskRoot + Library.SourceProvider.DiskImage.General.GeometryMetadata.FileName;
            RestoreItemsAsync([geometryPath], geometryFolder, CancellationToken.None).Await();
            var geometryFile = Directory.EnumerateFiles(geometryFolder, Library.SourceProvider.DiskImage.General.GeometryMetadata.FileName, SearchOption.AllDirectories).FirstOrDefault();
            var geometry = geometryFile == null ? null : Library.SourceProvider.DiskImage.General.GeometryMetadata.FromJson(File.ReadAllText(geometryFile));
            if (geometry == null)
            {
                outwriter.WriteLine("The backup has no disk geometry at {0}", geometryPath);
                return 100;
            }

            var chunks = Library.SourceProvider.DiskImage.Export.BackupDiskDevice.MapChunks(diskRoot, items, geometry);

            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                e.Cancel = true;
                stop.Cancel();
            };
            Console.CancelKeyPress += onCancel;
            // SIGTERM (systemd, docker stop, kill) stops the export the same way
            using var onTerminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                stop.Cancel();
            });
            try
            {
                return ServeAsync().Await();
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }

            async Task<int> ServeAsync()
            {
                await using var device = await Library.SourceProvider.DiskImage.Export.BackupDiskDevice.CreateAsync(
                    imagePath, geometry, chunks, RestoreItemsAsync, Path.Combine(tempFolder, "blocks"), readOnly, stop.Token).ConfigureAwait(false);
                await using var server = new Library.SourceProvider.DiskImage.Export.NbdServer(device, endpoint, "disk", NbdMaximumConnections, NbdHandshakeTimeout);
                server.Start();

                output.MessageEvent($"Serving {diskRoot} from the backup of {fileset.Time.ToLocalTime()} ({Library.Utility.Utility.FormatSizeString(device.Size)}, {chunks.Count} blocks{(readOnly ? ", read-only" : ", writable")}) at nbd://{server.LocalEndpoint}/disk");
                output.MessageEvent($"The disk is restored into {imagePath}. Press Ctrl+C or send SIGTERM to stop.");

                var restored = Task.FromResult(0L);
                if (background)
                {
                    var lastReport = DateTime.MinValue;
                    var progress = new Progress<long>(done =>
                    {
                        if (DateTime.UtcNow - lastReport < TimeSpan.FromSeconds(10) && done != chunks.Count)
                            return;
                        lastReport = DateTime.UtcNow;
                        output.MessageEvent($"Restored {done} of {chunks.Count} blocks");
                    });
                    // Small batches keep the wait short for a block the client needs while a batch runs
                    restored = device.RestoreRemainingAsync(BackgroundRestoreBatchSize, progress, stop.Token, BackgroundRestoreAttempts, BackgroundRestoreRetryDelay);
                }

                try
                {
                    var missing = await restored.ConfigureAwait(false);
                    if (background && missing == 0)
                    {
                        output.MessageEvent($"The disk is fully restored into {imagePath}, including the changes made through NBD.");
                        if (exitWhenRestored)
                            return 0;
                    }
                    else if (background)
                    {
                        // The export goes on: a client that reads these blocks requests them again
                        output.MessageEvent($"{missing} of {chunks.Count} blocks could not be restored from the backup; see the log. The disk is still served, and a block is tried again when it is read.");
                    }

                    await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }

                output.MessageEvent($"Stopped. {device.RestoredChunks} of {chunks.Count} blocks are restored into {imagePath}.");
                return device.RestoredChunks == chunks.Count ? 0 : 2;
            }
        }

        public static int PrintInvalidCommand(TextWriter outwriter, string command)
        {
            outwriter.WriteLine(Strings.Program.InvalidCommandError(command));
            return 200;
        }

        public static int CreateBugReport(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            // Support for not adding the --auth-username if possible
            string? dbpath = null;
            options.TryGetValue("dbpath", out dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                if (args.Count > 0)
                    dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(args[0], new Duplicati.Library.Main.Options(options), false, true, false);

                if (dbpath == null)
                {
                    outwriter.WriteLine("No local database found, please add --{0}", "dbpath");
                    return 100;
                }
                else
                    options["dbpath"] = dbpath;

            }

            if (args.Count == 0)
                args = new List<string>(new string[] { "file://unused", "report" });
            else if (args.Count == 1)
                args.Add("report");

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                i.CreateLogDatabaseAsync(args[1]).Await();
            }

            outwriter.WriteLine("Completed!");
            outwriter.WriteLine();
            outwriter.WriteLine("Please examine the log table of the database to see that no filenames are accidentially left over.");
            outwriter.WriteLine("If you are concerned that your filenames may contain sensitive information,");
            outwriter.WriteLine(" do not attach the database to an issue!!!");
            outwriter.WriteLine();

            return 0;
        }

        public static int ListChanges(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            var fullresult = Duplicati.Library.Utility.Utility.ParseBoolOption(options, "full-result");

            if (args.Count < 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            SkipPassphraseWithLocalDatabase(args[0], options);

            Action<Duplicati.Library.Interface.IListChangesResults, IEnumerable<Tuple<Library.Interface.ListChangesChangeType, Library.Interface.ListChangesElementType, string>>> handler =
                (result, items) => WriteChanges(outwriter, result, items, fullresult);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                if (args.Count == 2)
                    i.ListChangesAsync(null, args[1], null, filter, handler).Await();
                else
                    i.ListChangesAsync(args.Count > 1 ? args[1] : null, args.Count > 2 ? args[2] : null, null, filter, handler).Await();
            }

            return 0;
        }

        /// <summary>
        /// Finds the local database of a backup, and does not ask for the passphrase when it exists
        /// </summary>
        /// <param name="backendUrl">The storage URL</param>
        /// <param name="options">The options to update</param>
        private static void SkipPassphraseWithLocalDatabase(string backendUrl, Dictionary<string, string?> options)
        {
            // Support for not adding the --auth-username if possible
            string? dbpath;
            options.TryGetValue("dbpath", out dbpath);
            if (string.IsNullOrEmpty(dbpath))
            {
                dbpath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backendUrl, new Duplicati.Library.Main.Options(options), false, true, false);
                if (dbpath != null)
                    options["dbpath"] = dbpath;
            }

            // Don't ask for passphrase if we have a local db
            if (!string.IsNullOrEmpty(dbpath) && System.IO.File.Exists(dbpath) && !options.ContainsKey("no-encryption") && !Duplicati.Library.Utility.Utility.ParseBoolOption(options, "no-local-db"))
            {
                string? passphrase;
                options.TryGetValue("passphrase", out passphrase);
                if (string.IsNullOrEmpty(passphrase))
                    options["no-encryption"] = "true";
            }
        }

        /// <summary>
        /// Writes the differences between two versions, or between a version and the source
        /// </summary>
        /// <param name="outwriter">The output</param>
        /// <param name="result">The result to write</param>
        /// <param name="items">The changed entries</param>
        /// <param name="fullresult">Whether to write all entries</param>
        private static void WriteChanges(TextWriter outwriter, Library.Interface.IListChangesResults result, IEnumerable<Tuple<Library.Interface.ListChangesChangeType, Library.Interface.ListChangesElementType, string>> items, bool fullresult)
        {
            // The source has no version number
            var isSource = result.CompareVersionIndex < 0;

            outwriter.WriteLine("Listing changes");
            outwriter.WriteLine("  {0}: {1}", result.BaseVersionIndex, result.BaseVersionTimestamp);
            outwriter.WriteLine("  {0}: {1}", isSource ? "source" : result.CompareVersionIndex.ToString(), result.CompareVersionTimestamp);
            outwriter.WriteLine();

            outwriter.WriteLine("Size of backup {0}: {1}", result.BaseVersionIndex, Library.Utility.Utility.FormatSizeString(result.PreviousSize));

            if (items != null)
            {
                outwriter.WriteLine();

                var added = (result.ChangeDetails ?? []).Where(x => x.Item1 == Library.Interface.ListChangesChangeType.Added);
                var deleted = (result.ChangeDetails ?? []).Where(x => x.Item1 == Library.Interface.ListChangesChangeType.Deleted);
                var modified = (result.ChangeDetails ?? []).Where(x => x.Item1 == Library.Interface.ListChangesChangeType.Modified);

                var count = added.Count();
                if (count > 0)
                {
                    var c = 0;
                    outwriter.WriteLine("  {0} added entries:", count);
                    foreach (var n in added)
                    {
                        c++;
                        outwriter.WriteLine("  + {0}", n.Item3);
                        if (c > 10 && count > 10 && !fullresult)
                        {
                            outwriter.WriteLine("  ... and {0} more", count - c);
                            break;
                        }
                    }
                    outwriter.WriteLine();
                }
                count = modified.Count();
                if (count > 0)
                {
                    var c = 0;
                    outwriter.WriteLine("  {0} modified entries:", count);
                    foreach (var n in modified)
                    {
                        c++;
                        outwriter.WriteLine("  ~ {0}", n.Item3);
                        if (c > 10 && count > 10 && !fullresult)
                        {
                            outwriter.WriteLine("  ... and {0} more", count - c);
                            break;
                        }
                    }
                    outwriter.WriteLine();
                }
                count = deleted.Count();
                if (count > 0)
                {
                    var c = 0;
                    outwriter.WriteLine("{0} deleted entries:", count);
                    foreach (var n in deleted)
                    {
                        c++;
                        outwriter.WriteLine("  - {0}", n.Item3);
                        if (c > 10 && count > 10 && !fullresult)
                        {
                            outwriter.WriteLine("  ... and {0} more", count - c);
                            break;
                        }
                    }
                    outwriter.WriteLine();
                }

                outwriter.WriteLine();
            }


            if (result.AddedFolders > 0)
                outwriter.WriteLine("  Added folders:     {0}", result.AddedFolders);
            if (result.AddedSymlinks > 0)
                outwriter.WriteLine("  Added symlinks:    {0}", result.AddedSymlinks);
            if (result.AddedFiles > 0)
                outwriter.WriteLine("  Added files:       {0}", result.AddedFiles);
            if (result.DeletedFolders > 0)
                outwriter.WriteLine("  Deleted folders:   {0}", result.DeletedFolders);
            if (result.DeletedSymlinks > 0)
                outwriter.WriteLine("  Deleted symlinks:  {0}", result.DeletedSymlinks);
            if (result.DeletedFiles > 0)
                outwriter.WriteLine("  Deleted files:     {0}", result.DeletedFiles);
            if (result.ModifiedFolders > 0)
                outwriter.WriteLine("  Modified folders:  {0}", result.ModifiedFolders);
            if (result.ModifiedSymlinks > 0)
                outwriter.WriteLine("  Modified symlinks: {0}", result.ModifiedSymlinks);
            if (result.ModifiedFiles > 0)
                outwriter.WriteLine("  Modified files:    {0}", result.ModifiedFiles);

            if (result.AddedFolders + result.AddedSymlinks + result.AddedFiles +
                result.ModifiedFolders + result.ModifiedSymlinks + result.ModifiedFiles +
                result.DeletedFolders + result.DeletedSymlinks + result.DeletedFiles == 0)
                outwriter.WriteLine("  No changes found");

            outwriter.WriteLine("Size of {0}: {1}", isSource ? "source" : $"backup {result.CompareVersionIndex}", Library.Utility.Utility.FormatSizeString(result.CurrentSize));
        }

        public static int CompareSource(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 2)
                return PrintWrongNumberOfArguments(outwriter, args, 2);

            var fullresult = Duplicati.Library.Utility.Utility.ParseBoolOption(options, "full-result");
            SkipPassphraseWithLocalDatabase(args[0], options);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                i.CompareSourceAsync(args.Skip(1).ToArray(), filter, (result, items) => WriteChanges(outwriter, result, items, fullresult)).Await();
            }

            return 0;
        }

        public static int Sync(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 2)
                return PrintWrongNumberOfArguments(outwriter, args, 2);

            var backendUrl = args[0];
            var sourcePaths = args.Skip(1).ToArray();

            using (var output = new ConsoleOutput(outwriter, options))
            using (var c = new Duplicati.Library.Main.Controller(backendUrl, options, output))
            {
                setup(c);
                // A destination that failed does not stop the others, so the error is only in the result
                return c.SyncAsync(sourcePaths, filter).Await().ParsedResult switch
                {
                    Library.Interface.ParsedResultType.Fatal => 100,
                    Library.Interface.ParsedResultType.Error => 3,
                    _ => 0
                };
            }
        }

        public static int TestFilters(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args == null || args.Count < 1)
            {
                outwriter.WriteLine("No source paths given");
                return 200;
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller("dummy://", options, console))
            {
                setup(i);
                var result = i.TestFilterAsync(args.ToArray(), filter).Await();

                outwriter.WriteLine("Matched {0} files ({1})", result.FileCount, Duplicati.Library.Utility.Utility.FormatSizeString(result.FileSize));
                WriteFileExtensions(outwriter, result.FileExtensions.ToList());
            }

            return 0;
        }

        /// <summary>
        /// The number of extensions test-filters lists
        /// </summary>
        private const int TEST_FILTERS_EXTENSION_LINES = 10;

        /// <summary>
        /// Writes the extensions that take the most space, so files that should be excluded stand out
        /// </summary>
        /// <param name="outwriter">The output</param>
        /// <param name="extensions">The extensions, largest total size first</param>
        private static void WriteFileExtensions(TextWriter outwriter, List<Library.Interface.IFileExtensionSummary> extensions)
        {
            if (extensions.Count == 0)
                return;

            outwriter.WriteLine("Largest file types:");
            var shown = extensions.Take(TEST_FILTERS_EXTENSION_LINES).ToList();
            var width = shown.Max(x => FormatExtension(x.Extension).Length);
            foreach (var x in shown)
                outwriter.WriteLine("  {0} {1} files ({2})", FormatExtension(x.Extension).PadRight(width), x.FileCount, Duplicati.Library.Utility.Utility.FormatSizeString(x.FileSize));

            if (extensions.Count > shown.Count)
                outwriter.WriteLine("  ... and {0} more file types", extensions.Count - shown.Count);
        }

        /// <summary>
        /// Shows an extension, or a marker for files without one
        /// </summary>
        private static string FormatExtension(string extension)
            => string.IsNullOrEmpty(extension) ? "(no extension)" : extension;

        public static int SystemInfo(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args != null && args.Count != 0)
            {
                outwriter.WriteLine("Command takes no arguments");
                return 200;
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller("dummy://", options, console))
            {
                setup(i);
                foreach (var line in i.SystemInfoAsync().Await().Lines)
                    outwriter.WriteLine(line);
            }

            outwriter.WriteLine("Know locales: {0}", string.Join(", ", Library.Localization.LocalizationService.AllLocales));
            outwriter.WriteLine("Translated locales: {0}", string.Join(", ", Library.Localization.LocalizationService.SupportedCultures));

            return 0;
        }

        public static int PurgeFiles(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count < 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            var backend = args[0];
            var paths = args.Skip(1).ToArray();

            if (paths.Length == 0 && (filter == null || filter.Empty))
            {
                outwriter.WriteLine("You must provide either filename filters, or a list of paths to remove");
                return 200;
            }

            // Expanding a blank path would make it match every folder
            if (paths.Any(string.IsNullOrWhiteSpace))
            {
                outwriter.WriteLine("A path to remove cannot be blank");
                return 200;
            }

            // The paths are read the same way as those of a restore
            paths = SuffixArgsWithAsterisk(PrefixArgsWithAsterisk(paths)).ToArray();

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(backend, options, console))
            {
                setup(i);
                i.PurgeFilesAsync(paths, filter).Await();
            }

            return 0;
        }

        public static int ListBrokenFiles(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            var previd = -1L;
            var outputcount = 0L;
            var fullresult = Duplicati.Library.Utility.Utility.ParseBoolOption(options, "full-result");

            using (var con = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, con))
            {
                setup(i);
                i.ListBrokenFilesAsync(filter, (id, time, count, path, size) =>
                {
                    if (previd != id)
                    {
                        previd = id;
                        outputcount = 0;
                        con.MessageEvent(string.Format("Fileset {0}\t: {1}\t({2} match(es))", id, time.ToLocalTime(), count));
                    }

                    con.MessageEvent(string.Format("\t{0} ({1})", path, Library.Utility.Utility.FormatSizeString(size)));
                    outputcount++;
                    if (outputcount >= 5 && !fullresult && count != outputcount)
                    {
                        con.MessageEvent(string.Format("\t ... and {0} more, (use --{1} to list all)", count - outputcount, "full-result"));
                        return false;
                    }

                    return true;

                }).Await();
            }

            return 0;
        }

        public static int PurgeBrokenFiles(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller(args[0], options, console))
            {
                setup(i);
                i.PurgeBrokenFilesAsync(filter).Await();
            }

            return 0;
        }

        public static int SendMail(TextWriter outwriter, Action<Duplicati.Library.Main.Controller> setup, List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter? filter)
        {
            if (args != null && args.Count != 0)
            {
                outwriter.WriteLine("Command takes no arguments");
                return 200;
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var i = new Library.Main.Controller("dummy://", options, console))
            {
                setup(i);
                foreach (var l in i.SendMailAsync().Await().Lines)
                    outwriter.WriteLine(l);
            }

            return 0;
        }

        /// <summary>
        /// Updates the label of a backup version.
        /// The version and label are given as arguments;
        /// an empty label clears the label.
        /// </summary>
        public static int SetVersionLabel(
            TextWriter outwriter,
            Action<Duplicati.Library.Main.Controller> setup,
            List<string> args,
            Dictionary<string, string?> options,
            Library.Utility.IFilter? filter)
        {
            if (args.Count != 3)
                return PrintWrongNumberOfArguments(outwriter, args, 3);

            if (!long.TryParse(args[1], out var version))
            {
                outwriter.WriteLine("The version must be a number, got: \"{0}\"", args[1]);
                return 200;
            }

            options["version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            options["version-name"] = args[2];

            using (var console = new ConsoleOutput(outwriter, options))
            using (var controller = new Library.Main.Controller(args[0], options, console))
            {
                setup(controller);
                var res = controller.SetVersionLabelAsync().Await();

                if (console.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(res, outwriter);
                    outwriter.WriteLine();
                }
                else
                {
                    outwriter.WriteLine("Updated label for version {0} ({1}) to \"{2}\"", res.BackupVersion, res.Time, res.Label);
                }
            }

            return 0;
        }

        public static int ListFailedPaths(
            TextWriter outwriter,
            Action<Duplicati.Library.Main.Controller> setup,
            List<string> args,
            Dictionary<string, string?> options,
            Library.Utility.IFilter? filter)
        {
            if (args.Count != 1 && args.Count != 2)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            if (args.Count == 2)
            {
                if (!long.TryParse(args[1], out var version))
                {
                    outwriter.WriteLine("The version must be a number, got: \"{0}\"", args[1]);
                    return 200;
                }
                options["version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            using (var console = new ConsoleOutput(outwriter, options))
            using (var controller = new Library.Main.Controller(args[0], options, console))
            {
                setup(controller);
                var res = controller.ListFailedPathsAsync().Await();

                if (console.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(res, outwriter);
                    outwriter.WriteLine();
                }
                else if (!res.Recorded)
                    outwriter.WriteLine("Version {0} ({1}) does not record the paths the backup failed on", res.BackupVersion, res.Time);
                else if (!res.Paths.Any())
                    outwriter.WriteLine("The backup of version {0} ({1}) failed on no paths", res.BackupVersion, res.Time);
                else
                {
                    outwriter.WriteLine("Paths the backup of version {0} ({1}) failed on:", res.BackupVersion, res.Time);
                    foreach (var p in res.Paths)
                        outwriter.WriteLine("{0}\t{1} ({2})", p.InVersion ? "in version" : "skipped", p.Path, p.Reason);
                }
            }

            return 0;
        }

        public static int SetLocks(
            TextWriter outwriter,
            Action<Duplicati.Library.Main.Controller> setup,
            List<string> args,
            Dictionary<string, string?> options,
            Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var controller = new Library.Main.Controller(args[0], options, console))
            {
                setup(controller);
                var res = controller.SetLocksAsync().Await();

                if (console.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(res, outwriter);
                    outwriter.WriteLine();
                }
            }

            return 0;
        }

        public static int ReadLockInfo(
            TextWriter outwriter,
            Action<Duplicati.Library.Main.Controller> setup,
            List<string> args,
            Dictionary<string, string?> options,
            Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var controller = new Library.Main.Controller(args[0], options, console))
            {
                setup(controller);
                var res = controller.ReadLockInfoAsync().Await();

                if (console.FullResults)
                {
                    Library.Utility.Utility.PrintSerializeObject(res, outwriter);
                    outwriter.WriteLine();
                }
            }

            return 0;
        }

        public static int Vacuum(
            TextWriter outwriter,
            Action<Duplicati.Library.Main.Controller> setup,
            List<string> args, Dictionary<string, string?> options,
            Library.Utility.IFilter? filter)
        {
            if (args.Count != 1)
                return PrintWrongNumberOfArguments(outwriter, args, 1);

            using (var console = new ConsoleOutput(outwriter, options))
            using (var controller = new Library.Main.Controller(args[0], options, console))
            {
                setup(controller);
                controller.VacuumAsync().Await();
            }
            return 0;
        }
    }
}

