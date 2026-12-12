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
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Modules.Builtin
{
    /// <summary>
    /// A reporting module that periodically posts the current operation status to a
    /// remote URL as JSON. While an operation is running the engine pushes progress
    /// snapshots at a fixed cadence (see <see cref="IReportModule.OnProgressTickAsync"/>);
    /// this module posts an update at most once every <c>--http-report-status-interval</c>
    /// (default 30 seconds), including the latest progress snapshot, the counts of
    /// backend events and log entries observed so far, and the last few log lines.
    /// </summary>
    public class HttpReportStatus : IReportModule, IGenericCallbackModule, IOptionActivatedModule, IDisposable
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<HttpReportStatus>();

        #region Option names

        /// <summary>
        /// Option used to specify the remote URL to post status reports to.
        /// </summary>
        private const string OPTION_URL = "http-report-status-url";

        /// <summary>
        /// Option used to specify the interval between status reports.
        /// </summary>
        private const string OPTION_INTERVAL = "http-report-status-interval";

        /// <summary>
        /// Option used to specify the maximum number of recent log lines included in each report.
        /// </summary>
        private const string OPTION_MAX_LOG_LINES = "http-report-status-max-log-lines";

        /// <summary>
        /// Option used to accept any SSL certificate.
        /// </summary>
        private const string OPTION_ACCEPT_ANY_CERTIFICATE = "http-report-status-accept-any-ssl-certificate";

        /// <summary>
        /// Option used to accept a specific SSL certificate hash.
        /// </summary>
        private const string OPTION_ACCEPT_SPECIFIED_CERTIFICATE = "http-report-status-accept-specified-ssl-hash";

        /// <summary>
        /// Option used to ignore certificate revocation check failures.
        /// </summary>
        private const string OPTION_IGNORE_REVOCATION_FAILURE = "http-report-status-ignore-revocation-failure";

        /// <summary>
        /// The module-specific option used to disable path redaction in the buffered log
        /// lines. Mirrors the global <c>allow-paths-in-log-messages</c> option used by the
        /// reporting helpers.
        /// </summary>
        private const string OPTION_ALLOW_PATHS_IN_LOG_MESSAGES = "http-report-status-allow-paths-in-log-messages";

        /// <summary>
        /// The global option used to disable path redaction in log messages, mirrored
        /// from <c>Options.cs</c> / <c>ReportHelper</c>. The module-specific option takes
        /// precedence, falling back to this global setting when not set.
        /// </summary>
        private const string OPTION_GLOBAL_ALLOW_PATHS_IN_LOG_MESSAGES = "allow-paths-in-log-messages";

        /// <summary>
        /// The module-specific option that reduces status reports to log message ids, mirroring
        /// the global <c>reduced-reporting</c> option. The module-specific option can only switch
        /// reduced reporting on; it cannot switch off a global setting that is on.
        /// </summary>
        private const string OPTION_REDUCED_REPORTING = "http-report-status-reduced-reporting";

        #endregion

        #region Defaults

        /// <summary>
        /// The default interval between status reports.
        /// </summary>
        private const string DEFAULT_INTERVAL = "30s";

        /// <summary>
        /// The default maximum number of recent log lines to include.
        /// </summary>
        private const int DEFAULT_MAX_LOG_LINES = 20;

        #endregion

        /// <summary>
        /// The module key, used to activate or deactivate the module on the commandline.
        /// </summary>
        public string Key => "httpreportstatus";

        /// <inheritdoc />
        public IReadOnlyCollection<string> ActivatingOptions => [OPTION_URL];

        /// <summary>
        /// A localized string describing the module with a friendly name.
        /// </summary>
        public string DisplayName => Strings.HttpReportStatus.DisplayName;

        /// <summary>
        /// A localized description of the module.
        /// </summary>
        public string Description => Strings.HttpReportStatus.Description;

        /// <summary>
        /// The module is loaded, but inactive unless a url has been set
        /// </summary>
        public bool LoadAsDefault => true;

        /// <summary>
        /// Gets a list of supported commandline arguments.
        /// </summary>
        public IList<ICommandLineArgument> SupportedCommands =>
        [
            new CommandLineArgument(OPTION_URL, CommandLineArgument.ArgumentType.String, Strings.HttpReportStatus.UrlShort, Strings.HttpReportStatus.UrlLong),
            new CommandLineArgument(OPTION_INTERVAL, CommandLineArgument.ArgumentType.Timespan, Strings.HttpReportStatus.IntervalShort, Strings.HttpReportStatus.IntervalLong, DEFAULT_INTERVAL),
            new CommandLineArgument(OPTION_MAX_LOG_LINES, CommandLineArgument.ArgumentType.Integer, Strings.HttpReportStatus.MaxLogLinesShort, Strings.HttpReportStatus.MaxLogLinesLong, DEFAULT_MAX_LOG_LINES.ToString()),
            new CommandLineArgument(OPTION_ACCEPT_ANY_CERTIFICATE, CommandLineArgument.ArgumentType.Boolean, Strings.HttpReportStatus.AcceptAnyCertificateShort, Strings.HttpReportStatus.AcceptAnyCertificateLong),
            new CommandLineArgument(OPTION_ACCEPT_SPECIFIED_CERTIFICATE, CommandLineArgument.ArgumentType.String, Strings.HttpReportStatus.AcceptSpecifiedCertificateShort, Strings.HttpReportStatus.AcceptSpecifiedCertificateLong),
            new CommandLineArgument(OPTION_IGNORE_REVOCATION_FAILURE, CommandLineArgument.ArgumentType.Boolean, Strings.HttpReportStatus.IgnoreRevocationFailureShort, Strings.HttpReportStatus.IgnoreRevocationFailureLong, "false"),
            new CommandLineArgument(OPTION_ALLOW_PATHS_IN_LOG_MESSAGES, CommandLineArgument.ArgumentType.Boolean, Strings.HttpReportStatus.AllowPathsInLogMessagesShort, Strings.HttpReportStatus.AllowPathsInLogMessagesLong, "false"),
            new CommandLineArgument(OPTION_REDUCED_REPORTING, CommandLineArgument.ArgumentType.Boolean, Strings.HttpReportStatus.ReducedReportingShort, Strings.HttpReportStatus.ReducedReportingLong, "false"),
        ];

        /// <summary>
        /// The remote URLs to post status reports to.
        /// </summary>
        private string[]? m_urls;

        /// <summary>
        /// The HTTP handler created during <see cref="Configure"/>, owned by
        /// <see cref="m_httpClient"/> and disposed with it when the module is disposed.
        /// </summary>
        private HttpClientHandler? m_httpHandler;

        /// <summary>
        /// The HTTP client created during <see cref="Configure"/>, reused for every post
        /// and disposed when the module is disposed.
        /// </summary>
        private HttpClient? m_httpClient;

        /// <summary>
        /// The interval between status reports.
        /// </summary>
        private TimeSpan m_interval;

        /// <summary>
        /// The maximum number of recent log lines to include in each report.
        /// </summary>
        private int m_maxLogLines;

        /// <summary>
        /// Whether status reports are reduced to log message ids (reduced reporting).
        /// </summary>
        private bool m_reducedReporting;

        /// <summary>
        /// True if paths are allowed in the buffered log lines (i.e. not redacted).
        /// </summary>
        private bool m_allowPathsInLogMessages;

        /// <summary>
        /// A read-only copy of the commandline options, used to look up optional overrides
        /// for the report metadata (e.g. <c>machine-id</c>, <c>backup-id</c>), mirroring
        /// <see cref="ReportHelper"/>.
        /// </summary>
        private IReadOnlyDictionary<string, string?>? m_options;

        /// <summary>
        /// The operation name reported in <see cref="OnOperationStartedAsync"/>.
        /// </summary>
        private string? m_operationName;

        /// <summary>
        /// The remote backend URL, captured in <see cref="OnStart"/> and used to compute
        /// the backup id and destination type, mirroring <see cref="ReportHelper"/>.
        /// </summary>
        private string? m_remoteUrl;

        /// <summary>
        /// The time the operation started, in UTC.
        /// </summary>
        private DateTime m_operationStarted;

        /// <summary>
        /// The number of backend events observed so far.
        /// </summary>
        private int m_backendEvents;

        /// <summary>
        /// The number of log entries observed so far.
        /// </summary>
        private int m_logEntries;

        /// <summary>
        /// The most recent progress snapshot observed.
        /// </summary>
        private ReportProgressSnapshot? m_latestSnapshot;

        /// <summary>
        /// A ring buffer of the most recent log lines observed.
        /// </summary>
        private readonly LinkedList<string> m_recentLogLines = new();

        /// <summary>
        /// The time the next status report may be sent.
        /// </summary>
        private DateTime m_nextReportTime;

        /// <summary>
        /// The lazily-computed environment metadata. The metadata only depends on the
        /// options and the remote URL (both fixed before an operation starts), so it is
        /// computed once per operation and reused across every report.
        /// </summary>
        private Lazy<ReportMetadata>? m_metadata;

        /// <summary>
        /// Lock protecting the mutable counters and buffers.
        /// </summary>
        private readonly object m_lock = new();

        /// <summary>
        /// JSON serializer options that emit property names in camelCase.
        /// </summary>
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>
        /// Configures the module from the commandline options. The module is only
        /// active when <c>--http-report-status-url</c> is set.
        /// </summary>
        /// <param name="commandlineOptions">A set of commandline options passed to Duplicati.</param>
        public void Configure(IDictionary<string, string?> commandlineOptions)
        {
            commandlineOptions.TryGetValue(OPTION_URL, out var url);
            if (string.IsNullOrWhiteSpace(url))
            {
                // Without a URL there is nothing to report to; leave the module inactive.
                m_urls = [];
            }
            else
            {
                m_urls = url
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct()
                    .ToArray();
            }

            if (!IsActive)
                return;

            // Keep a read-only copy of the options so BuildMetadata can honor optional
            // overrides (machine-id, backup-id, backup-name, machine-name) like ReportHelper.
            m_options = commandlineOptions.AsReadOnly();

            m_interval = Utility.Utility.ParseTimespanOption(m_options, OPTION_INTERVAL, DEFAULT_INTERVAL);
            if (m_interval <= TimeSpan.Zero)
                m_interval = TimeSpan.FromSeconds(30);

            m_maxLogLines = Utility.Utility.ParseIntOption(m_options, OPTION_MAX_LOG_LINES, DEFAULT_MAX_LOG_LINES);
            if (m_maxLogLines < 0)
                m_maxLogLines = DEFAULT_MAX_LOG_LINES;

            var acceptAnyCertificate = Utility.Utility.ParseBoolOption(m_options, OPTION_ACCEPT_ANY_CERTIFICATE);
            var acceptSpecificCertificatesString = m_options.GetValueOrDefault(OPTION_ACCEPT_SPECIFIED_CERTIFICATE);
            var acceptSpecificCertificates = string.IsNullOrWhiteSpace(acceptSpecificCertificatesString)
                ? null
                : acceptSpecificCertificatesString.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            var ignoreRevocationFailure = Utility.Utility.ParseBoolOption(m_options, OPTION_IGNORE_REVOCATION_FAILURE);

            m_httpHandler = new HttpClientHandler();
            HttpClientHelper.ConfigureHandlerCertificateValidator(m_httpHandler, acceptAnyCertificate, acceptSpecificCertificates, ignoreRevocationFailure);
            m_httpClient = new HttpClient(m_httpHandler);

            // Paths in log lines are redacted by default. The module-specific option takes
            // precedence and falls back to the global allow-paths-in-log-messages setting,
            // mirroring the behavior of the other reporting modules (see ReportHelper).
            if (m_options.ContainsKey(OPTION_ALLOW_PATHS_IN_LOG_MESSAGES))
                m_allowPathsInLogMessages = Utility.Utility.ParseBoolOption(m_options, OPTION_ALLOW_PATHS_IN_LOG_MESSAGES);
            else
                m_allowPathsInLogMessages = Utility.Utility.ParseBoolOption(m_options, OPTION_GLOBAL_ALLOW_PATHS_IN_LOG_MESSAGES);

            // Reduced reports carry log message ids only. Either option switches it on; the
            // module-specific option cannot switch off the global setting, which the server
            // enforces and a per-backup option must not be able to override
            m_reducedReporting = Utility.Utility.ParseBoolOption(m_options, Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING)
                || Utility.Utility.ParseBoolOption(m_options, OPTION_REDUCED_REPORTING);

            // A reduced report never carries a filename
            if (m_reducedReporting)
                m_allowPathsInLogMessages = false;
        }

        /// <summary>
        /// Captures the operation name, remote backend URL and local paths. The remote URL
        /// is used to compute the backup id and destination type included in each report,
        /// mirroring <see cref="ReportHelper.OnStart"/>.
        /// </summary>
        /// <param name="operationname">The full name of the operation.</param>
        /// <param name="remoteurl">The remote backend url.</param>
        /// <param name="localpath">The local path, if required.</param>
        public void OnStart(string operationname, ref string remoteurl, ref string[]? localpath)
        {
            m_operationName = operationname;
            m_remoteUrl = remoteurl;
        }

        /// <summary>
        /// No-op; completion is reported via <see cref="OnOperationCompletedAsync"/> instead.
        /// </summary>
        /// <param name="result">The result object.</param>
        /// <param name="exception">The exception that stopped the operation, or null.</param>
        public void OnFinish(IBasicResults? result, Exception? exception)
        {
            // Completion is handled by the IReportModule lifecycle; nothing to do here.
        }

        /// <summary>
        /// The one form of a log entry the module sends: the reduced line, the full message when
        /// paths are allowed, and the redacted message otherwise.
        /// </summary>
        public ReportLogContent RequestedLogContent
            => m_reducedReporting
                ? ReportLogContent.ReducedMessage
                : m_allowPathsInLogMessages
                    ? ReportLogContent.Message
                    : ReportLogContent.RedactedMessage;

        /// <inheritdoc />
        public Task OnOperationStartedAsync(string operationName, IBasicResults result, CancellationToken cancellationToken)
        {
            if (!IsActive)
                return Task.CompletedTask;

            lock (m_lock)
            {
                m_operationName = operationName ?? "Operation";
                m_operationStarted = DateTime.UtcNow;
                m_backendEvents = 0;
                m_logEntries = 0;
                m_latestSnapshot = null;
                m_recentLogLines.Clear();
                m_nextReportTime = DateTime.UtcNow;
                m_metadata = new Lazy<ReportMetadata>(() => BuildMetadata(), isThreadSafe: true);
            }

            return PostAsync(BuildReport("Started", null), cancellationToken);
        }

        /// <inheritdoc />
        public async Task OnOperationCompletedAsync(IBasicResults? result, Exception? exception, CancellationToken cancellationToken)
        {
            if (!IsActive)
                return;

            // Refresh the snapshot with the final result so the completed report is accurate.
            lock (m_lock)
            {
                m_latestSnapshot = new ReportProgressSnapshot(
                    "Complete",
                    1f,
                    0, 0, 0, 0, false,
                    null, 0, 0,
                    Array.Empty<ReportBackendEvent>());
            }

            // The error message is content: reduced reports carry the exception type and help id only,
            // and the others get the same path redaction as the log lines
            var errorMessage = exception == null
                ? GetResultErrorMessage(result)
                : m_reducedReporting
                    ? Logging.ReducedReportFormat.FormatException(exception)
                    : RedactPathsUnlessAllowed(exception.Message);

            var report = BuildReport(exception == null ? "Completed" : "Failed", errorMessage);
            await PostAsync(report, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Describes the errors of an operation that finished without throwing. Such an operation
        /// can still have failed: a restore that could not restore a file reports it as an error
        /// in its results and returns normally, and would otherwise be reported as completed with
        /// nothing wrong. The paths in the error are redacted like the log lines, and a reduced
        /// report carries the number of errors only, as the error itself is message text.
        /// </summary>
        /// <param name="result">The results of the operation, or <c>null</c> if there are none.</param>
        /// <returns>The error message, or <c>null</c> if the operation reported no errors.</returns>
        private string? GetResultErrorMessage(IBasicResults? result)
        {
            if (result == null || result.ParsedResult is not (ParsedResultType.Error or ParsedResultType.Fatal))
                return null;

            var errors = result.Errors.ToList();
            if (m_reducedReporting || errors.Count != 1)
                return $"Got {errors.Count} error(s)";

            return RedactPathsUnlessAllowed(errors[0]);
        }

        /// <summary>
        /// Redacts the paths in a text sent in the report, unless the user has allowed paths in
        /// log messages, following the same rule as the buffered log lines.
        /// </summary>
        /// <param name="text">The text to redact.</param>
        /// <returns>The text, with its paths redacted unless paths are allowed.</returns>
        private string RedactPathsUnlessAllowed(string text)
            => m_allowPathsInLogMessages
                ? text
                : SensitiveDataFilter.RedactPaths(text);

        /// <inheritdoc />
        public Task OnBackendEventAsync(ReportBackendEvent evt, CancellationToken cancellationToken)
        {
            if (!IsActive)
                return Task.CompletedTask;

            lock (m_lock)
                m_backendEvents++;

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task OnLogEntryAsync(ReportLogEntry entry, CancellationToken cancellationToken)
        {
            if (!IsActive || entry == null)
                return Task.CompletedTask;

            lock (m_lock)
            {
                m_logEntries++;
                // Reduced reports keep the timestamp, filter tag and exception type only.
                // Otherwise, redact paths in the buffered log line unless the user has explicitly
                // allowed paths in log messages, mirroring the reporting helpers.
                var line = m_reducedReporting
                    // The sender computes the reduced line from the exception itself; without it only
                    // the exception type can be recovered from the text
                    ? (entry.ReducedMessage ?? Logging.ReducedReportFormat.FormatLogLine(entry.Timestamp, entry.Tag, Logging.ReducedReportFormat.ExceptionTypeNameFromText(entry.Exception)))
                    : m_allowPathsInLogMessages
                        ? entry.Message
                        : (entry.RedactedMessage ?? (entry.Message == null ? null : SensitiveDataFilter.RedactPaths(entry.Message)));

                // A sender that did not supply the requested form leaves nothing to report for the entry
                if (line == null)
                    return Task.CompletedTask;

                m_recentLogLines.AddLast(line);
                while (m_recentLogLines.Count > m_maxLogLines)
                    m_recentLogLines.RemoveFirst();
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task OnProgressTickAsync(ReportProgressSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (!IsActive)
                return Task.CompletedTask;

            bool shouldReport;
            lock (m_lock)
            {
                m_latestSnapshot = snapshot;
                shouldReport = DateTime.UtcNow >= m_nextReportTime;
                if (shouldReport)
                    m_nextReportTime = DateTime.UtcNow + m_interval;
            }

            if (!shouldReport)
                return Task.CompletedTask;

            return PostAsync(BuildReport("Progress", null), cancellationToken);
        }

        /// <summary>
        /// Gets a value indicating whether the module is configured with a target URL.
        /// </summary>
        /// <inheritdoc />
        /// <remarks>The module is only active when a target URL has been configured,
        /// so that no per-event interception happens unless there is somewhere to
        /// report to.</remarks>
        public bool IsActive => m_urls != null && m_urls.Length > 0;

        /// <summary>
        /// Computes the environment metadata included in each report, mirroring the
        /// template keys resolved by <see cref="ReportHelper.GetDefaultValue"/>. The
        /// remote URL captured in <see cref="OnStart"/> drives the backup id, the
        /// destination type and the destination host suffix.
        /// </summary>
        /// <returns>The metadata for the current report.</returns>
        private ReportMetadata BuildMetadata()
            => new ReportMetadata
            {
                DuplicatiVersion = UpdaterManager.SelfVersion.Version,
                MachineId = OptionOrDefault("machine-id", () => DataFolderManager.GetMachineID(probeOnly: true)),
                BackupId = OptionOrDefault("backup-id", () => Utility.Utility.CalculateBackupId(m_remoteUrl)),
                BackupName = OptionOrDefault("backup-name", () => System.IO.Path.GetFileNameWithoutExtension(Utility.Utility.getEntryAssembly().Location)),
                MachineName = OptionOrDefault("machine-name", () => DataFolderManager.MachineName),
                DestinationType = Utility.Utility.GuessScheme(m_remoteUrl) ?? "file",
                DestinationHostSuffix = Utility.Utility.GuessHostSuffixSafe(m_remoteUrl),
                InstallationType = UpdaterManager.PackageTypeId,
                EntryAssembly = PackageHelper.EntryAssemblyName,
                OperatingSystem = UpdaterManager.OperatingSystemName,
                OperatingSystemDetailed = OSInfoHelper.PlatformString,
            };

        /// <summary>
        /// Returns the configured value for the given option key, or the lazily evaluated
        /// default when the option is absent or empty. Used to honor user-supplied overrides
        /// for the report metadata, mirroring <see cref="ReportHelper"/>. The default is only
        /// evaluated when the option is not set, so an explicit option value never triggers
        /// the fallback (which may read machine state such as the data folder machine ID).
        /// </summary>
        /// <param name="key">The option key to look up.</param>
        /// <param name="defaultValue">A factory for the default value to use when the option is not set.</param>
        /// <returns>The option value, or the default.</returns>
        private string OptionOrDefault(string key, Func<string> defaultValue)
        {
            if (m_options != null && m_options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
            return defaultValue();
        }

        /// <summary>
        /// Builds the JSON-serializable status report from the current state.
        /// </summary>
        /// <param name="status">The status label for this report (e.g. <c>Started</c>, <c>Progress</c>, <c>Completed</c>).</param>
        /// <param name="errorMessage">An error message to include, or <c>null</c>.</param>
        /// <returns>A status report ready to be serialized and posted.</returns>
        private StatusReport BuildReport(string status, string? errorMessage)
        {
            lock (m_lock)
            {
                return new StatusReport
                {
                    Operation = m_operationName,
                    Status = status,
                    StartedUtc = m_operationStarted,
                    ReportedUtc = DateTime.UtcNow,
                    ErrorMessage = errorMessage,
                    IsCompleted = status is "Completed" or "Failed",
                    BackendEvents = m_backendEvents,
                    LogEntries = m_logEntries,
                    Progress = m_latestSnapshot == null ? null : new ProgressSnapshot(m_latestSnapshot, m_allowPathsInLogMessages),
                    RecentLogLines = [.. m_recentLogLines],
                    // Metadata is lazily computed once per operation (see OnOperationStartedAsync)
                    // since it only depends on the options and remote URL.
                    Metadata = m_metadata?.Value,
                };
            }
        }

        /// <summary>
        /// Posts the given status report to the configured URL as JSON. Failures are
        /// logged but never propagated to the caller.
        /// </summary>
        /// <param name="report">The report to post.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        private async Task PostAsync(StatusReport report, CancellationToken cancellationToken)
        {
            if (report == null)
                return;

            string json;
            try
            {
                json = JsonSerializer.Serialize(report, typeof(StatusReport), SerializerOptions);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteMessage(Logging.LogMessageType.Information, LOGTAG, "HttpReportStatusSendError", ex, "Failed to post status report to {0}: {1}", string.Join(", ", m_urls ?? []), ex.Message);
                return;
            }

            // Post to every URL, so a failing one does not stop the others
            foreach (var url in m_urls ?? [])
            {
                try
                {
                    await SendAsync(url, json, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteMessage(Logging.LogMessageType.Information, LOGTAG, "HttpReportStatusSendError", ex, "Failed to post status report to {0}: {1}", url, ex.Message);
                    if (cancellationToken.IsCancellationRequested)
                        return;
                }
            }
        }

        /// <summary>
        /// Sends the JSON body to the configured URL. This is virtual so tests can
        /// intercept the request without performing real network I/O.
        /// </summary>
        /// <param name="url">The url to POST to.</param>
        /// <param name="json">The JSON body to send.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        protected virtual async Task SendAsync(string url, string json, CancellationToken cancellationToken)
        {
            if (m_httpClient == null)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "MissingHttpClient", null, "HttpClient was not initialized?");
                return;
            }

            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await m_httpClient.PostAsync(new Uri(url), content, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }

        /// <summary>
        /// Disposes the handler created during <see cref="Configure"/>.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes managed and unmanaged resources.
        /// </summary>
        /// <param name="disposing"><c>true</c> when disposing managed resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
                return;

            try { m_httpClient?.Dispose(); }
            catch { }
            m_httpClient = null;
            m_httpHandler = null;
        }

        /// <summary>
        /// The JSON status report posted to the remote URL.
        /// </summary>
        public sealed class StatusReport
        {
            /// <summary>The operation name.</summary>
            public string? Operation { get; set; }

            /// <summary>The status label for this report.</summary>
            public string? Status { get; set; }

            /// <summary>The time the operation started, in UTC.</summary>
            public DateTime StartedUtc { get; set; }

            /// <summary>The time this report was generated, in UTC.</summary>
            public DateTime ReportedUtc { get; set; }

            /// <summary>An error message, if the operation failed.</summary>
            public string? ErrorMessage { get; set; }

            /// <summary><c>true</c> once the operation has finished running (Completed/Failed).</summary>
            public bool IsCompleted { get; set; }

            /// <summary>The number of backend events observed so far.</summary>
            public int BackendEvents { get; set; }

            /// <summary>The number of log entries observed so far.</summary>
            public int LogEntries { get; set; }

            /// <summary>The latest progress snapshot, or <c>null</c>.</summary>
            public ProgressSnapshot? Progress { get; set; }

            /// <summary>The most recent log lines observed.</summary>
            public List<string>? RecentLogLines { get; set; }

            /// <summary>Environment metadata included in every report.</summary>
            public ReportMetadata? Metadata { get; set; }
        }

        /// <summary>
        /// Environment metadata included in every status report, mirroring the template
        /// keys resolved by <see cref="ReportHelper.GetDefaultValue"/>.
        /// </summary>
        public sealed class ReportMetadata
        {
            /// <summary>The running Duplicati version.</summary>
            public string? DuplicatiVersion { get; set; }

            /// <summary>The stable machine id.</summary>
            public string? MachineId { get; set; }

            /// <summary>A stable id derived from the backup's remote URL.</summary>
            public string? BackupId { get; set; }

            /// <summary>The backup name (entry assembly name).</summary>
            public string? BackupName { get; set; }

            /// <summary>The machine name.</summary>
            public string? MachineName { get; set; }

            /// <summary>The destination type (the remote URL scheme).</summary>
            public string? DestinationType { get; set; }

            /// <summary>A safe destination host suffix (known public cloud only), or null.</summary>
            public string? DestinationHostSuffix { get; set; }

            /// <summary>The installation type (e.g. package type id).</summary>
            public string? InstallationType { get; set; }

            /// <summary>The entry assembly name of the top-level executable that runs the operation (e.g. <c>Duplicati.CommandLine</c>, <c>Duplicati.GUI.TrayIcon</c>, <c>Duplicati.Server</c>, <c>Duplicati.Service</c>, <c>Duplicati.WindowsService</c>, <c>Duplicati.Agent</c>).</summary>
            public string? EntryAssembly { get; set; }

            /// <summary>The operating system name (e.g. <c>Windows</c>, <c>Linux</c>, <c>MacOS</c>).</summary>
            public string? OperatingSystem { get; set; }

            /// <summary>A detailed operating system platform string.</summary>
            public string? OperatingSystemDetailed { get; set; }
        }

        /// <summary>
        /// The progress portion of the status report.
        /// </summary>
        public sealed class ProgressSnapshot
        {
            /// <summary>Parameterless constructor for JSON deserialization.</summary>
            public ProgressSnapshot() { }

            /// <summary>Creates a progress snapshot from the interface record.</summary>
            /// <param name="snapshot">The progress snapshot to copy.</param>
            /// <param name="allowPathsInLogMessages">
            /// If <c>true</c>, the current filename is included in the report;
            /// otherwise it is omitted because it is a local path.
            /// </param>
            public ProgressSnapshot(ReportProgressSnapshot snapshot, bool allowPathsInLogMessages)
            {
                Phase = snapshot.Phase;
                Progress = snapshot.Progress;
                FilesProcessed = snapshot.FilesProcessed;
                FileSizeProcessed = snapshot.FileSizeProcessed;
                FileCount = snapshot.FileCount;
                FileSize = snapshot.FileSize;
                CountingFiles = snapshot.CountingFiles;
                CurrentFilename = allowPathsInLogMessages ? snapshot.CurrentFilename : null;
                CurrentFileOffset = snapshot.CurrentFileOffset;
                ActiveTransfers = snapshot.ActiveTransfers?.Length ?? 0;
            }

            /// <summary>The current operation phase name.</summary>
            public string? Phase { get; set; }

            /// <summary>The overall progress, in the range [0, 1].</summary>
            public float Progress { get; set; }

            /// <summary>The number of files processed so far.</summary>
            public long FilesProcessed { get; set; }

            /// <summary>The number of bytes processed so far.</summary>
            public long FileSizeProcessed { get; set; }

            /// <summary>The total number of files.</summary>
            public long FileCount { get; set; }

            /// <summary>The total number of bytes.</summary>
            public long FileSize { get; set; }

            /// <summary>True if the file count and size are not yet final.</summary>
            public bool CountingFiles { get; set; }

            /// <summary>
            /// The file currently being processed. This is <c>null</c> when no file is being
            /// processed, or when paths are not allowed in log messages (the default), since
            /// the filename is a local path.
            /// </summary>
            public string? CurrentFilename { get; set; }

            /// <summary>The byte offset reached in the file currently being processed.</summary>
            public long CurrentFileOffset { get; set; }

            /// <summary>The number of active backend transfers.</summary>
            public int ActiveTransfers { get; set; }
        }
    }
}
