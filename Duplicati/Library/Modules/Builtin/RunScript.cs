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
using System.IO;
using System.Collections.Generic;
using Duplicati.Library.Utility;
using Duplicati.Library.Interface;
using Duplicati.Library.ResultSerialization;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using Duplicati.Library.Logging;

namespace Duplicati.Library.Modules.Builtin
{
    /// <summary>
    /// Module for running scripts before and after operations.
    /// </summary>
    public class RunScript : IGenericCallbackModule, IBackupCallbackModule, IGenericPriorityModule
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<RunScript>();
        /// <summary>
        /// The default log level
        /// </summary>
        private const Logging.LogMessageType DEFAULT_LOG_LEVEL = Logging.LogMessageType.Warning;

        /// <summary>
        /// The regex used to parse arguments
        /// </summary>
        private static readonly Regex ARGREGEX = new Regex(
            @"(?<arg>(?<=\s|^)(""(?<value>[^""\\]*(?:\\.[^""\\]*)*)""|'(?<value>[^'\\]*(?:\\.[^'\\]*)*)'|(?<value>[^\s]+))\s?)",
            RegexOptions.Compiled | RegexOptions.ExplicitCapture
        );


        private const string STARTUP_OPTION = "run-script-before";
        private const string FINISH_OPTION = "run-script-after";
        private const string FINISH_BACKUP_OPTION = "run-script-post-backup";
        private const string REQUIRED_OPTION = "run-script-before-required";
        private const string TIMEOUT_OPTION = "run-script-timeout";
        private const string ENABLE_ARGUMENTS_OPTION = "run-script-with-arguments";
        /// <summary>
        /// Option used to set the log level for mail reports
        /// </summary>
        private const string OPTION_LOG_LEVEL = "run-script-log-level";
        /// <summary>
        /// Option used to set the log filters for mail reports
        /// </summary>
        private const string OPTION_LOG_FILTER = "run-script-log-filter";

        private const string RESULT_FORMAT_OPTION = "run-script-result-output-format";

        /// <summary>
        /// The internal option holding the source paths of the job, set by the server for every operation.
        /// It matches Library.Main.Options.BACKUP_SOURCES_OPTION, which this project cannot reference.
        /// </summary>
        private const string BACKUP_SOURCES_OPTION = "backup-sources";

        private const string DEFAULT_TIMEOUT = "60s";

        private string? m_requiredScript = null;
        private string? m_startScript = null;
        private string? m_finishScript = null;
        private string? m_finishBackupScript = null;
        private int m_timeout = 0;
        private bool m_enableArguments = false;

        private string? m_operationName;
        private string? m_remoteurl;
        private string[]? m_localpath;
        private IDictionary<string, string?> m_options = null!; // Set by Configure
        private IResultFormatSerializer resultFormatSerializer = null!; // Set by Configure

        /// <summary>
        /// The log scope that should be disposed
        /// </summary>
        private IDisposable? m_logscope;
        /// <summary>
        /// The log storage
        /// </summary>
        private FileBackedStringList m_logstorage = null!; // Set by Configure

        /// <summary>
        /// Gets the priority of the module, used to determine the order in which modules are executed.
        /// </summary>
        public int Priority => 100;

        #region IGenericModule implementation
        /// <summary>
        /// Configures the module with the provided command line options.
        /// </summary>
        /// <param name="commandlineOptions">The command line options dictionary.</param>
        public void Configure(IDictionary<string, string?> commandlineOptions)
        {
            commandlineOptions.TryGetValue(STARTUP_OPTION, out m_startScript);
            commandlineOptions.TryGetValue(REQUIRED_OPTION, out m_requiredScript);
            commandlineOptions.TryGetValue(FINISH_OPTION, out m_finishScript);
            commandlineOptions.TryGetValue(FINISH_BACKUP_OPTION, out m_finishBackupScript);
            m_enableArguments = Utility.Utility.ParseBoolOption(commandlineOptions.AsReadOnly(), ENABLE_ARGUMENTS_OPTION);

            ResultExportFormat resultFormat;
            if (!commandlineOptions.TryGetValue(RESULT_FORMAT_OPTION, out var tmpResultFormat))
            {
                resultFormat = ResultExportFormat.Duplicati;
            }
            else if (!Enum.TryParse(tmpResultFormat, true, out resultFormat))
            {
                resultFormat = ResultExportFormat.Duplicati;
            }

            resultFormatSerializer = ResultFormatSerializerProvider.GetSerializer(resultFormat);

            if (!commandlineOptions.TryGetValue(TIMEOUT_OPTION, out var t))
                t = DEFAULT_TIMEOUT;

            m_timeout = (int)Utility.Timeparser.ParseTimeSpan(t).TotalMilliseconds;

            m_options = commandlineOptions;

            m_options.TryGetValue(OPTION_LOG_FILTER, out var logfilterstring);
            var filter = FilterExpression.ParseLogFilter(logfilterstring);
            var logLevel = Utility.Utility.ParseEnumOption(m_options.AsReadOnly(), OPTION_LOG_LEVEL, DEFAULT_LOG_LEVEL);

            // The result file is the script's input and the script is the operator's egress of choice,
            // so with reduced reporting the captured lines and the result carry log message ids only
            var reducedReporting = Utility.Utility.ParseBoolOption(m_options.AsReadOnly(), Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING);
            if (reducedReporting)
                resultFormatSerializer = new ReducedResultFormatSerializer(resultFormatSerializer);

            m_logstorage = new FileBackedStringList();
            m_logscope = Logging.Log.StartScope(m => m_logstorage.Add(reducedReporting ? Logging.ReducedReportFormat.FormatLogLine(m) : m.AsString(true)), m =>
            {

                if (filter.Matches(m.FilterTag, out var result, out var match))
                    return result;
                else if (m.Level < logLevel)
                    return false;

                return true;
            });
        }

        /// <summary>
        /// Gets the key identifier for this module.
        /// </summary>
        public string Key { get { return "runscript"; } }
        /// <summary>
        /// Gets the display name for this module.
        /// </summary>
        public string DisplayName { get { return Strings.RunScript.DisplayName; } }
        /// <summary>
        /// Gets the description of this module.
        /// </summary>
        public string Description { get { return Strings.RunScript.Description; } }
        /// <summary>
        /// Gets whether this module should be loaded by default.
        /// </summary>
        public bool LoadAsDefault { get { return true; } }

        /// <summary>
        /// Gets the list of supported command line arguments.
        /// </summary>
        public IList<ICommandLineArgument> SupportedCommands
        {
            get
            {
                string[] resultOutputFormatOptions = [ResultExportFormat.Duplicati.ToString(), ResultExportFormat.Json.ToString()];
                return new List<ICommandLineArgument>([
                    new CommandLineArgument(STARTUP_OPTION, CommandLineArgument.ArgumentType.Path, Strings.RunScript.StartupoptionShort, Strings.RunScript.StartupoptionLong),
                    new CommandLineArgument(FINISH_OPTION, CommandLineArgument.ArgumentType.Path, Strings.RunScript.FinishoptionShort, Strings.RunScript.FinishoptionLong),
                    new CommandLineArgument(FINISH_BACKUP_OPTION, CommandLineArgument.ArgumentType.Path, Strings.RunScript.FinishBackupOptionShort, Strings.RunScript.FinishBackupOptionLong),
                    new CommandLineArgument(REQUIRED_OPTION, CommandLineArgument.ArgumentType.Path, Strings.RunScript.RequiredoptionShort, Strings.RunScript.RequiredoptionLong),
                    new CommandLineArgument(ENABLE_ARGUMENTS_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.RunScript.EnableArgumentsShort, Strings.RunScript.EnableArgumentsLong),
                    new CommandLineArgument(RESULT_FORMAT_OPTION,
                        CommandLineArgument.ArgumentType.Enumeration,
                        Strings.RunScript.ResultFormatShort,
                        Strings.RunScript.ResultFormatLong(resultOutputFormatOptions),
                        ResultExportFormat.Duplicati.ToString(),
                        null,
                        resultOutputFormatOptions),
                    new CommandLineArgument(TIMEOUT_OPTION, CommandLineArgument.ArgumentType.Timespan, Strings.RunScript.TimeoutoptionShort, Strings.RunScript.TimeoutoptionLong, DEFAULT_TIMEOUT),

                    new CommandLineArgument(OPTION_LOG_LEVEL, CommandLineArgument.ArgumentType.Enumeration, Strings.ReportHelper.OptionLoglevelShort, Strings.ReportHelper.OptionLoglevelLong, DEFAULT_LOG_LEVEL.ToString(), null, Enum.GetNames(typeof(Logging.LogMessageType))),
                    new CommandLineArgument(OPTION_LOG_FILTER, CommandLineArgument.ArgumentType.String, Strings.ReportHelper.OptionLogfilterShort, Strings.ReportHelper.OptionLogfilterLong),
                ]);
            }
        }
        #endregion

        #region IGenericCallbackModule implementation

        /// <summary>
        /// Called when an operation starts.
        /// </summary>
        /// <param name="operationname">The name of the operation.</param>
        /// <param name="remoteurl">The remote URL.</param>
        /// <param name="localpath">The local paths.</param>
        public void OnStart(string operationname, ref string remoteurl, ref string[]? localpath)
        {
            string? url = remoteurl;

            // The OnFinish method is also called when a script stops the operation
            m_operationName = operationname;
            m_remoteurl = remoteurl;
            m_localpath = localpath;

            if (!string.IsNullOrEmpty(m_requiredScript))
                Execute(m_requiredScript, "BEFORE", operationname, ref url, ref localpath, m_timeout, true, m_enableArguments, m_options, null, null);

            if (!string.IsNullOrEmpty(m_startScript))
                Execute(m_startScript, "BEFORE", operationname, ref url, ref localpath, m_timeout, false, m_enableArguments, m_options, null, null);

            // Save options that might be set by a --run-script-before script so that the OnFinish method
            // references the same values.
            // A script only replaces the URL with a value it printed
            remoteurl = url ?? remoteurl;
            m_remoteurl = remoteurl;
            m_localpath = localpath;
        }

        /// <summary>
        /// Called when an operation finishes.
        /// </summary>
        /// <param name="result">The results of the operation.</param>
        /// <param name="exception">Any exception that occurred.</param>
        public void OnFinish(IBasicResults? result, Exception? exception)
        {
            // Dispose the current log scope
            if (m_logscope != null)
            {
                try { m_logscope.Dispose(); }
                catch { }
                m_logscope = null;
            }

            if (string.IsNullOrEmpty(m_finishScript))
                return;

            ParsedResultType level;
            OperationAbortException? oae = exception as OperationAbortException;
            if (oae != null)
            {
                switch (oae.AbortReason)
                {
                    case OperationAbortReason.Error:
                        level = ParsedResultType.Error;
                        break;
                    case OperationAbortReason.Normal:
                        level = ParsedResultType.Success;
                        break;
                    case OperationAbortReason.Warning:
                        level = ParsedResultType.Warning;
                        break;
                    default:
                        level = ParsedResultType.Unknown;
                        break;
                }
            }
            else if (exception != null)
                level = ParsedResultType.Fatal;
            else if (result != null)
                level = result.ParsedResult;
            else
                level = ParsedResultType.Error;

            using var tmpfile = new TempFile();
            using (var streamWriter = new StreamWriter(tmpfile))
                streamWriter.Write(resultFormatSerializer.Serialize(result, exception, m_logstorage, null));

            Execute(m_finishScript, "AFTER", m_operationName, ref m_remoteurl, ref m_localpath, m_timeout, false, m_enableArguments, m_options, tmpfile, level);
        }

        /// <summary>
        /// Called when the backup operation has completed uploading data,
        /// but before the remote verification is performed.
        /// </summary>
        /// <param name="result">The result object containing backup operation results</param>
        /// <param name="exception">Any exception that occurred during backup, or null</param>
        public void OnFinishBackup(IBasicResults result, Exception? exception)
        {
            if (string.IsNullOrEmpty(m_finishBackupScript))
                return;

            ParsedResultType level;
            if (exception is OperationAbortException oae)
            {
                switch (oae.AbortReason)
                {
                    case OperationAbortReason.Error:
                        level = ParsedResultType.Error;
                        break;
                    case OperationAbortReason.Normal:
                        level = ParsedResultType.Success;
                        break;
                    case OperationAbortReason.Warning:
                        level = ParsedResultType.Warning;
                        break;
                    default:
                        level = ParsedResultType.Unknown;
                        break;
                }
            }
            else if (exception != null)
                level = ParsedResultType.Fatal;
            else if (result != null)
                level = result.ParsedResult;
            else
                level = ParsedResultType.Error;

            using var tmpfile = new TempFile();
            using (var streamWriter = new StreamWriter(tmpfile))
                streamWriter.Write(resultFormatSerializer.Serialize(result, exception, m_logstorage, null));

            Execute(m_finishBackupScript, "POST-BACKUP", m_operationName, ref m_remoteurl, ref m_localpath, m_timeout, false, m_enableArguments, m_options, tmpfile, level);
        }
        #endregion

        /// <summary>
        /// Builds the environment variables passed to the script.
        /// With reduced reporting the script gets the event, the operation, the parsed result, the
        /// result file and the environment metadata options only: the source paths, the remote url
        /// and every other option value are left out, as the script is the operator's egress of choice.
        /// </summary>
        /// <param name="eventname">The event name.</param>
        /// <param name="operationname">The operation name.</param>
        /// <param name="remoteurl">The remote URL.</param>
        /// <param name="localpath">The local paths.</param>
        /// <param name="options">The options dictionary.</param>
        /// <param name="datafile">The data file.</param>
        /// <param name="level">The parsed result level.</param>
        /// <returns>The environment variables to set for the script.</returns>
        internal static Dictionary<string, string?> BuildEnvironment(string eventname, string? operationname, string? remoteurl, string[]? localpath, IDictionary<string, string?> options, string? datafile, ParsedResultType? level)
        {
            var reducedReporting = Utility.Utility.ParseBoolOption(options.AsReadOnly(), Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING);
            var env = new Dictionary<string, string?>();

            foreach (KeyValuePair<string, string?> kv in options)
            {
                if (reducedReporting
                    && !ReportHelper.EXTRA_TEMPLATE_KEYS.Contains(kv.Key)
                    && !string.Equals(kv.Key, Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Passed as DUPLICATI__BACKUP_SOURCES below; on Windows the names would collide
                if (string.Equals(kv.Key, BACKUP_SOURCES_OPTION, StringComparison.OrdinalIgnoreCase))
                    continue;

                env["DUPLICATI__" + kv.Key.Replace('-', '_')] = kv.Value;
            }

            if (!options.ContainsKey("backup-name"))
                env["DUPLICATI__backup_name"] = System.IO.Path.GetFileNameWithoutExtension(Duplicati.Library.Utility.Utility.getEntryAssembly().Location);

            env["DUPLICATI__EVENTNAME"] = eventname;
            env["DUPLICATI__OPERATIONNAME"] = operationname;
            if (level != null)
                env["DUPLICATI__PARSED_RESULT"] = level.Value.ToString();

            if (!reducedReporting)
            {
                env["DUPLICATI__REMOTEURL"] = remoteurl;
                if (localpath != null)
                    env["DUPLICATI__LOCALPATH"] = string.Join(System.IO.Path.PathSeparator.ToString(), localpath);

                // The server passes the sources of the job; a backup started elsewhere has them as its local path
                if (options.TryGetValue(BACKUP_SOURCES_OPTION, out var backupSources) && backupSources != null)
                    env["DUPLICATI__BACKUP_SOURCES"] = backupSources;
                else if (localpath != null && string.Equals(operationname, nameof(OperationMode.Backup), StringComparison.OrdinalIgnoreCase))
                    env["DUPLICATI__BACKUP_SOURCES"] = string.Join(System.IO.Path.PathSeparator.ToString(), localpath);
            }

            if (!string.IsNullOrEmpty(datafile))
                env["DUPLICATI__RESULTFILE"] = datafile;

            return env;
        }

        /// <summary>
        /// Gets the path to Windows PowerShell, which is part of every supported Windows version
        /// </summary>
        /// <returns>The full path to powershell.exe, or the bare name if it is not in the system folder</returns>
        private static string GetWindowsPowerShellPath()
        {
            var path = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return System.IO.File.Exists(path) ? path : "powershell.exe";
        }

        /// <summary>
        /// Executes the script.
        /// </summary>
        /// <param name="scriptpath">The path to the script.</param>
        /// <param name="eventname">The event name.</param>
        /// <param name="operationname">The operation name.</param>
        /// <param name="remoteurl">The remote URL.</param>
        /// <param name="localpath">The local paths.</param>
        /// <param name="timeout">The timeout in milliseconds.</param>
        /// <param name="requiredScript">Whether the script is required.</param>
        /// <param name="enableArguments">Whether to enable arguments.</param>
        /// <param name="options">The options dictionary.</param>
        /// <param name="datafile">The data file.</param>
        /// <param name="level">The parsed result level.</param>
        private static void Execute(string scriptpath, string eventname, string? operationname, ref string? remoteurl, ref string[]? localpath, int timeout, bool requiredScript, bool enableArguments, IDictionary<string, string?> options, string? datafile, ParsedResultType? level)
        {
            try
            {
                var arguments = new List<string>();
                if (enableArguments)
                {
                    var args = ARGREGEX.Matches(scriptpath);
                    if (args.Any())
                    {
                        arguments = args.AsEnumerable().Select(m => m.Groups["value"].Value).ToList();
                        scriptpath = arguments[0];
                        arguments.RemoveAt(0);
                    }
                }

                var executable = scriptpath;
                if (OperatingSystem.IsWindows() && string.Equals(System.IO.Path.GetExtension(scriptpath), ".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    // Windows cannot start a PowerShell script directly, so it is handed to Windows PowerShell
                    arguments.InsertRange(0, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptpath]);
                    executable = GetWindowsPowerShellPath();
                }

                var psi = new System.Diagnostics.ProcessStartInfo(executable, arguments)
                {
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = false
                };

                foreach (var kv in BuildEnvironment(eventname, operationname, remoteurl, localpath, options, datafile, level))
                    psi.EnvironmentVariables[kv.Key] = kv.Value;

                string? stderr = null;
                string? stdout = null;

                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("The script was not started"))
                {
                    var cs = new ConsoleDataHandler(p);

                    if (timeout <= 0)
                        p.WaitForExit();
                    else
                        p.WaitForExit(timeout);

                    if (requiredScript)
                    {
                        if (!p.HasExited)
                            throw new UserInformationException(Strings.RunScript.ScriptTimeoutError(scriptpath), "RunScriptTimeout");
                        else if (p.ExitCode != 0)
                        {
                            // Report what the script wrote, as that usually explains the failure
                            cs.WaitForCompletion();
                            SendStdOutToLogs(cs.StandardOutput);
                            throw new UserInformationException(Strings.RunScript.ExitCodeError(scriptpath, p.ExitCode, cs.StandardError.Trim()), "RunScriptInvalidExitCode");
                        }
                    }

                    if (p.HasExited)
                    {
                        cs.WaitForCompletion();

                        stderr = cs.StandardError;
                        stdout = cs.StandardOutput;

                        SendStdOutToLogs(stdout);

                        if (p.ExitCode != 0)
                        {
                            if (!requiredScript)
                            {
                                // We log a warning or an error depending on the exit code
                                switch (p.ExitCode)
                                {
                                    case 0:
                                    case 1:
                                        // No messages here
                                        break;

                                    case 2:
                                    case 3:
                                        Logging.Log.WriteWarningMessage(LOGTAG, "InvalidExitCode", null, Strings.RunScript.ExitCodeError(scriptpath, p.ExitCode, stderr));
                                        stderr = null;
                                        break;

                                    case 4:
                                    case 5:
                                    default:
                                        Logging.Log.WriteErrorMessage(LOGTAG, "InvalidExitCode", null, Strings.RunScript.ExitCodeError(scriptpath, p.ExitCode, stderr));
                                        stderr = null;
                                        break;
                                }

                                // If this is the start event, we abort the backup
                                if (eventname == "BEFORE")
                                {
                                    switch (p.ExitCode)
                                    {
                                        case 0: // OK, run operation
                                        case 2: // Warning, run operation
                                        case 4: // Error, run operation
                                            break;
                                        case 1: // OK, don't run operation
                                            throw new OperationAbortException(OperationAbortReason.Normal, Strings.RunScript.InvalidExitCodeError(scriptpath, p.ExitCode));
                                        case 3: // Warning, don't run operation
                                            throw new OperationAbortException(OperationAbortReason.Warning, Strings.RunScript.InvalidExitCodeError(scriptpath, p.ExitCode));
                                        default: // Error don't run operation
                                            throw new OperationAbortException(OperationAbortReason.Error, Strings.RunScript.InvalidExitCodeError(scriptpath, p.ExitCode));
                                    }
                                }
                            }
                            else
                                Logging.Log.WriteWarningMessage(LOGTAG, "InvalidExitCode", null, Strings.RunScript.InvalidExitCodeError(scriptpath, p.ExitCode));
                        }
                    }
                    else
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "ScriptTimeout", null, Strings.RunScript.ScriptTimeoutError(scriptpath));
                    }
                }

                if (!string.IsNullOrEmpty(stderr))
                    Logging.Log.WriteWarningMessage(LOGTAG, "StdErrorNotEmpty", null, Strings.RunScript.StdErrorReport(scriptpath, stderr));

                //We only allow setting parameters on startup
                if (eventname == "BEFORE" && stdout != null)
                {
                    foreach (string rawline in stdout.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = rawline.Trim();
                        if (!line.StartsWith("--", StringComparison.Ordinal))
                            continue; //Ignore anything that does not start with --

                        line = line.Substring(2);
                        int lix = line.IndexOf('=');
                        if (lix == 0) //Skip --= as that makes no sense
                            continue;

                        string key;
                        string value;

                        if (lix < 0)
                        {
                            key = line.Trim();
                            value = "";
                        }
                        else
                        {
                            key = line.Substring(0, lix).Trim();
                            value = line.Substring(lix + 1).Trim();

                            if (value.Length >= 2 && value.StartsWith("\"", StringComparison.Ordinal) && value.EndsWith("\"", StringComparison.Ordinal))
                                value = value.Substring(1, value.Length - 2);
                        }

                        if (string.Equals(key, "remoteurl", StringComparison.OrdinalIgnoreCase))
                        {
                            remoteurl = value;
                        }
                        else if (string.Equals(key, "localpath", StringComparison.OrdinalIgnoreCase))
                        {
                            localpath = value.Split(System.IO.Path.PathSeparator);
                        }
                        else if (
                            string.Equals(key, "eventname", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(key, "operationname", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(key, "main-action", StringComparison.OrdinalIgnoreCase) ||
                            key == ""
                        )
                        {
                            //Ignore
                        }
                        else
                            options[key] = value;
                    }
                }
            }
            catch (OperationAbortException)
            {
                // Do not log this, it is already logged
                throw;
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "ScriptExecuteError", ex, Strings.RunScript.ScriptExecuteError(scriptpath, ex.Message));
                if (requiredScript)
                    throw;
            }
        }

        /// <summary>
        /// Helper class to extract output from the program
        /// </summary>
        private class ConsoleDataHandler
        {
            public ConsoleDataHandler(System.Diagnostics.Process p)
            {
                m_task = Task.WhenAll(
                    Task.Run(() => ReadAsync(p.StandardOutput, m_output)),
                    Task.Run(() => ReadAsync(p.StandardError, m_error))
                );
            }

            /// <summary>
            /// Collects the text as it arrives, because the stream stays open
            /// for as long as a program that was started by the script is running
            /// </summary>
            private static async Task ReadAsync(System.IO.StreamReader reader, StringBuilder target)
            {
                var buffer = new char[4096];
                int read;
                while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    lock (target)
                        target.Append(buffer, 0, read);
            }

            private static string GetText(StringBuilder source)
            {
                lock (source)
                    return source.ToString();
            }

            private readonly Task m_task;
            private readonly StringBuilder m_output = new();
            private readonly StringBuilder m_error = new();
            public string StandardOutput => GetText(m_output);
            public string StandardError => GetText(m_error);
            public void WaitForCompletion()
            {
                // NOTE: This is ugly, but there is a race where "HasExited" is set,
                // but the stdout/stderr streams have not yet completed.
                // If we wait a little here, we eventually get the data.
                // If the streams have completed we do not wait.
                m_task.Wait(TimeSpan.FromSeconds(5));
            }
        }

        /// <summary>
        /// Define the log actions for the different prefixes
        /// </summary>
        private static readonly Dictionary<string, Action<string>> LogActions = new()
        {
            ["LOG:WARN"] = msg => Log.WriteWarningMessage(LOGTAG, "ScriptOutput", null, msg),
            ["LOG:ERROR"] = msg => Log.WriteErrorMessage(LOGTAG, "ScriptOutput", null, msg),
            ["LOG:INFO"] = msg => Log.WriteInformationMessage(LOGTAG, "ScriptOutput", msg)
        };

        /// <summary>
        /// Parses the STDOUT of the script and sends it to the logs according to the prefix
        /// </summary>
        /// <param name="stdout">Captured stdout stream from the process</param>
        private static void SendStdOutToLogs(string stdout)
        {
            if (String.IsNullOrWhiteSpace(stdout))
                return;
            // Explicit CR/LF types for all OSes instead of Environment.NewLine in case stdout producer
            // script explicitly uses a different line ending from the OS the process is ran on.
            foreach (var line in stdout.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var prefix = LogActions.Keys.FirstOrDefault(p => line.StartsWith(p));
                if (prefix == null) continue;
                var message = line.Substring(prefix.Length).Trim();
                LogActions[prefix](message);
            }
        }
    }
}

