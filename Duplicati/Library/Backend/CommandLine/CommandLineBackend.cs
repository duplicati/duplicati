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
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend
{
    /// <summary>
    /// A backend that runs a command line tool for each operation, for a storage that has a
    /// command line tool but no backend of its own.
    /// </summary>
    // This class is instantiated dynamically in the BackendLoader.
    public class CommandLineBackend : IBackend
    {
        internal const string OPTION_LIST = "cmdline-list-command";
        internal const string OPTION_GET = "cmdline-get-command";
        internal const string OPTION_PUT = "cmdline-put-command";
        internal const string OPTION_DELETE = "cmdline-delete-command";
        internal const string OPTION_CREATE_FOLDER = "cmdline-create-folder-command";
        internal const string OPTION_SUCCESS_EXIT_CODES = "cmdline-success-exit-codes";
        internal const string OPTION_MISSING_EXIT_CODES = "cmdline-missing-exit-codes";

        /// <summary>
        /// The placeholder for the folder of the destination url
        /// </summary>
        internal const string PLACEHOLDER_PATH = "path";
        /// <summary>
        /// The placeholder for the name of the remote file
        /// </summary>
        internal const string PLACEHOLDER_REMOTENAME = "remotename";
        /// <summary>
        /// The placeholder for the folder and the name of the remote file
        /// </summary>
        internal const string PLACEHOLDER_REMOTEPATH = "remotepath";
        /// <summary>
        /// The placeholder for the local file
        /// </summary>
        internal const string PLACEHOLDER_LOCALFILE = "localfile";

        private static readonly string[] AllPlaceholders = [PLACEHOLDER_PATH, PLACEHOLDER_REMOTENAME, PLACEHOLDER_REMOTEPATH, PLACEHOLDER_LOCALFILE];
        private static readonly string[] FolderPlaceholders = [PLACEHOLDER_PATH];
        private static readonly string[] FilePlaceholders = [PLACEHOLDER_PATH, PLACEHOLDER_REMOTENAME, PLACEHOLDER_REMOTEPATH];

        /// <summary>
        /// How long to wait for the tool to end after it is stopped
        /// </summary>
        private static readonly TimeSpan ProcessExitWait = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How much of the output of the list command an error message shows
        /// </summary>
        private const int MaxOutputInMessage = 500;

        /// <summary>
        /// The options for reading a file in the output of the list command. It can come from a
        /// simple script, so numbers in quotes and a comma after the last value are accepted.
        /// </summary>
        private static readonly JsonSerializerOptions ListOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            AllowTrailingCommas = true
        };

        /// <summary>
        /// The values of a file in the output of the list command, except for the name
        /// </summary>
        private sealed record ListEntry(long? Size, string? ModTime, bool? IsDir);

        private readonly string path;
        private readonly CommandTemplate? listCommand;
        private readonly CommandTemplate? getCommand;
        private readonly CommandTemplate? putCommand;
        private readonly CommandTemplate? deleteCommand;
        private readonly CommandTemplate? createFolderCommand;
        private readonly IReadOnlySet<int> successExitCodes;
        private readonly IReadOnlySet<int> missingExitCodes;
        private readonly TimeoutOptionsHelper.Timeouts timeouts;

        /// <summary>
        /// The constructor used to read the description and the options of the backend
        /// </summary>
        public CommandLineBackend()
        {
            path = "";
            successExitCodes = new HashSet<int>();
            missingExitCodes = new HashSet<int>();
            timeouts = null!;
        }

        /// <summary>
        /// Creates the backend for a destination
        /// </summary>
        /// <param name="url">The destination url; the host and the path are the folder</param>
        /// <param name="options">The options</param>
        public CommandLineBackend(string url, Dictionary<string, string?> options)
        {
            path = new RelaxedUri(url).HostAndPath;

            listCommand = CommandTemplate.Parse(OPTION_LIST, RequiredOption(options, OPTION_LIST), FolderPlaceholders);
            getCommand = CommandTemplate.Parse(OPTION_GET, RequiredOption(options, OPTION_GET), AllPlaceholders);
            putCommand = CommandTemplate.Parse(OPTION_PUT, RequiredOption(options, OPTION_PUT), AllPlaceholders);
            deleteCommand = CommandTemplate.Parse(OPTION_DELETE, RequiredOption(options, OPTION_DELETE), FilePlaceholders);

            var createFolder = options.GetValueOrDefault(OPTION_CREATE_FOLDER);
            if (!string.IsNullOrWhiteSpace(createFolder))
                createFolderCommand = CommandTemplate.Parse(OPTION_CREATE_FOLDER, createFolder, FolderPlaceholders);

            successExitCodes = ParseExitCodes(options.GetValueOrDefault(OPTION_SUCCESS_EXIT_CODES), [0]);
            missingExitCodes = ParseExitCodes(options.GetValueOrDefault(OPTION_MISSING_EXIT_CODES), []);
            timeouts = TimeoutOptionsHelper.Parse(options);
        }

        /// <summary>
        /// The folder of the destination url, the value of the {path} placeholder
        /// </summary>
        internal string FolderPath => path;

        /// <inheritdoc />
        public string DisplayName => Strings.CommandLineBackend.DisplayName;

        /// <inheritdoc />
        public string ProtocolKey => "cmdline";

        /// <inheritdoc />
        public string Description => Strings.CommandLineBackend.Description;

        /// <inheritdoc />
        public IList<ICommandLineArgument> SupportedCommands => [
            new CommandLineArgument(OPTION_LIST, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.ListCommandShort, Strings.CommandLineBackend.ListCommandLong),
            new CommandLineArgument(OPTION_GET, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.GetCommandShort, Strings.CommandLineBackend.GetCommandLong),
            new CommandLineArgument(OPTION_PUT, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.PutCommandShort, Strings.CommandLineBackend.PutCommandLong),
            new CommandLineArgument(OPTION_DELETE, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.DeleteCommandShort, Strings.CommandLineBackend.DeleteCommandLong),
            new CommandLineArgument(OPTION_CREATE_FOLDER, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.CreateFolderCommandShort, Strings.CommandLineBackend.CreateFolderCommandLong),
            new CommandLineArgument(OPTION_SUCCESS_EXIT_CODES, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.SuccessExitCodesShort, Strings.CommandLineBackend.SuccessExitCodesLong, "0"),
            new CommandLineArgument(OPTION_MISSING_EXIT_CODES, CommandLineArgument.ArgumentType.String, Strings.CommandLineBackend.MissingExitCodesShort, Strings.CommandLineBackend.MissingExitCodesLong),
            .. TimeoutOptionsHelper.GetOptions()
                .Where(x => x.Name != TimeoutOptionsHelper.ReadWriteTimeoutOption && x.Name != TimeoutOptionsHelper.UploadCompletionTimeoutOption)
        ];

        /// <inheritdoc />
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            var output = await RunAsync(listCommand!, Values(), timeouts.ListTimeout, isFolderOperation: true, cancelToken).ConfigureAwait(false);
            foreach (var entry in ParseListOutput(output))
                yield return entry;
        }

        /// <inheritdoc />
        public Task PutAsync(string remotename, string filename, CancellationToken cancelToken)
            => RunAsync(putCommand!, Values(remotename, filename), Timeout.InfiniteTimeSpan, isFolderOperation: false, cancelToken);

        /// <inheritdoc />
        public Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
            => RunAsync(getCommand!, Values(remotename, filename), Timeout.InfiniteTimeSpan, isFolderOperation: false, cancelToken);

        /// <inheritdoc />
        public Task DeleteAsync(string remotename, CancellationToken cancelToken)
            => RunAsync(deleteCommand!, Values(remotename), timeouts.ShortTimeout, isFolderOperation: false, cancelToken);

        /// <inheritdoc />
        public Task CreateFolderAsync(CancellationToken cancelToken)
        {
            // Without a command the folder must be made by hand, as it is for a backend that cannot make folders
            if (createFolderCommand == null)
                throw new UserInformationException(Strings.CommandLineBackend.MissingCommand(OPTION_CREATE_FOLDER), "CommandLineBackendMissingCommand");

            return RunAsync(createFolderCommand, Values(), timeouts.ShortTimeout, isFolderOperation: true, cancelToken);
        }

        /// <inheritdoc />
        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => this.TestBackendAsync(alsoWrite, cancelToken);

        /// <inheritdoc />
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
            => Task.FromResult(Array.Empty<string>());

        /// <inheritdoc />
        public void Dispose()
        {
        }

        /// <summary>
        /// Gets the value of an option that must be set
        /// </summary>
        /// <param name="options">The options</param>
        /// <param name="name">The name of the option</param>
        /// <returns>The value</returns>
        private static string RequiredOption(Dictionary<string, string?> options, string name)
        {
            var value = options.GetValueOrDefault(name);
            if (string.IsNullOrWhiteSpace(value))
                throw new UserInformationException(Strings.CommandLineBackend.MissingCommand(name), "CommandLineBackendMissingCommand");
            return value;
        }

        /// <summary>
        /// Parses a list of exit codes separated by commas
        /// </summary>
        /// <param name="value">The value of the option, or null if it is not set</param>
        /// <param name="defaultCodes">The exit codes when the option is not set</param>
        /// <returns>The exit codes</returns>
        internal static IReadOnlySet<int> ParseExitCodes(string? value, int[] defaultCodes)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new HashSet<int>(defaultCodes);

            var result = new HashSet<int>();
            foreach (var part in value.Split(','))
            {
                if (!int.TryParse(part.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code))
                    throw new UserInformationException(Strings.CommandLineBackend.InvalidExitCodes(value), "CommandLineBackendInvalidExitCodes");
                result.Add(code);
            }

            return result;
        }

        /// <summary>
        /// Gets the values of the placeholders for an operation
        /// </summary>
        /// <param name="remotename">The name of the remote file, or null for an operation on the folder</param>
        /// <param name="localfile">The local file, or null if the operation has none</param>
        /// <returns>The values</returns>
        private Dictionary<string, string> Values(string? remotename = null, string? localfile = null)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PLACEHOLDER_PATH] = path
            };

            if (remotename != null)
            {
                values[PLACEHOLDER_REMOTENAME] = remotename;
                values[PLACEHOLDER_REMOTEPATH] = CombineRemotePath(path, remotename);
            }

            if (localfile != null)
                values[PLACEHOLDER_LOCALFILE] = localfile;

            return values;
        }

        /// <summary>
        /// Joins the folder and the name of a remote file with a forward slash on every platform.
        /// The name must be a plain file name, so the file is always in the folder.
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <param name="remotename">The name of the file</param>
        /// <returns>The path of the file</returns>
        internal static string CombineRemotePath(string folder, string remotename)
        {
            if (string.IsNullOrEmpty(remotename) || remotename.Contains('/') || remotename.Contains('\\') || remotename == "." || remotename == "..")
                throw new ArgumentException($"The remote filename is not valid: {remotename}", nameof(remotename));

            if (string.IsNullOrEmpty(folder))
                return remotename;

            return folder.EndsWith('/') ? folder + remotename : folder + "/" + remotename;
        }

        /// <summary>
        /// Builds the start information for a command. The arguments are passed as they are,
        /// without a shell, so a value with whitespace or quotes stays one argument.
        /// </summary>
        /// <param name="command">The command</param>
        /// <param name="values">The values of the placeholders</param>
        /// <returns>The start information</returns>
        internal static ProcessStartInfo BuildProcessStartInfo(CommandTemplate command, IReadOnlyDictionary<string, string> values)
        {
            var arguments = command.Expand(values);
            var psi = new ProcessStartInfo
            {
                CreateNoWindow = true,
                FileName = arguments[0],
                RedirectStandardError = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            foreach (var argument in arguments.Skip(1))
                psi.ArgumentList.Add(argument);

            return psi;
        }

        /// <summary>
        /// Runs a command and checks its exit code
        /// </summary>
        /// <param name="command">The command</param>
        /// <param name="values">The values of the placeholders</param>
        /// <param name="timeout">How long the command may run</param>
        /// <param name="isFolderOperation">True if a missing exit code means that the folder is missing, false if it means that the file is missing</param>
        /// <param name="cancelToken">The token that stops the command</param>
        /// <returns>The output of the command</returns>
        private async Task<string> RunAsync(CommandTemplate command, IReadOnlyDictionary<string, string> values, TimeSpan timeout, bool isFolderOperation, CancellationToken cancelToken)
        {
            var psi = BuildProcessStartInfo(command, values);

            using var timeoutSource = new CancellationTokenSource();
            if (timeout != Timeout.InfiniteTimeSpan)
                timeoutSource.CancelAfter(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, timeoutSource.Token);

            using var process = new Process { StartInfo = psi };
            process.Start();
            // Nothing is typed into the tool, so a question it asks ends at once instead of waiting
            process.StandardInput.Close();

            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);

            string outputText;
            string errorText;
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                // The output is read to its end, which can come after the tool has ended
                outputText = await output.WaitAsync(linked.Token).ConfigureAwait(false);
                errorText = (await error.WaitAsync(linked.Token).ConfigureAwait(false)).Trim();
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // Stop anything the tool started as well, as a process that is left holds the output open
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(ProcessExitWait);
                }
                catch (InvalidOperationException)
                {
                    // The tool ended by itself in the meantime
                }

                cancelToken.ThrowIfCancellationRequested();
                throw new TimeoutException(Strings.CommandLineBackend.CommandTimedOut(psi.FileName, timeout));
            }

            if (successExitCodes.Contains(process.ExitCode))
                return outputText;

            var message = Strings.CommandLineBackend.CommandFailed(psi.FileName, process.ExitCode, errorText);
            if (missingExitCodes.Contains(process.ExitCode))
            {
                if (isFolderOperation)
                    throw new FolderMissingException(message);
                throw new FileMissingException(message);
            }

            throw new UserInformationException(message, "CommandLineBackendCommandFailed");
        }

        /// <summary>
        /// Reads the files from the output of the list command, a JSON array with an object for each file
        /// in the format of "rclone lsjson"
        /// </summary>
        /// <param name="output">The output of the list command</param>
        /// <returns>The files</returns>
        internal static List<IFileEntry> ParseListOutput(string output)
        {
            var result = new List<IFileEntry>();
            try
            {
                // Reads the first value only, as a tool can write more text after the list
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output), new JsonReaderOptions { AllowTrailingCommas = true });
                foreach (var item in JsonSerializer.Deserialize<JsonElement[]>(ref reader) ?? throw new JsonException("The value is null"))
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String)
                        throw new UserInformationException(Strings.CommandLineBackend.ListEntryWithoutName, "CommandLineBackendListEntryWithoutName");

                    var entry = item.Deserialize<ListEntry>(ListOptions)!;
                    var modTime = ParseModTime(entry.ModTime);
                    result.Add(new FileEntry(name.GetString(), entry.Size ?? -1, modTime, modTime)
                    {
                        IsFolder = entry.IsDir ?? false
                    });
                }
            }
            catch (JsonException ex)
            {
                var shown = output.Length > MaxOutputInMessage ? output[..MaxOutputInMessage] + "..." : output;
                throw new UserInformationException(Strings.CommandLineBackend.InvalidListOutput(ex.Message, shown), "CommandLineBackendInvalidListOutput", ex);
            }

            return result;
        }

        /// <summary>
        /// Parses the time a file was changed, such as "2017-05-31T16:15:57.034468261+01:00".
        /// A time without an offset is read as UTC, and a missing time is reported as the epoch.
        /// </summary>
        /// <param name="modTime">The time, or null if the entry has none</param>
        /// <returns>The time in UTC</returns>
        internal static DateTime ParseModTime(string? modTime)
            => string.IsNullOrWhiteSpace(modTime)
                ? new DateTime(0, DateTimeKind.Utc)
                : DateTime.Parse(modTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        /// <summary>
        /// A command given in an option, split into arguments, with the placeholders still in them
        /// </summary>
        internal sealed class CommandTemplate
        {
            /// <summary>
            /// The arguments, the first being the program; each is a list of literal texts and placeholders
            /// </summary>
            private readonly IReadOnlyList<IReadOnlyList<(string Text, bool IsPlaceholder)>> arguments;

            private CommandTemplate(IReadOnlyList<IReadOnlyList<(string Text, bool IsPlaceholder)>> arguments)
                => this.arguments = arguments;

            /// <summary>
            /// Splits a command into arguments by the rules a command line is split with: arguments are
            /// separated by spaces and tabs, double quotes keep the whitespace between them, and a
            /// backslash before a double quote makes the quote literal. Each argument is then read for
            /// placeholders, so a value put in later is never split.
            /// </summary>
            /// <param name="option">The name of the option, for the error messages</param>
            /// <param name="command">The command</param>
            /// <param name="allowed">The placeholders the operation has values for</param>
            /// <returns>The command</returns>
            public static CommandTemplate Parse(string option, string command, IReadOnlyCollection<string> allowed)
            {
                var arguments = SplitArguments(command)
                    .Select(x => ParsePlaceholders(option, x, allowed))
                    .ToList();

                if (arguments.Count == 0 || arguments[0].All(x => !x.IsPlaceholder && x.Text.Length == 0))
                    throw new UserInformationException(Strings.CommandLineBackend.EmptyCommand(option), "CommandLineBackendEmptyCommand");

                return new CommandTemplate(arguments);
            }

            /// <summary>
            /// Puts the values in the placeholders
            /// </summary>
            /// <param name="values">The values of the placeholders</param>
            /// <returns>The arguments, the first being the program</returns>
            public List<string> Expand(IReadOnlyDictionary<string, string> values)
                => arguments
                    .Select(parts => string.Concat(parts.Select(x => x.IsPlaceholder ? values[x.Text] : x.Text)))
                    .ToList();

            /// <summary>
            /// Splits a command into arguments
            /// </summary>
            /// <param name="command">The command</param>
            /// <returns>The arguments</returns>
            internal static List<string> SplitArguments(string command)
            {
                var result = new List<string>();
                var i = 0;
                while (true)
                {
                    while (i < command.Length && (command[i] == ' ' || command[i] == '\t'))
                        i++;
                    if (i >= command.Length)
                        break;

                    var current = new StringBuilder();
                    var inQuotes = false;
                    while (i < command.Length)
                    {
                        var backslashes = 0;
                        while (i < command.Length && command[i] == '\\')
                        {
                            i++;
                            backslashes++;
                        }

                        if (backslashes > 0)
                        {
                            if (i >= command.Length || command[i] != '"')
                            {
                                // Not before a quote, so the backslashes are literal, as in a Windows path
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

                        var c = command[i];
                        if (c == '"')
                        {
                            if (inQuotes && i + 1 < command.Length && command[i + 1] == '"')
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
            /// Reads the placeholders of an argument; {{ and }} are literal braces
            /// </summary>
            /// <param name="option">The name of the option, for the error messages</param>
            /// <param name="argument">The argument</param>
            /// <param name="allowed">The placeholders the operation has values for</param>
            /// <returns>The literal texts and the placeholders of the argument</returns>
            private static List<(string Text, bool IsPlaceholder)> ParsePlaceholders(string option, string argument, IReadOnlyCollection<string> allowed)
            {
                var parts = new List<(string Text, bool IsPlaceholder)>();
                var literal = new StringBuilder();
                var i = 0;
                while (i < argument.Length)
                {
                    var c = argument[i];
                    if ((c == '{' || c == '}') && i + 1 < argument.Length && argument[i + 1] == c)
                    {
                        literal.Append(c);
                        i += 2;
                        continue;
                    }

                    if (c == '}')
                        throw new UserInformationException(Strings.CommandLineBackend.UnclosedBrace(option), "CommandLineBackendUnclosedBrace");

                    if (c != '{')
                    {
                        literal.Append(c);
                        i++;
                        continue;
                    }

                    var end = argument.IndexOf('}', i + 1);
                    if (end < 0)
                        throw new UserInformationException(Strings.CommandLineBackend.UnclosedBrace(option), "CommandLineBackendUnclosedBrace");

                    var name = argument[(i + 1)..end];
                    if (!AllPlaceholders.Contains(name, StringComparer.Ordinal))
                        throw new UserInformationException(Strings.CommandLineBackend.UnknownPlaceholder(name, option), "CommandLineBackendUnknownPlaceholder");
                    if (!allowed.Contains(name))
                        throw new UserInformationException(Strings.CommandLineBackend.PlaceholderNotAvailable(name, option), "CommandLineBackendPlaceholderNotAvailable");

                    if (literal.Length > 0)
                    {
                        parts.Add((literal.ToString(), false));
                        literal.Clear();
                    }
                    parts.Add((name, true));
                    i = end + 1;
                }

                if (literal.Length > 0 || parts.Count == 0)
                    parts.Add((literal.ToString(), false));

                return parts;
            }
        }
    }
}
