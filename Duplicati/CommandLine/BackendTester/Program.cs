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
using System.Diagnostics;
using System.Text;
using Duplicati.Library.Interface;
using System.Linq;
using System.Globalization;
using System.Threading;
using Duplicati.Library.Utility;
using Duplicati.StreamUtil;
using System.Threading.Tasks;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.CommandLine.BackendTester
{
    public class Program
    {
        class TempFile
        {
            public readonly string remotefilename;
            public readonly string localfilename;
            public readonly byte[] hash;
            public readonly long length;

            public TempFile(string remotefilename, string localfilename, byte[] hash, long length)
            {
                this.remotefilename = remotefilename;
                this.localfilename = localfilename;
                this.hash = hash;
                this.length = length;
            }
        }

        private const string ValidFilenameChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ123456789";
        private const string ExtendedChars = "-_',=)(&%$#@! +";

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        public static int Main(string[] _args)
        {
            try
            {
                Library.AutoUpdater.PreloadSettingsLoader.ConfigurePreloadSettings(ref _args, Library.AutoUpdater.PackageHelper.NamedExecutable.BackendTester);

                if (_args.Length == 1)
                {
                    try
                    {
                        var p = Environment.ExpandEnvironmentVariables(_args[0]);
                        if (System.IO.File.Exists(p))
                            _args = (from x in System.IO.File.ReadLines(p)
                                     where !string.IsNullOrWhiteSpace(x) && !x.Trim().StartsWith("#", StringComparison.Ordinal)
                                     select x.Trim()
                            ).ToArray();
                    }
                    catch
                    {
                    }
                }

                List<string> args = new List<string>(_args);
                Dictionary<string, string?> options = Library.Utility.CommandLineParser.ExtractOptions(args);

                // An AuthID is only sent to the built-in OAuth servers and the ones listed in the option
                Library.Utility.OAuthServerAllowList.RestrictFromOptions(options);

                if (args.Count != 1 || HelpOptionExtensions.IsArgumentAnyHelpString(args))
                {
                    Console.WriteLine("Usage: <protocol>://<username>:<password>@<path>");
                    Console.WriteLine("Example: ftp://user:pass@server/folder");
                    Console.WriteLine();
                    Console.WriteLine($"Supported backends: {string.Join(",", Duplicati.Library.DynamicLoader.BackendLoader.Keys)}");

                    Console.WriteLine();
                    List<string> lines = new List<string>();
                    foreach (Library.Interface.ICommandLineArgument arg in SupportedCommands)
                        Library.Interface.CommandLineArgument.PrintArgument(lines, arg);

                    foreach (string s in lines)
                        Console.WriteLine(s);

                    return 0;
                }

                if (options.TryGetValue("tempdir", out var tempdir) && !string.IsNullOrEmpty(tempdir))
                    Library.Utility.SystemContextSettings.DefaultTempPath = tempdir;

                using var SystemSettings = Duplicati.Library.Utility.SystemContextSettings.StartSession();

                if (!options.ContainsKey("auth_password") && !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("AUTH_PASSWORD")))
                    options["auth_password"] = System.Environment.GetEnvironmentVariable("AUTH_PASSWORD");

                if (!options.ContainsKey("auth_username") && !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("AUTH_USERNAME")))
                    options["auth_username"] = System.Environment.GetEnvironmentVariable("AUTH_USERNAME");

                int reruns = 5;
                if (options.ContainsKey("reruns"))
                    reruns = int.Parse(options["reruns"] ?? "");

                for (int i = 0; i < reruns; i++)
                {
                    Console.WriteLine($"{DateTime.Now.ToShortDateString()} {DateTime.Now.ToLongTimeString()}");
                    Console.WriteLine($"{LogTimeStamp}Starting run no {i}");
                    if (!Run(args, options, i == 0))
                        return 1;
                }
                Console.WriteLine($"{LogTimeStamp}Unittest complete!");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{LogTimeStamp}Unittest failed: {ex}");
            }

            return 1;
        }

        static bool Run(List<string> args, Dictionary<string, string?> options, bool first)
        {
            bool failAfterFinished = false;
            var backend = Library.DynamicLoader.BackendLoader.GetBackend(args[0], options);
            if (backend == null)
            {
                Console.WriteLine("Unsupported backend");
                Console.WriteLine();
                Console.WriteLine($"Supported backends: {string.Join(",", Duplicati.Library.DynamicLoader.BackendLoader.Keys)}");
                return false;
            }

            var allowedChars = ValidFilenameChars;
            if (options.ContainsKey("extended-chars"))
            {
                allowedChars += String.IsNullOrEmpty(options["extended-chars"]) ? ExtendedChars : options["extended-chars"];
            }

            var autoCreateFolders = Library.Utility.Utility.ParseBoolOption(options, "auto-create-folder");
            var retries = 0;
            if (options.ContainsKey("failure-retries"))
                retries = int.Parse(options["failure-retries"] ?? "");

            var verificationRetries = DefaultVerificationRetries;
            if (options.ContainsKey("verification-retries"))
                verificationRetries = int.Parse(options["verification-retries"] ?? "");

            options.TryGetValue("enable-module", out var enabledModulesValue);
            options.TryGetValue("disable-module", out var disabledModulesValue);
            var enabledModules = enabledModulesValue == null ? new string[0] : enabledModulesValue.ToLower(CultureInfo.InvariantCulture).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var disabledModules = disabledModulesValue == null ? new string[0] : disabledModulesValue.ToLower(CultureInfo.InvariantCulture).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var loadedModules = new List<IGenericModule>();
            foreach (var m in Library.DynamicLoader.GenericLoader.Modules)
                if (!disabledModules.Contains(m.Key, StringComparer.OrdinalIgnoreCase) && (m.LoadAsDefault || enabledModules.Contains(m.Key, StringComparer.OrdinalIgnoreCase)))
                {
                    m.Configure(options);
                    loadedModules.Add(m);
                }

            try
            {
                IEnumerable<Library.Interface.IFileEntry>? curlist = null;
                try
                {
                    Retry(() => backend.TestAsync(true, CancellationToken.None), retries).Await();
                    curlist = Retry(() => backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList(), retries);
                }
                catch (FolderMissingException)
                {
                    if (autoCreateFolders)
                    {
                        try
                        {
                            Retry(() => backend.CreateFolderAsync(CancellationToken.None), retries).Await();
                            curlist = Retry(() => backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList(), retries);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"{LogTimeStamp}Autocreate folder failed with message: {ex.Message}");
                        }
                    }

                    if (curlist == null)
                        throw;
                }

                var present = curlist.Where(x => !x.IsFolder).Select(x => x.Name).ToList();

                if (present.Count > 0 && first && Library.Utility.Utility.ParseBoolOption(options, "auto-clean"))
                {
                    if (Library.Utility.Utility.ParseBoolOption(options, "force"))
                        foreach (var name in present)
                        {
                            Console.WriteLine($"{LogTimeStamp}Auto clean, removing file: {name}");
                            DeleteListedFileAsync(backend, name, retries).Await();
                        }
                    else
                        Console.WriteLine("Specify the --force flag to actually delete files");
                }

                // Testing the destination writes and removes a file of its own, and the
                // listing can lag behind that, so the folder is read again before the
                // run is abandoned over what it reported the first time.
                if (present.Count > 0)
                {
                    var leftovers = ListAfterRemovingTestFiles(backend, retries, verificationRetries);
                    if (leftovers.Count > 0)
                    {
                        var filenames = leftovers.Take(10).ToList();
                        Console.WriteLine($"{LogTimeStamp}*** Remote folder contains {leftovers.Count} file(s), aborting");
                        Console.WriteLine($"{LogTimeStamp}*** First {filenames.Count} file(s): {Environment.NewLine}{string.Join(Environment.NewLine, filenames)}");
                        if (leftovers.Count > filenames.Count)
                            Console.WriteLine($"{LogTimeStamp}*** ... and {leftovers.Count - filenames.Count} more file(s)");
                        return false;
                    }
                }


                var number_of_files = 10;
                var min_file_size = 1024;
                var max_file_size = 1024 * 1024 * 50;
                var min_filename_size = 5;
                var max_filename_size = 80;
                var disableStreaming = Library.Utility.Utility.ParseBoolOption(options, "disable-streaming-transfers");
                var skipOverwriteTest = Library.Utility.Utility.ParseBoolOption(options, "skip-overwrite-test");
                var trimFilenameSpaces = Library.Utility.Utility.ParseBoolOption(options, "trim-filename-spaces");
                var waitAfterUpload = TimeSpan.Zero;
                var waitAfterDelete = TimeSpan.Zero;
                var useStreaming = backend.GetCapabilityAsync<IStreamingBackend>(CancellationToken.None).Await() is { } streamingBackend && streamingBackend.SupportsStreaming && !disableStreaming;

                var throttleUpload = 0L;
                if (options.TryGetValue("throttle-upload", out var throttleUploadString))
                {
                    if (!useStreaming)
                        Console.WriteLine($"{LogTimeStamp}Warning: Throttling is only supported in this tool on streaming backends");

                    throttleUpload = Duplicati.Library.Utility.Sizeparser.ParseSize(throttleUploadString, "kb");
                }

                var throttleDownload = 0L;
                if (options.TryGetValue("throttle-download", out var throttleDownloadString))
                {
                    if (!useStreaming)
                        Console.WriteLine($"{LogTimeStamp}Warning: Throttling is only supported in this tool on streaming backends");

                    throttleDownload = Duplicati.Library.Utility.Sizeparser.ParseSize(throttleDownloadString, "kb");
                }

                int readWriteTimeout = (Environment.GetEnvironmentVariable("READ_WRITE_TIMEOUT_SECONDS") is { } timeout
                                        && int.TryParse(timeout, out var seconds)
                                        && seconds == -1)
                    ? Timeout.Infinite
                    : Environment.GetEnvironmentVariable("READ_WRITE_TIMEOUT_SECONDS") is { } timeoutRetry
                      && int.TryParse(timeoutRetry, out var secondsRetry)
                        ? (int)TimeSpan.FromSeconds(secondsRetry).TotalMilliseconds
                        : (int)TimeSpan.FromSeconds(60).TotalMilliseconds;

                // Allow overriding the timeout for the backend here, even if timeouts are disabled
                if (options.TryGetValue("read-write-timeout", out var readWriteTimeoutString))
                    readWriteTimeout = (int)Timeparser.ParseTimeSpan(readWriteTimeoutString).TotalMilliseconds;

                if (readWriteTimeout <= 0)
                    readWriteTimeout = Timeout.Infinite;

                Console.WriteLine($"{LogTimeStamp}Read Write Timeout set to {(readWriteTimeout == Timeout.Infinite ? "infinite" : readWriteTimeout + " ms")}");

                if (options.ContainsKey("number-of-files"))
                    number_of_files = int.Parse(options["number-of-files"] ?? "");
                if (options.ContainsKey("min-file-size"))
                    min_file_size = (int)Duplicati.Library.Utility.Sizeparser.ParseSize(options["min-file-size"], "mb");
                if (options.ContainsKey("max-file-size"))
                    max_file_size = (int)Duplicati.Library.Utility.Sizeparser.ParseSize(options["max-file-size"], "mb");

                if (options.ContainsKey("min-filename-length"))
                    min_filename_size = int.Parse(options["min-filename-length"] ?? "");
                if (options.ContainsKey("max-filename-length"))
                    max_filename_size = int.Parse(options["max-filename-length"] ?? "");

                if (options.ContainsKey("wait-after-upload"))
                    waitAfterUpload = Timeparser.ParseTimeSpan(options["wait-after-upload"]);
                if (options.ContainsKey("wait-after-delete"))
                    waitAfterDelete = Timeparser.ParseTimeSpan(options["wait-after-delete"]);

                var rnd = new Random();
                var sha = System.Security.Cryptography.SHA256.Create();

                //Create random files
                using (var tf = new Duplicati.Library.Utility.TempFolder())
                {
                    var files = new List<TempFile>();
                    for (int i = 0; i < number_of_files; i++)
                    {
                        var filename = CreateRandomRemoteFileName(min_filename_size, max_filename_size, allowedChars, trimFilenameSpaces, rnd);

                        var localfilename = CreateRandomFile(tf, i, min_file_size, max_file_size, rnd);

                        //Calculate local hash and length
                        using (var fs = new System.IO.FileStream(localfilename, System.IO.FileMode.Open, System.IO.FileAccess.Read))
                            files.Add(new TempFile(filename, localfilename, sha.ComputeHash(fs), fs.Length));
                    }

                    byte[]? dummyFileHash = null;
                    if (!skipOverwriteTest)
                    {
                        Console.WriteLine($"{LogTimeStamp}Uploading wrong files ...");
                        using (var dummy = Library.Utility.TempFile.WrapExistingFile(CreateRandomFile(tf, files.Count, 1024, 2048, rnd)))
                        {
                            using (var fs = new System.IO.FileStream(dummy, System.IO.FileMode.Open, System.IO.FileAccess.Read))
                                dummyFileHash = sha.ComputeHash(fs);

                            //Upload a dummy file for entry 0 and the last one, they will be replaced by the real files afterwards
                            //We upload entry 0 twice just to try to freak any internal cache list
                            Retry(() => Uploadfile(dummy, 0, files[0].remotefilename, backend, disableStreaming, throttleUpload, readWriteTimeout, false), retries);
                            Retry(() => Uploadfile(dummy, 0, files[0].remotefilename, backend, disableStreaming, throttleUpload, readWriteTimeout, false), retries);
                            Retry(() => Uploadfile(dummy, files.Count - 1, files[files.Count - 1].remotefilename, backend, disableStreaming, throttleUpload, readWriteTimeout, false), retries);
                        }

                    }

                    Console.WriteLine($"{LogTimeStamp}Uploading files ...");

                    // The files are uploaded from a stream that cannot seek, except the last one,
                    // which is uploaded from a seekable stream as a backup does it, to report
                    // if the backend reads the source more than once
                    for (int i = 0; i < files.Count; i++)
                        Retry(() => Uploadfile(files[i].localfilename, i, files[i].remotefilename, backend, disableStreaming, throttleUpload, readWriteTimeout, i == files.Count - 1), retries);

                    TempFile? originalRenamedFile = null;
                    string? renamedFileNewName = null;
                    if (backend.GetCapabilityAsync<IRenameEnabledBackend>(CancellationToken.None).Await() is { } renameEnabledBackend)
                    {
                        // Rename the second file in the list, if there are more than one. If not, just do the first one.
                        int renameIndex = files.Count > 1 ? 1 : 0;
                        originalRenamedFile = files[renameIndex];

                        renamedFileNewName = CreateRandomRemoteFileName(min_filename_size, max_filename_size, allowedChars, trimFilenameSpaces, rnd);

                        Console.WriteLine($"{LogTimeStamp}Renaming file {renameIndex} from {originalRenamedFile.remotefilename} to {renamedFileNewName}");

                        Retry(() => renameEnabledBackend.RenameAsync(originalRenamedFile.remotefilename, renamedFileNewName, CancellationToken.None), retries).Await();
                        files[renameIndex] = new TempFile(renamedFileNewName, originalRenamedFile.localfilename, originalRenamedFile.hash, originalRenamedFile.length);
                    }

                    if (waitAfterUpload > TimeSpan.Zero)
                    {
                        Console.WriteLine($"{LogTimeStamp}Waiting {waitAfterUpload} after upload");
                        Thread.Sleep(waitAfterUpload);
                    }

                    Console.WriteLine($"{LogTimeStamp}Verifying file list ...");

                    // The listing can lag behind the operations that were just performed, so a
                    // mismatch is re-checked a number of times before it is reported as a problem.
                    var expectedFiles = files.Select(x => (x.remotefilename, x.length)).ToList();
                    List<string> listProblems;
                    for (var attempt = 0; ; attempt++)
                    {
                        curlist = Retry(() => backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList(), retries);
                        listProblems = VerifyFileList(curlist, expectedFiles, originalRenamedFile?.remotefilename, renamedFileNewName);
                        if (listProblems.Count == 0 || attempt >= verificationRetries)
                            break;

                        var delay = Utility.GetRetryDelay(TimeSpan.FromSeconds(1), attempt + 1, true);
                        Console.WriteLine($"{LogTimeStamp}File listing does not match yet ({listProblems.Count} problem(s)), re-checking in {delay.TotalMilliseconds} ms");
                        Thread.Sleep(delay);
                    }

                    foreach (var problem in listProblems)
                    {
                        failAfterFinished = true;
                        Console.WriteLine($"{LogTimeStamp}*** {problem}");
                    }

                    Console.WriteLine($"{LogTimeStamp}Downloading files");

                    for (int i = 0; i < files.Count; i++)
                    {
                        using (var cf = new Duplicati.Library.Utility.TempFile())
                        {
                            Exception? DownloadFile()
                            {
                                Exception? e = null;
                                Console.Write($"{LogTimeStamp}Downloading file {i} ... ");

                                var sw = Stopwatch.StartNew();
                                var throttleManager = new ThrottleManager() { Limit = throttleDownload };

                                try
                                {
                                    Retry(async () =>
                                    {
                                        if (await backend.GetCapabilityAsync<IStreamingBackend>(CancellationToken.None).ConfigureAwait(false) is { } streamingBackend && streamingBackend.SupportsStreaming && !disableStreaming)
                                        {
                                            using (var fs = new System.IO.FileStream(cf, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None))
                                            using (var timeoutStream = new TimeoutObservingStream(fs) { WriteTimeout = readWriteTimeout })
                                            using (var ts = new ThrottleEnabledStream(timeoutStream, throttleManager))
                                            using (var nss = new NonSeekableStream(ts))
                                                await streamingBackend.GetAsync(files[i].remotefilename, nss, timeoutStream.TimeoutToken);
                                        }
                                        else
                                            await backend.GetAsync(files[i].remotefilename, cf, CancellationToken.None);
                                    }, retries).Await();

                                    e = null;
                                }
                                catch (Exception ex)
                                {
                                    e = ex;
                                }

                                sw.Stop();

                                if (e != null)
                                {
                                    failAfterFinished = true;
                                    Console.WriteLine($"{LogTimeStamp}failed\n*** Error: {e} after {sw.ElapsedMilliseconds} ms");
                                }
                                else
                                    Console.WriteLine($" done in {sw.ElapsedMilliseconds} ms (~{Utility.FormatSizeString(files[i].length / sw.Elapsed.TotalSeconds)}/s)");

                                return e;
                            }

                            switch (DownloadUntilNotDummyFile(DownloadFile, cf, sha, files[i].hash, dummyFileHash, verificationRetries))
                            {
                                case DownloadedContent.DummyFile:
                                    failAfterFinished = true;
                                    Console.WriteLine($"{LogTimeStamp}failed\n*** Downloaded file was the dummy file");
                                    break;
                                case DownloadedContent.Corrupt:
                                    failAfterFinished = true;
                                    Console.WriteLine($"{LogTimeStamp}failed\n*** Downloaded file was corrupt");
                                    break;
                                default:
                                    Console.WriteLine("done");
                                    break;
                            }
                        }
                    }

                    Console.WriteLine($"{LogTimeStamp}Deleting files...");

                    foreach (var (name, error) in DeleteTestFiles(backend, files.Select(x => x.remotefilename), retries))
                    {
                        failAfterFinished = true;
                        Console.WriteLine($"{LogTimeStamp}*** Failed to delete file {name}, message: {error}");
                    }

                    if (waitAfterDelete > TimeSpan.Zero)
                    {
                        Console.WriteLine($"{LogTimeStamp}Waiting {waitAfterDelete} after delete");
                        Thread.Sleep(waitAfterDelete);
                    }

                    // As with the upload verification, the listing can lag behind the deletes
                    foreach (var name in ListUntilFolderIsEmpty(backend, retries, verificationRetries))
                    {
                        failAfterFinished = true;
                        Console.WriteLine($"{LogTimeStamp}*** Remote folder contains {name} after cleanup");
                    }

                    // Test some error cases
                    Console.WriteLine($"{LogTimeStamp}Checking retrieval of non-existent file...");
                    var caughtExpectedException = false;
                    try
                    {
                        using (var tempFile = new Duplicati.Library.Utility.TempFile())
                        {
                            backend.GetAsync($"NonExistentFile-{Guid.NewGuid()}", tempFile.Name, CancellationToken.None).Await();
                        }
                    }
                    catch (FileMissingException)
                    {
                        Console.WriteLine($"{LogTimeStamp}Caught expected FileMissingException");
                        caughtExpectedException = true;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"{LogTimeStamp}*** Retrieval of non-existent file failed: {ex}");
                    }

                    if (!caughtExpectedException)
                    {
                        failAfterFinished = true;
                        Console.WriteLine($"{LogTimeStamp}*** Retrieval of non-existent file should have failed with FileMissingException");
                    }
                }

                // Test quota retrieval
                if (backend.GetCapabilityAsync<IQuotaEnabledBackend>(CancellationToken.None).Await() is { } quotaEnabledBackend)
                {
                    Console.WriteLine($"{LogTimeStamp}Checking quota...");
                    IQuotaInfo? quota = null;
                    bool noException;
                    try
                    {
                        quota = Retry(() => quotaEnabledBackend.GetQuotaInfoAsync(CancellationToken.None), retries).Await();
                        noException = true;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"{LogTimeStamp}*** Checking quota information failed: {ex}");
                        noException = false;
                    }

                    if (noException)
                    {
                        if (quota != null)
                        {
                            Console.WriteLine($"{LogTimeStamp}Free Space:  {Library.Utility.Utility.FormatSizeString(quota.FreeQuotaSpace)}");
                            Console.WriteLine($"{LogTimeStamp}Total Space: {Library.Utility.Utility.FormatSizeString(quota.TotalQuotaSpace)}");
                        }
                        else
                        {
                            Console.WriteLine($"{LogTimeStamp}Unable to retrieve quota information");
                        }
                    }
                }

                // Test DNSName lookup
                Console.WriteLine($"{LogTimeStamp}Checking DNS names used by this backend...");
                try
                {
                    var dnsNames = Retry(() => backend.GetDNSNamesAsync(CancellationToken.None), retries).Await();
                    if (dnsNames != null)
                    {
                        foreach (string dnsName in dnsNames)
                        {
                            Console.WriteLine(dnsName);
                        }
                    }
                    else
                    {
                        Console.WriteLine($"{LogTimeStamp}No DNS names reported");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{LogTimeStamp}*** Checking DNSName failed: {ex}");
                }
            }
            finally
            {
                foreach (var m in loadedModules)
                    if (m is IDisposable disposable)
                        disposable.Dispose();
            }

            return !failAfterFinished;
        }

        private static void Uploadfile(string localfilename, int i, string remotefilename, IBackend backend, bool disableStreaming, long throttle, int readWriteTimeout, bool trackSourceReads)
        {
            var filesize = new System.IO.FileInfo(localfilename).Length;
            Console.Write($"{LogTimeStamp}Uploading file {i}, {Utility.FormatSizeString(filesize)} ... ");

            var sw = Stopwatch.StartNew();
            var throttleManager = new ThrottleManager() { Limit = throttle };
            string? sourceReads = null;

            try
            {
                if (backend.GetCapabilityAsync<IStreamingBackend>(CancellationToken.None).Await() is { } streamingBackend && streamingBackend.SupportsStreaming && !disableStreaming)
                {
                    using (var fs = new System.IO.FileStream(localfilename, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read))
                    using (var timeoutStream = new TimeoutObservingStream(fs) { ReadTimeout = readWriteTimeout })
                    using (var ts = new ThrottleEnabledStream(timeoutStream, throttleManager))
                    {
                        if (trackSourceReads)
                        {
                            using (var rts = new ReadTrackingStream(ts))
                            {
                                streamingBackend.PutAsync(remotefilename, rts, timeoutStream.TimeoutToken).Await();
                                sourceReads = ReadTrackingStream.Describe(filesize, rts.BytesRead, rts.Rewinds);
                            }
                        }
                        else
                        {
                            using (var nss = new NonSeekableStream(ts))
                                streamingBackend.PutAsync(remotefilename, nss, timeoutStream.TimeoutToken).Await();
                        }
                    }
                }
                else
                    backend.PutAsync(remotefilename, localfilename, CancellationToken.None).Await();

                sw.Stop();
                Console.WriteLine($" done! in {sw.ElapsedMilliseconds} ms (~{Utility.FormatSizeString(filesize / sw.Elapsed.TotalSeconds)}/s)");
                if (sourceReads != null)
                    Console.WriteLine($"{LogTimeStamp}Source of file {i} was {sourceReads}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Console.WriteLine($"{LogTimeStamp}Failed to upload file {i}, error message: {ex}, remote name: {remotefilename} after {sw.ElapsedMilliseconds} ms");
                var e = ex;
                while (e.InnerException != null)
                {
                    e = e.InnerException;
                    Console.WriteLine($"{LogTimeStamp}  Inner exception: {e}");
                }

                throw;
            }
        }

        private static string CreateRandomRemoteFileName(int min_filename_size, int max_filename_size, string allowedChars, bool trimFilenameSpaces, Random rnd)
        {
            StringBuilder filenameBuilder = new StringBuilder();
            int filenamelen = rnd.Next(min_filename_size, max_filename_size);
            for (int j = 0; j < filenamelen; j++)
                filenameBuilder.Append(allowedChars[rnd.Next(0, allowedChars.Length)]);

            string filename = filenameBuilder.ToString();
            if (trimFilenameSpaces)
                filename = filename.Trim();

            return filename;
        }

        private static string CreateRandomFile(Library.Utility.TempFolder tf, int i, int min_file_size, int max_file_size, Random rnd)
        {
            Console.Write($"{LogTimeStamp}Generating file {i}");
            string filename = System.IO.Path.Combine(tf, i.ToString());
            using (System.IO.FileStream fs = new System.IO.FileStream(filename, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write))
            {
                //Random size
                byte[] buf = new byte[1024];
                int size = rnd.Next(min_file_size, max_file_size);

                Console.WriteLine($" ({Duplicati.Library.Utility.Utility.FormatSizeString(size)})");

                while (size > 0)
                {
                    rnd.NextBytes(buf);
                    fs.Write(buf, 0, Math.Min(buf.Length, size));
                    size -= buf.Length;
                }
            }

            return filename;
        }

        /// <summary>
        /// Deletes a file that was reported by the listing, accepting that it may already be gone
        /// </summary>
        /// <param name="backend">The backend to delete from</param>
        /// <param name="remotename">The name of the file to delete</param>
        /// <param name="retries">The number of attempts to make</param>
        /// <returns>An awaitable task</returns>
        internal static Task DeleteListedFileAsync(IBackend backend, string remotename, int retries)
            => Retry(async () =>
            {
                try
                {
                    await backend.DeleteAsync(remotename, CancellationToken.None);
                }
                catch (FileMissingException)
                {
                    // A listing can report a file that was just deleted, and removing
                    // it is what this was for, so the file being gone is the result
                    Console.WriteLine($"{LogTimeStamp}File was already gone: {remotename}");
                }
            }, retries);

        /// <summary>
        /// What a downloaded file holds, compared with the files that were uploaded under its name
        /// </summary>
        internal enum DownloadedContent
        {
            /// <summary>The file that was uploaded last</summary>
            Expected,
            /// <summary>The dummy file that the expected file replaced</summary>
            DummyFile,
            /// <summary>Neither of the uploaded files</summary>
            Corrupt
        }

        /// <summary>
        /// Tells which of the uploaded files a downloaded file is, by its hash
        /// </summary>
        /// <param name="filename">The downloaded file</param>
        /// <param name="sha">The hash algorithm the uploaded files were hashed with</param>
        /// <param name="expectedHash">The hash of the file that was uploaded last</param>
        /// <param name="dummyFileHash">The hash of the dummy file it replaced, or null if there was none</param>
        /// <returns>What the downloaded file holds</returns>
        internal static DownloadedContent CompareDownloadedFile(string filename, System.Security.Cryptography.HashAlgorithm sha, byte[] expectedHash, byte[]? dummyFileHash)
        {
            // The hash is computed once; the stream is at its end afterwards
            byte[] hash;
            using (var fs = new System.IO.FileStream(filename, System.IO.FileMode.Open, System.IO.FileAccess.Read))
                hash = sha.ComputeHash(fs);

            if (hash.AsSpan().SequenceEqual(expectedHash))
                return DownloadedContent.Expected;
            if (dummyFileHash != null && hash.AsSpan().SequenceEqual(dummyFileHash))
                return DownloadedContent.DummyFile;
            return DownloadedContent.Corrupt;
        }

        /// <summary>
        /// Downloads a file until it is no longer the dummy file it replaced, or the attempts run out.
        /// A backend can serve the old content of an overwritten file for a while, so the dummy file
        /// is downloaded again before that is treated as a problem. Any other content is reported at once.
        /// </summary>
        /// <param name="download">Downloads the file and returns the error it failed with, or null</param>
        /// <param name="filename">The file the download writes to</param>
        /// <param name="sha">The hash algorithm the uploaded files were hashed with</param>
        /// <param name="expectedHash">The hash of the file that was uploaded last</param>
        /// <param name="dummyFileHash">The hash of the dummy file it replaced, or null if there was none</param>
        /// <param name="verificationRetries">The number of times to download the file again</param>
        /// <returns>What the last download held</returns>
        internal static DownloadedContent DownloadUntilNotDummyFile(Func<Exception?> download, string filename, System.Security.Cryptography.HashAlgorithm sha, byte[] expectedHash, byte[]? dummyFileHash, int verificationRetries)
        {
            for (var attempt = 0; ; attempt++)
            {
                var error = download();
                Console.Write($"{LogTimeStamp}Checking hash ... ");
                var content = CompareDownloadedFile(filename, sha, expectedHash, dummyFileHash);
                if (content != DownloadedContent.DummyFile || error != null || attempt >= verificationRetries)
                    return content;

                var delay = Utility.GetRetryDelay(TimeSpan.FromSeconds(1), attempt + 1, true);
                Console.WriteLine($"{LogTimeStamp}the dummy file was returned, downloading again in {delay.TotalMilliseconds} ms");
                Thread.Sleep(delay);
            }
        }

        /// <summary>
        /// Reads the remote folder until it reports no files, or the attempts run out.
        /// A listing can lag behind the operations that were just performed, so a folder
        /// that still looks occupied is read again before that is treated as a problem.
        /// </summary>
        /// <param name="backend">The backend to read</param>
        /// <param name="retries">The number of attempts to make per listing</param>
        /// <param name="verificationRetries">The number of times to read the folder again</param>
        /// <returns>The names of the files the folder still holds</returns>
        internal static List<string> ListUntilFolderIsEmpty(IBackend backend, int retries, int verificationRetries)
        {
            for (var attempt = 0; ; attempt++)
            {
                var leftovers = Retry(() => backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList(), retries)
                    .Where(x => !x.IsFolder).Select(x => x.Name).ToList();

                if (leftovers.Count == 0 || attempt >= verificationRetries)
                    return leftovers;

                var delay = Utility.GetRetryDelay(TimeSpan.FromSeconds(1), attempt + 1, true);
                Console.WriteLine($"{LogTimeStamp}Remote folder is not empty yet ({leftovers.Count} file(s)), re-checking in {delay.TotalMilliseconds} ms");
                Thread.Sleep(delay);
            }
        }

        /// <summary>
        /// Reads the remote folder like <see cref="ListUntilFolderIsEmpty"/>, and removes the
        /// test files it still holds. Each test of the destination writes a file with a name
        /// of its own, so a test that failed and was retried leaves the file of the failed try.
        /// </summary>
        /// <param name="backend">The backend to read</param>
        /// <param name="retries">The number of attempts to make per operation</param>
        /// <param name="verificationRetries">The number of times to read the folder again</param>
        /// <returns>The names of the files the folder still holds</returns>
        internal static List<string> ListAfterRemovingTestFiles(IBackend backend, int retries, int verificationRetries)
        {
            var leftovers = ListUntilFolderIsEmpty(backend, retries, verificationRetries);
            var testFiles = leftovers.Where(BackendExtensions.IsTestFileName).ToList();
            if (testFiles.Count == 0)
                return leftovers;

            foreach (var name in testFiles)
            {
                Console.WriteLine($"{LogTimeStamp}Removing test file left by an earlier attempt: {name}");
                DeleteListedFileAsync(backend, name, retries).Await();
            }

            return ListUntilFolderIsEmpty(backend, retries, verificationRetries);
        }

        /// <summary>
        /// Removes the files the run created, and reports the ones that would not go away
        /// </summary>
        /// <param name="backend">The backend to delete from</param>
        /// <param name="remotenames">The names to remove, in the order they were created</param>
        /// <param name="retries">The number of attempts to make per file</param>
        /// <returns>The names that could not be removed, with the reason</returns>
        internal static List<(string RemoteName, Exception Error)> DeleteTestFiles(IBackend backend, IEnumerable<string> remotenames, int retries)
        {
            var failures = new List<(string, Exception)>();
            var i = 0;

            foreach (var remotename in remotenames)
            {
                try
                {
                    Console.WriteLine($"{LogTimeStamp}Deleting file {i}");
                    DeleteListedFileAsync(backend, remotename, retries).Await();
                }
                catch (Exception ex)
                {
                    // One file that will not go away does not stop the rest from being tried
                    failures.Add((remotename, ex));
                }

                i++;
            }

            return failures;
        }

        /// <summary>
        /// How long to wait after a rate limit that does not say when to try again.
        /// Limits such as Google's are counted per minute, so a wait of a few seconds
        /// runs into the same limit again
        /// </summary>
        internal static readonly TimeSpan RateLimitDelay = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Gets the delay before the next attempt of a failed operation
        /// </summary>
        /// <param name="ex">The exception the attempt failed with</param>
        /// <param name="attempt">The number of the attempt that failed, starting at 1</param>
        /// <param name="now">The current time, used for a Retry-After date</param>
        /// <returns>The delay before the next attempt</returns>
        internal static TimeSpan GetRetryDelay(Exception ex, int attempt, DateTimeOffset now)
        {
            var delay = Utility.GetRetryDelay(TimeSpan.FromSeconds(1), attempt, true);
            var rateLimit = ExceptionExtensions.FindRateLimit(ex);
            if (rateLimit == null)
                return delay;

            var wait = Utility.GetRetryAfterDelay(rateLimit.RetryAfter, now) ?? RateLimitDelay;

            return wait > delay ? wait : delay;
        }

        private static async Task<T> Retry<T>(Func<Task<T>> action, int retries)
        {
            var total = retries;
            while (true)
            {
                retries--;
                try
                {
                    return await action();
                }
                catch (Exception ex)
                {
                    if (retries <= 0)
                        throw;

                    var delay = GetRetryDelay(ex, total - retries, DateTimeOffset.UtcNow);
                    Console.WriteLine($"{LogTimeStamp}Operation failed with exception ({ex.GetType().Name}: {ex.Message}), {retries} retries left, delaying retry for {delay.TotalMilliseconds} ms");
                    await Task.Delay(delay);

                    Console.WriteLine($"{LogTimeStamp}Retrying after error, {retries} retries left");
                }
            }
        }

        private static async Task Retry(Func<Task> action, int retries)
            => await Retry(async () => { await action(); return true; }, retries);

        private static void Retry(Action action, int retries)
            => Retry(() => { action(); return true; }, retries);

        private static T Retry<T>(Func<T> action, int retries)
            => Retry(() => Task.FromResult(action()), retries).Result;

        /// <summary>
        /// Compares the file listing reported by the backend with the files that were uploaded.
        /// </summary>
        /// <param name="remoteList">The listing reported by the backend.</param>
        /// <param name="expected">The files that are expected to be present, in upload order.</param>
        /// <param name="renamedFrom">The name a file was renamed away from, or null if no rename was performed.</param>
        /// <param name="renamedTo">The name the file was renamed to, or null if no rename was performed.</param>
        /// <returns>One message for each problem found; empty if the listing matches what was uploaded.</returns>
        internal static List<string> VerifyFileList(IEnumerable<IFileEntry> remoteList, IReadOnlyList<(string Name, long Length)> expected, string? renamedFrom, string? renamedTo)
        {
            var problems = new List<string>();
            var found = new bool[expected.Count];

            foreach (var fe in remoteList)
            {
                if (fe.IsFolder)
                    continue;

                var matched = false;
                for (var i = 0; i < expected.Count; i++)
                {
                    if (expected[i].Name != fe.Name)
                        continue;

                    if (found[i])
                        problems.Add($"File {i}) with name {expected[i].Name} was found more than once");
                    matched = true;
                    found[i] = true;

                    // A size of zero means the backend does not report sizes, so it cannot be compared
                    if (fe.Size > 0 && expected[i].Length != fe.Size)
                        problems.Add($"File {i} with name {expected[i].Name} has size {expected[i].Length} but the size was reported as {fe.Size}");

                    break;
                }

                if (!matched)
                    if (renamedFrom != null && renamedTo != null && renamedFrom == fe.Name)
                        problems.Add($"File with name {fe.Name} was found on server but was supposed to have been renamed to {renamedTo}!");
                    else
                        problems.Add($"File with name {fe.Name} was found on server but not uploaded!");
            }

            for (var i = 0; i < expected.Count; i++)
                if (!found[i])
                    problems.Add($"File {i} with name {expected[i].Name} was uploaded but not found afterwards");

            return problems;
        }

        private static string LogTimeStamp => $"[{DateTime.Now:HH:mm:ss fff}] ";

        /// <summary>
        /// The default number of re-checks of the remote file listing. With the delay that doubles
        /// from one second, five re-checks wait up to 31 seconds; three waited 7 seconds, which the
        /// OpenStack Swift destination sometimes needs more than
        /// </summary>
        internal const int DefaultVerificationRetries = 5;

        public static IList<ICommandLineArgument> SupportedCommands => [
            new CommandLineArgument("reruns", CommandLineArgument.ArgumentType.Integer, "The number of test runs to perform", "A number that describes how many times the test is performed", "5"),
            new CommandLineArgument("tempdir", CommandLineArgument.ArgumentType.Path, "The path used to store temporary files", "The backend tester will use the system default temp path. You can set this option to choose another path."),
            new CommandLineArgument("extended-chars", CommandLineArgument.ArgumentType.String, "A list of allowed extended filename chars", "A list of characters besides {a-z, A-Z, 0-9} to use when generating filenames", ExtendedChars),
            new CommandLineArgument("number-of-files", CommandLineArgument.ArgumentType.Integer, "The number of files to test with", "An integer describing how many files to upload during a test run", "10"),
            new CommandLineArgument("min-file-size", CommandLineArgument.ArgumentType.Size, "The minimum allowed file size", "File sizes are chosen at random, this value is the lower bound", "1kb"),
            new CommandLineArgument("max-file-size", CommandLineArgument.ArgumentType.Size, "The maximum allowed file size", "File sizes are chosen at random, this value is the upper bound", "50mb"),
            new CommandLineArgument("min-filename-length", CommandLineArgument.ArgumentType.Integer, "The minimum allowed filename length", "File name lengths are chosen at random, this value is the lower bound", "5"),
            new CommandLineArgument("max-filename-length", CommandLineArgument.ArgumentType.Integer, "The maximum allowed filename length", "File name lengths are chosen at random, this value is the upper bound", "80"),
            new CommandLineArgument("trim-filename-spaces", CommandLineArgument.ArgumentType.Boolean, "Trim whitespace from filenames", "A value that indicates if whitespace should be trimmed from the ends of randomly generated filenames", "false"),
            new CommandLineArgument("auto-create-folder", CommandLineArgument.ArgumentType.Boolean, "Allow automatic folder creation", "A value that indicates if missing folders are created automatically", "false"),
            new CommandLineArgument("skip-overwrite-test", CommandLineArgument.ArgumentType.Boolean, "Bypass the overwrite test", "A value that indicates if dummy files should be uploaded prior to uploading the real files", "false"),
            new CommandLineArgument("auto-clean", CommandLineArgument.ArgumentType.Boolean, "Remove any files found in target folder", "A value that indicates if all files in the target folder should be deleted before starting the first test", "false"),
            new CommandLineArgument("force", CommandLineArgument.ArgumentType.Boolean, "Activate file deletion", "A value that indicates if existing files should really be deleted when using auto-clean", "false"),
            new CommandLineArgument("wait-after-upload", CommandLineArgument.ArgumentType.Timespan, "Wait after all uploads", "A value that indicates how long to wait after all files are uploaded, to account for the backends eventual consistency", "0s"),
            new CommandLineArgument("wait-after-delete", CommandLineArgument.ArgumentType.Timespan, "Wait after all deletes", "A value that indicates how long to wait after each delete operation, to account for the backends eventual consistency", "0s"),
            new CommandLineArgument("failure-retries", CommandLineArgument.ArgumentType.Integer, "The number of retries for each operation", "An integer that indicates how many times an operation should be retried before giving up", "0"),
            new CommandLineArgument("verification-retries", CommandLineArgument.ArgumentType.Integer, "The number of re-checks of the remote file listing", "An integer that indicates how many times the remote file listing is re-checked before a mismatch is reported as a problem, to account for the backends eventual consistency", DefaultVerificationRetries.ToString(CultureInfo.InvariantCulture)),
        ];
    }
}
