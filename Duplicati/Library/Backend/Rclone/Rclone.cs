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

using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend
{
    // ReSharper disable once UnusedMember.Global
    // This class is instantiated dynamically in the BackendLoader.
    public class Rclone : IBackend, IRenameEnabledBackend
    {
        private const string OPTION_LOCAL_REPO = "rclone-local-repository";
        private const string OPTION_REMOTE_REPO = "rclone-remote-repository";
        private const string OPTION_REMOTE_PATH = "rclone-remote-path";
        private const string OPTION_RCLONE = "rclone-option";
        private const string OPTION_RCLONE_EXECUTABLE = "rclone-executable";
        private const string OPTION_CONFIG_PASSWORD = "rclone-config-password";
        /// <summary>
        /// The environment variable rclone reads the password of an encrypted configuration from
        /// </summary>
        internal const string RCLONE_CONFIG_PASS = "RCLONE_CONFIG_PASS";

        /// <summary>
        /// How long to wait for rclone to end after it is stopped
        /// </summary>
        private static readonly TimeSpan ProcessExitWait = TimeSpan.FromSeconds(10);
        private const string RCLONE_ERROR_DIRECTORY_NOT_FOUND = "directory not found";
        private const string RCLONE_ERROR_CONFIG_NOT_FOUND = "didn't find section in config file";
        private const int RCLONE_EXIT_DIRECTORY_NOT_FOUND = 3;
        private const int RCLONE_EXIT_FILE_NOT_FOUND = 4;
        /// <summary>
        /// A success where nothing had to be copied, only used with --error-on-no-transfer
        /// </summary>
        private const int RCLONE_EXIT_NOTHING_TRANSFERRED = 9;

        /// <summary>
        /// How long to wait for the rest of the output after rclone has ended
        /// </summary>
        private static readonly TimeSpan OutputEndWait = TimeSpan.FromSeconds(10);

        private readonly string local_repo;
        private readonly string remote_repo;
        private readonly string remote_path;
        private readonly string opt_rclone;
        private readonly string rclone_executable;
        private readonly string? config_password;
        private readonly TimeoutOptionsHelper.Timeouts timeouts;

        public Rclone()
        {
            local_repo = null!;
            remote_repo = null!;
            remote_path = null!;
            opt_rclone = null!;
            rclone_executable = null!;
            timeouts = null!;
        }

        public Rclone(string url, Dictionary<string, string?> options)
        {
            var uri = new Utility.RelaxedUri(url);
            /*should check here if program is installed */

            local_repo = options.GetValueOrDefault(OPTION_LOCAL_REPO) ?? "";
            remote_repo = options.GetValueOrDefault(OPTION_REMOTE_REPO) ?? "";
            remote_path = options.GetValueOrDefault(OPTION_REMOTE_PATH) ?? "";
            opt_rclone = options.GetValueOrDefault(OPTION_RCLONE) ?? "";
            rclone_executable = options.GetValueOrDefault(OPTION_RCLONE_EXECUTABLE) ?? "";
            config_password = options.GetValueOrDefault(OPTION_CONFIG_PASSWORD);

            if (string.IsNullOrWhiteSpace(local_repo))
                local_repo = "local";
            if (string.IsNullOrWhiteSpace(remote_repo))
                remote_repo = uri.Host ?? "";
            if (string.IsNullOrWhiteSpace(remote_path))
                remote_path = uri.Path;
            if (string.IsNullOrWhiteSpace(rclone_executable))
                rclone_executable = "rclone";

            timeouts = TimeoutOptionsHelper.Parse(options);

#if DEBUG
            Console.WriteLine("Constructor {0}: {1}:{2} {3}", local_repo, remote_repo, remote_path, opt_rclone);
#endif
        }

        #region IBackendInterface Members

        public string DisplayName => Strings.Rclone.DisplayName;

        public string ProtocolKey => "rclone";

        /// <summary>
        /// Splits the value of the rclone option into arguments, by the rules a command line is
        /// split with: arguments are separated by spaces and tabs, double quotes keep the
        /// whitespace between them, and a backslash before a double quote makes the quote literal.
        /// </summary>
        /// <param name="options">The value of the option</param>
        /// <returns>The arguments</returns>
        internal static List<string> ParseOptionTokens(string options)
        {
            var result = new List<string>();
            var i = 0;
            while (true)
            {
                while (i < options.Length && (options[i] == ' ' || options[i] == '\t'))
                    i++;
                if (i >= options.Length)
                    break;

                var current = new StringBuilder();
                var inQuotes = false;
                while (i < options.Length)
                {
                    var backslashes = 0;
                    while (i < options.Length && options[i] == '\\')
                    {
                        i++;
                        backslashes++;
                    }

                    if (backslashes > 0)
                    {
                        if (i >= options.Length || options[i] != '"')
                        {
                            // Not before a quote, so the backslashes are literal
                            current.Append('\\', backslashes);
                        }
                        else
                        {
                            // Before a quote each pair is one backslash, and a single one makes the quote literal
                            current.Append('\\', backslashes / 2);
                            if (backslashes % 2 != 0)
                            {
                                current.Append('"');
                                i++;
                            }
                        }
                        continue;
                    }

                    var c = options[i];
                    if (c == '"')
                    {
                        if (inQuotes && i + 1 < options.Length && options[i + 1] == '"')
                        {
                            // Two quotes inside quotes are one literal quote
                            current.Append('"');
                            i++;
                        }
                        else
                            inQuotes = !inQuotes;
                        i++;
                        continue;
                    }

                    if ((c == ' ' || c == '\t') && !inQuotes)
                        break;

                    current.Append(c);
                    i++;
                }

                result.Add(current.ToString());
            }

            return result;
        }

        /// <summary>
        /// Builds the path of a file in the remote folder. The parts are joined with a forward
        /// slash on every platform, and the folder is kept whatever the name of the file is.
        /// </summary>
        /// <param name="remotePath">The remote folder</param>
        /// <param name="remotename">The name of the file</param>
        /// <returns>The path of the file</returns>
        internal static string CombineRemotePath(string remotePath, string remotename)
        {
            if (string.IsNullOrEmpty(remotename) || remotename.Contains('/') || remotename.Contains('\\') || remotename == "." || remotename == "..")
                throw new ArgumentException($"The remote filename is not valid: {remotename}", nameof(remotename));

            if (string.IsNullOrEmpty(remotePath))
                return remotename;

            return remotePath.EndsWith('/') ? remotePath + remotename : remotePath + "/" + remotename;
        }

        /// <summary>
        /// Builds the start information for an rclone command. Each argument is passed as it is,
        /// so a name with whitespace, quotes or dashes stays one argument and is never read as
        /// several arguments or as an option by rclone.
        /// </summary>
        /// <param name="command">The rclone executable</param>
        /// <param name="arguments">The rclone command and its arguments</param>
        /// <returns>The start information</returns>
        internal ProcessStartInfo BuildProcessStartInfo(string command, IEnumerable<string> arguments)
        {
            var psi = new ProcessStartInfo
            {
                CreateNoWindow = true,
                FileName = command,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            // rclone asks for the password of an encrypted configuration when it is not given, and
            // waits for an answer that never comes; without asking it reports the missing password
            psi.ArgumentList.Add("--ask-password=false");

            foreach (var option in ParseOptionTokens(opt_rclone))
                psi.ArgumentList.Add(option);

            // The password goes in the environment of rclone only, so it is not on the command line
            if (!string.IsNullOrEmpty(config_password))
                psi.Environment[RCLONE_CONFIG_PASS] = config_password;

            return psi;
        }

        private async Task<string> RcloneCommandExecuter(string command, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancelToken)
        {
            StringBuilder outputBuilder = new StringBuilder();
            StringBuilder errorBuilder = new StringBuilder();
            Process process;

            var psi = BuildProcessStartInfo(command, arguments);

#if DEBUG
            Console.Error.WriteLine("command executing: {0} {1}", psi.FileName, string.Join(" ", psi.ArgumentList));
#endif
            process = new Process
            {
                StartInfo = psi,
                // enable raising events because Process does not raise events by default
                EnableRaisingEvents = true
            };
            // attach the event handler for OutputDataReceived before starting the process
            process.OutputDataReceived += new DataReceivedEventHandler
            (
                delegate (object sender, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
#if DEBUG
                        //  Console.Error.WriteLine(String.Format("output {0}", e.Data));
#endif
                        // append the new data to the data already read-in
                        outputBuilder.Append(e.Data);
                    }
                }
            );

            process.ErrorDataReceived += new DataReceivedEventHandler
            (
                delegate (object sender, DataReceivedEventArgs e)
                {

                    if (!string.IsNullOrEmpty(e.Data))
                    {
#if DEBUG
                        Console.Error.WriteLine("error {0}", e.Data);
#endif
                        errorBuilder.Append(e.Data);
                    }
                }
            );

            // start the process
            // then begin asynchronously reading the output
            // then wait for the process to exit
            // then cancel asynchronously reading the output
            process.Start();
            // Nothing is typed into rclone, so anything else it asks for ends at once instead of waiting
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var timer = timeout == Timeout.InfiniteTimeSpan
                ? new TaskCompletionSource<bool>().Task
                : Task.Delay(timeout, cancelToken);

            var killed = false;
            while (!process.HasExited)
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (cancelToken.IsCancellationRequested || timer.IsCompleted)
                {
                    killed = true;
                    // Stop anything rclone started as well: a process that is left holds the output
                    // pipes open, and waiting for the output to end then never returns. The wait is
                    // also bounded, as the output is not needed once the call is given up
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(ProcessExitWait);
                }
            }

            // The process can end before its output is read to the end, so wait for the rest of it.
            // The wait is bounded, as a process that rclone left behind can hold the output open
            if (!killed)
            {
                try
                {
                    await process.WaitForExitAsync(cancelToken).WaitAsync(OutputEndWait, cancelToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            process.CancelOutputRead();
            process.CancelErrorRead();

            if (errorBuilder.ToString().Contains(RCLONE_ERROR_DIRECTORY_NOT_FOUND))
                throw new FolderMissingException(errorBuilder.ToString());

            if (errorBuilder.ToString().Contains(RCLONE_ERROR_CONFIG_NOT_FOUND))
                throw new Exception($"Missing config file? {errorBuilder}");

            // The text is not there when rclone writes its log to a file or is told to be quiet
            if (!killed && process.ExitCode is (RCLONE_EXIT_DIRECTORY_NOT_FOUND or RCLONE_EXIT_FILE_NOT_FOUND))
                throw new FolderMissingException(errorBuilder.Length > 0 ? errorBuilder.ToString() : $"rclone ended with exit code {process.ExitCode}");

            if (errorBuilder.Length > 0)
                throw new Exception(errorBuilder.ToString());

            if (killed)
            {
                if (timer.IsCompleted)
                    throw new TimeoutException();

                throw new TaskCanceledException();
            }

            if (process.ExitCode is not (0 or RCLONE_EXIT_NOTHING_TRANSFERRED))
                throw new Exception($"rclone ended with exit code {process.ExitCode}");

            return outputBuilder.ToString();
        }


        /// <inheritdoc />
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            string str_result;

            try
            {

                str_result = await RcloneCommandExecuter(rclone_executable, ["lsjson", $"{remote_repo}:{remote_path}"], timeouts.ListTimeout, cancelToken).ConfigureAwait(false);
                // this will give an error if the executable does not exist.
            }
            catch (FolderMissingException ex)
            {
                throw new FolderMissingException(ex);
            }

            foreach (var item in ParseListOutput(str_result))
            {
#if DEBUG
                Console.Error.WriteLine(item);
#endif
                var modTime = ParseModTime(item.ModTime);
                yield return new FileEntry(item.Name, item.Size, modTime, modTime)
                {
                    IsFolder = item.IsDir
                };
            }
        }

        /// <summary>
        /// An entry in the output of "rclone lsjson"; the time is parsed later
        /// </summary>
        private sealed record ListEntry(string? Name, long Size = -1, string? ModTime = null, bool IsDir = false);

        /// <summary>
        /// Reads the output of "rclone lsjson"
        /// </summary>
        /// <param name="output">The output of rclone</param>
        /// <returns>The entries</returns>
        private static ListEntry[] ParseListOutput(string output)
        {
            // Reads the first value only, as an option such as --progress adds text after it
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output));
            return JsonSerializer.Deserialize<ListEntry[]>(ref reader)
                ?? throw new JsonException("The output is not a list of files");
        }

        /// <summary>
        /// Parses the ModTime of an lsjson entry, an RFC 3339 value such as
        /// "2017-05-31T16:15:57.034468261+01:00". The result is in UTC, so it compares correctly
        /// against the timestamps of other backends; a missing value is reported as the epoch.
        /// </summary>
        /// <param name="modTime">The ModTime value, or null if the entry has none.</param>
        /// <returns>The modification time in UTC.</returns>
        internal static DateTime ParseModTime(string? modTime)
            => string.IsNullOrWhiteSpace(modTime)
                ? new DateTime(0, DateTimeKind.Utc)
                : DateTime.Parse(modTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        public async Task PutAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            try
            {
                await RcloneCommandExecuter(rclone_executable, ["copyto", $"{local_repo}:{filename}", $"{remote_repo}:{CombineRemotePath(remote_path, remotename)}"], Timeout.InfiniteTimeSpan, cancelToken).ConfigureAwait(false);
            }
            catch (FolderMissingException ex)
            {
                throw new FileMissingException(ex);
            }
        }

        public async Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            try
            {
                await RcloneCommandExecuter(rclone_executable, ["copyto", $"{remote_repo}:{CombineRemotePath(remote_path, remotename)}", $"{local_repo}:{filename}"], Timeout.InfiniteTimeSpan, cancelToken).ConfigureAwait(false);
            }
            catch (FolderMissingException ex)
            {
                throw new FileMissingException(ex);
            }
        }

        public async Task DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            //this will actually delete the folder if remotename is a folder... 
            // Will give a "directory not found" error if the file does not exist, need to change that to a missing file exception
            try
            {
                await RcloneCommandExecuter(rclone_executable, ["delete", $"{remote_repo}:{CombineRemotePath(remote_path, remotename)}"], timeouts.ShortTimeout, cancelToken).ConfigureAwait(false);
            }
            catch (FolderMissingException ex)
            {
                throw new FileMissingException(ex);
            }
        }

        public IList<ICommandLineArgument> SupportedCommands => [
            new CommandLineArgument(OPTION_LOCAL_REPO, CommandLineArgument.ArgumentType.String, Strings.Rclone.RcloneLocalRepoShort, Strings.Rclone.RcloneLocalRepoLong, "local"),
            new CommandLineArgument(OPTION_REMOTE_REPO, CommandLineArgument.ArgumentType.String, Strings.Rclone.RcloneRemoteRepoShort, Strings.Rclone.RcloneRemoteRepoLong, "remote"),
            new CommandLineArgument(OPTION_REMOTE_PATH, CommandLineArgument.ArgumentType.String, Strings.Rclone.RcloneRemotePathShort, Strings.Rclone.RcloneRemotePathLong, "backup"),
            new CommandLineArgument(OPTION_RCLONE, CommandLineArgument.ArgumentType.String, Strings.Rclone.RcloneOptionRcloneShort, Strings.Rclone.RcloneOptionRcloneLong, ""),
            new CommandLineArgument(OPTION_RCLONE_EXECUTABLE, CommandLineArgument.ArgumentType.String, Strings.Rclone.RcloneExecutableShort, Strings.Rclone.RcloneExecutableLong, "rclone"),
            new CommandLineArgument(OPTION_CONFIG_PASSWORD, CommandLineArgument.ArgumentType.Password, Strings.Rclone.RcloneConfigPasswordShort, Strings.Rclone.RcloneConfigPasswordLong),
            .. TimeoutOptionsHelper.GetOptions()
                .Where(x => x.Name != TimeoutOptionsHelper.ReadWriteTimeoutOption && x.Name != TimeoutOptionsHelper.UploadCompletionTimeoutOption)
        ];

        public string Description => Strings.Rclone.Description;

        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => Task.FromResult(new[] { remote_repo });

        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => this.TestBackendAsync(alsoWrite, cancelToken);

        public Task CreateFolderAsync(CancellationToken cancelToken)
        {
            return RcloneCommandExecuter(rclone_executable, ["mkdir", $"{remote_repo}:{remote_path}"], timeouts.ShortTimeout, cancelToken);
        }

        #endregion

        #region IDisposable Members

        public void Dispose()
        {

        }

        public async Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
        {
            try
            {
                await RcloneCommandExecuter(rclone_executable, ["moveto", $"{remote_repo}:{CombineRemotePath(remote_path, oldname)}", $"{remote_repo}:{CombineRemotePath(remote_path, newname)}"], Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (FolderMissingException ex)
            {
                throw new FileMissingException(ex);
            }
        }

        #endregion



    }
}
