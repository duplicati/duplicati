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
using NUnit.Framework;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using Duplicati.Library.Common.IO;
using NUnit.Framework.Interfaces;
using System.Timers;

namespace Duplicati.UnitTest
{
    public abstract class BasicSetupHelper
    {
        /// <summary>
        /// The base folder where all data is trashed around
        /// </summary>
        protected static readonly string BASEFOLDER = Path.GetFullPath(
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITTEST_BASEFOLDER"))
            ? "duplicati_testdata"
            // Checked not to be null or whitespace just above
            : Environment.GetEnvironmentVariable("UNITTEST_BASEFOLDER")!
            );

        /// <summary>
        /// The folder path that serves as the backup destination
        /// </summary>
        protected readonly string TARGETFOLDER = TestUtils.GetDefaultTarget(Path.Combine(BASEFOLDER, "autotest"));

        /// <summary>
        /// The folder that contains data to be backed up
        /// </summary>
        protected readonly string DATAFOLDER = Path.Combine(BASEFOLDER, "backup-data");

        /// <summary>
        /// The folder where data is restored into
        /// </summary>
        protected readonly string RESTOREFOLDER = Path.Combine(BASEFOLDER, "restored");
        /// <summary>
        /// The log file for manual examination
        /// </summary>
        protected readonly string LOGFILE = Path.Combine(BASEFOLDER, "logs/logfile.log");
        /// <summary>
        /// The database is fixed so it does not mess up the system where the test is performed
        /// </summary>
        protected readonly string DBFILE = Path.Combine(BASEFOLDER, "autotest.sqlite");

        /// <summary>
        /// Value indicating if all output is redirected to TestContext.Progress,
        /// this can be used to diagnose errors on a CI build instance by setting
        /// the environment variable DEBUG_OUTPUT=1 and running the job
        /// </summary>
        public static readonly bool DEBUG_OUTPUT = Library.Utility.Utility.ParseBool(Environment.GetEnvironmentVariable("DEBUG_OUTPUT"), false);

        protected static readonly ISystemIO systemIO = SystemIO.IO_OS;

        /// <summary>
        /// Writes a message to TestContext.Progress and Console.Out
        /// </summary>
        /// <param name="msg">The string to write.</param>
        /// <param name="args">The passed arguments.</param>
        public static void ProgressWriteLine(string msg, params object?[] args)
        {
            if (!DEBUG_OUTPUT)
                TestContext.Progress.WriteLine(msg, args);
            Console.WriteLine("==> " + msg, args);
        }

        [OneTimeSetUp]
        public void BasicHelperOneTimeSetUp()
        {
            TestContext.Progress.WriteLine("One Time Setup {0}", TestContext.CurrentContext.Test.Name);
            if (DEBUG_OUTPUT)
            {
                Console.SetOut(TestContext.Progress);
            }

            systemIO.DirectoryCreate(new PathString(BASEFOLDER));
            this.BasicHelperTearDown();
        }

        private const int RetainedFailedTestLogs = 10;
        private static int logArchiveSequence;


        private static Timer SetupTimer()
        {
            var timer = new Timer();

            timer.Interval = 2000;
            timer.Elapsed += delegate (object? obj, ElapsedEventArgs e)
            {
                // The size is read without collecting first. A forced collection every two seconds
                // slows the test that is running, more so the larger the heap of the test process is.
                var managed = GC.GetTotalMemory(false) / 1000 / 1000;

                var me = Process.GetCurrentProcess();
                var process = me.WorkingSet64 / 1000 / 1000;
                TestContext.Progress.WriteLine("Memory: {0}MB ({1}MB)", managed, process);
            };
            timer.AutoReset = true;
            return timer;
        }
        private Timer memoryTimer = SetupTimer();

        /// <summary>
        /// The variables that SQLiteLoader points at TempFolder.SystemTempPath. They belong to
        /// the whole process, so a test that redirects the temp folder would otherwise leave
        /// Path.GetTempPath() inside its own test folder for every test that runs after it.
        /// </summary>
        private static readonly string[] TempEnvironmentVariables = ["TMP", "TEMP", "TMPDIR", "SQLITE_TMPDIR"];

        /// <summary>
        /// The values of <see cref="TempEnvironmentVariables"/> when the current test started
        /// </summary>
        private Dictionary<string, string?>? savedTempEnvironment;

        [SetUp]
        public void BasicHelperSetUp()
        {
            savedTempEnvironment = TempEnvironmentVariables.ToDictionary(x => x, Environment.GetEnvironmentVariable);
            memoryTimer.Enabled = true;
            var me = Process.GetCurrentProcess();
            // No collection here: the teardown of the previous test has just made one
            TestContext.Progress.WriteLine("Setup {0} {1}MB {2}MB", TestContext.CurrentContext.Test.Name, GC.GetTotalMemory(false) / 1000 / 1000, me.WorkingSet64 / 1000 / 1000);
            systemIO.DirectoryCreate(new PathString(this.DATAFOLDER));
            systemIO.DirectoryCreate(new PathString(this.TARGETFOLDER));
            systemIO.DirectoryCreate(new PathString(this.RESTOREFOLDER));
        }

        /// <summary>
        /// Deletes a folder and everything in it. On Windows, the links to folders below it are
        /// removed first, one at a time: a recursive delete that meets a junction tries to
        /// unmount it, which is refused, and although the junction is removed anyway, the
        /// delete then fails and leaves the rest of the folder in place.
        /// </summary>
        /// <param name="path">The folder to delete</param>
        private static void DeleteFolderTree(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                var folders = new Stack<string>();
                folders.Push(path);
                while (folders.Count > 0)
                    foreach (var folder in systemIO.EnumerateDirectories(new PathString(folders.Pop())).ToList())
                        if (systemIO.GetFileAttributes(new PathString(folder)).HasFlag(FileAttributes.ReparsePoint))
                            systemIO.DirectoryDelete(new PathString(folder), false);
                        else
                            folders.Push(folder);
            }

            systemIO.DirectoryDelete(new PathString(path), true);
        }

        /// <summary>
        /// Deletes a file, trying again for a short while if it is in use. On the Windows CI
        /// runner the database is sometimes still locked just after a test has closed it, with
        /// no process holding it open, and the lock goes away within 100ms.
        /// </summary>
        /// <param name="path">The file to delete</param>
        private static void DeleteFileWithRetry(string path)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    systemIO.FileDelete(new PathString(path));
                    return;
                }
                catch (IOException) when (attempt < 10)
                {
                    // If there is a leaked handled somewhere, flush it
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    System.Threading.Thread.Sleep(100);
                }
            }
        }

        [TearDown]
        public void BasicHelperTearDown()
        {
            memoryTimer.Enabled = false;
            if (savedTempEnvironment != null)
            {
                foreach (var entry in savedTempEnvironment)
                    Environment.SetEnvironmentVariable(entry.Key, entry.Value);
                savedTempEnvironment = null;
            }
            if (TestContext.CurrentContext.Test.MethodName != null)
            {
                // One collection with its finalizers, so a database connection or file handle that the
                // test did not dispose is closed before its files are deleted below.
                // GC.GetTotalMemory(true) is not used for this: it collects until the size is stable,
                // up to 20 times, which took more than a second for every test late in a run.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var me = Process.GetCurrentProcess();
                TestContext.Progress.WriteLine("TearDown {0} {1}MB {2}MB", TestContext.CurrentContext.Test.MethodName, GC.GetTotalMemory(false) / 1000 / 1000, me.WorkingSet64 / 1000 / 1000);
            }
            if (systemIO.DirectoryExists(new PathString(this.DATAFOLDER)))
            {
                DeleteFolderTree(this.DATAFOLDER);
            }
            if (systemIO.DirectoryExists(new PathString(this.TARGETFOLDER)))
            {
                DeleteFolderTree(this.TARGETFOLDER);
            }
            if (systemIO.DirectoryExists(new PathString(this.RESTOREFOLDER)))
            {
                DeleteFolderTree(this.RESTOREFOLDER);
            }
            if (systemIO.FileExists(new PathString(this.DBFILE)))
            {
                DeleteFileWithRetry(this.DBFILE);
            }
            if (systemIO.FileExists(new PathString($"{this.DBFILE}-journal")))
            {
                systemIO.FileDelete(new PathString($"{this.DBFILE}-journal"));
            }
            // Left by a test that interrupts a recreate
            Library.Main.Database.Local.LocalRecreateProgress.Delete(this.DBFILE);
            if (systemIO.FileExists(new PathString(this.LOGFILE)))
            {
                CleanupLogFile(
                    this.LOGFILE,
                    TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Failed,
                    RetainedFailedTestLogs
                );
            }
        }

        internal static string? CleanupLogFile(string logfile, bool retain, int retainedLogCount)
        {
            if (!File.Exists(logfile))
                return null;

            string? archivePath = null;
            try
            {
                if (!retain)
                    return null;

                var archiveSequence = System.Threading.Interlocked.Increment(ref logArchiveSequence);
                archivePath = $"{logfile}.{DateTime.UtcNow:yyyyMMddHHmmssfffffff}.{archiveSequence:D10}.gz";
                using (var source = new FileStream(logfile, FileMode.Open, FileAccess.Read))
                using (var destination = new FileStream(archivePath, FileMode.Create, FileAccess.Write))
                using (var gzip = new GZipStream(destination, CompressionMode.Compress))
                    source.CopyTo(gzip);

                var logDirectory = Path.GetDirectoryName(logfile)
                    ?? throw new InvalidOperationException("The log file has no folder");
                var logPattern = $"{Path.GetFileName(logfile)}.*.gz";
                foreach (var expiredArchive in Directory.GetFiles(logDirectory, logPattern)
                    .OrderByDescending(x => x, StringComparer.Ordinal)
                    .Skip(retainedLogCount))
                    File.Delete(expiredArchive);

                return archivePath;
            }
            finally
            {
                File.Delete(logfile);
            }
        }

        protected virtual Dictionary<string, string?> TestOptions
        {
            get
            {
                var opts = TestUtils.DefaultOptions;
                //opts["blockhash-lookup-memory"] = "0";
                //opts["filehash-lookup-memory"] = "0";
                //opts["metadatahash-lookup-memory"] = "0";
                //opts["disable-filepath-cache"] = "true";

                opts["passphrase"] = "123456";
                opts["debug-output"] = "true";
                opts["log-file-log-level"] = nameof(Library.Logging.LogMessageType.Profiling);
                opts["log-file"] = LOGFILE;
                opts["dblock-size"] = "10mb";
                opts["dbpath"] = DBFILE;
                opts["blocksize"] = "10kb";
                opts["backup-test-samples"] = "0";
#if DEBUG
                // The "unittest-mode" option only exists in DEBUG builds,
                // passing it to a release build causes an unsupported option warning
                opts["unittest-mode"] = "true";
#endif
                opts["allow-sleep"] = "true";
                opts["snapshot-policy"] = "Off";

                // With the default of 10s, a test that runs out of retries waits for 50 seconds
                opts["retry-delay"] = "1s";

                return opts;
            }
        }

        /// <summary>
        /// Alternative to System.IO.Compression.ZipFile.ExtractToDirectory()
        /// that handles long paths.
        /// </summary>
        protected static void ZipFileExtractToDirectory(string sourceArchiveFileName, string destinationDirectoryName)
        {
            if (OperatingSystem.IsWindows())
            {
                // Handle long paths under Windows by extracting to a
                // temporary file and moving the resulting file to the
                // actual destination using functions that support
                // long paths.
                using (var archive = ZipFile.OpenRead(sourceArchiveFileName))
                {
                    foreach (var entry in archive.Entries)
                    {
                        // By the ZIP spec, directories end in a forward slash
                        var isDirectory = entry.FullName.EndsWith("/");
                        var destination =
                            systemIO.PathGetFullPath(systemIO.PathCombine(destinationDirectoryName, entry.FullName));
                        if (isDirectory)
                        {
                            systemIO.DirectoryCreate(new PathString(destination));
                        }
                        else
                        {
                            // Not every directory is recorded separately,
                            // so create directories if needed
                            // destination is a full path below destinationDirectoryName, so it has a folder
                            systemIO.DirectoryCreate(new PathString(systemIO.PathGetDirectoryName(destination)!));
                            // Extract file to temporary file, then move to
                            // the (possibly) long path destination
                            var tempFile = Path.GetTempFileName();
                            try
                            {
                                entry.ExtractToFile(tempFile, true);
                                systemIO.FileMove(new PathString(tempFile), new PathString(destination));
                            }
                            finally
                            {
                                if (systemIO.FileExists(new PathString(tempFile)))
                                {
                                    systemIO.FileDelete(new PathString(tempFile));
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                ZipFile.ExtractToDirectory(sourceArchiveFileName, destinationDirectoryName);
            }
        }
    }
}

