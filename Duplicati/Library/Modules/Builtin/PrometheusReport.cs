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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Modules.Builtin;

/// <summary>
/// Reports the result of an operation as Prometheus metrics. An operation is a batch job, so the
/// metrics are written to a file that the textfile collector of the node exporter reads, or pushed
/// to a Pushgateway, where Prometheus collects them.
/// </summary>
public class PrometheusReport : IGenericCallbackModule, IOptionActivatedModule
{
    /// <summary>
    /// The tag used for logging
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<PrometheusReport>();

    /// <summary>
    /// The option with the file the metrics are written to
    /// </summary>
    internal const string OPTION_TEXTFILE = "prometheus-textfile";

    /// <summary>
    /// The option with the URL of the Pushgateway the metrics are pushed to
    /// </summary>
    internal const string OPTION_PUSHGATEWAY_URL = "prometheus-pushgateway-url";

    /// <summary>
    /// The option with the job name the metrics are pushed under
    /// </summary>
    internal const string OPTION_JOB = "prometheus-job";

    /// <summary>
    /// The option with the operations that are reported
    /// </summary>
    internal const string OPTION_OPERATIONS = "prometheus-operations";

    /// <summary>
    /// The job name used when none is given
    /// </summary>
    private const string DEFAULT_JOB = "duplicati";

    /// <summary>
    /// The operations reported when none are given
    /// </summary>
    private static readonly string DEFAULT_OPERATIONS = nameof(OperationMode.Backup);

    /// <summary>
    /// The content type of the Prometheus text format
    /// </summary>
    private const string CONTENT_TYPE = "text/plain; version=0.0.4; charset=utf-8";

    /// <summary>
    /// The handler that sends the push, if not the default
    /// </summary>
    private readonly HttpMessageHandler? m_handler;

    private string? m_textfile;
    private string? m_pushgatewayUrl;
    private string m_job = DEFAULT_JOB;
    private HashSet<string> m_operations = new(StringComparer.OrdinalIgnoreCase);
    private string m_backupName = "";
    private string? m_operationName;

    /// <summary>
    /// Creates the module
    /// </summary>
    public PrometheusReport()
    {
    }

    /// <summary>
    /// Creates the module with a handler that sends the push, for the tests
    /// </summary>
    /// <param name="handler">The handler</param>
    internal PrometheusReport(HttpMessageHandler handler)
    {
        m_handler = handler;
    }

    /// <inheritdoc />
    public string Key => "prometheus";

    /// <inheritdoc />
    public IReadOnlyCollection<string> ActivatingOptions => [OPTION_TEXTFILE, OPTION_PUSHGATEWAY_URL];

    /// <inheritdoc />
    public string DisplayName => Strings.PrometheusReport.DisplayName;

    /// <inheritdoc />
    public string Description => Strings.PrometheusReport.Description;

    /// <inheritdoc />
    public bool LoadAsDefault => true;

    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands =>
    [
        new CommandLineArgument(OPTION_TEXTFILE, CommandLineArgument.ArgumentType.Path, Strings.PrometheusReport.TextfileShort, Strings.PrometheusReport.TextfileLong),
        new CommandLineArgument(OPTION_PUSHGATEWAY_URL, CommandLineArgument.ArgumentType.String, Strings.PrometheusReport.PushgatewayUrlShort, Strings.PrometheusReport.PushgatewayUrlLong),
        new CommandLineArgument(OPTION_JOB, CommandLineArgument.ArgumentType.String, Strings.PrometheusReport.JobShort, Strings.PrometheusReport.JobLong(OPTION_PUSHGATEWAY_URL), DEFAULT_JOB),
        new CommandLineArgument(OPTION_OPERATIONS, CommandLineArgument.ArgumentType.Flags, Strings.PrometheusReport.OperationsShort, Strings.PrometheusReport.OperationsLong, DEFAULT_OPERATIONS, null, Enum.GetNames(typeof(OperationMode))),
    ];

    /// <inheritdoc />
    public void Configure(IDictionary<string, string?> commandlineOptions)
    {
        m_textfile = commandlineOptions.TryGetValue(OPTION_TEXTFILE, out var textfile) && !string.IsNullOrWhiteSpace(textfile) ? textfile : null;
        m_pushgatewayUrl = commandlineOptions.TryGetValue(OPTION_PUSHGATEWAY_URL, out var url) && !string.IsNullOrWhiteSpace(url) ? url.Trim() : null;
        m_job = commandlineOptions.TryGetValue(OPTION_JOB, out var job) && !string.IsNullOrWhiteSpace(job) ? job.Trim() : DEFAULT_JOB;

        var operations = commandlineOptions.TryGetValue(OPTION_OPERATIONS, out var ops) && !string.IsNullOrWhiteSpace(ops) ? ops : DEFAULT_OPERATIONS;
        m_operations = new HashSet<string>(operations.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

        // The same name as the other reports use when the backup has none
        m_backupName = commandlineOptions.TryGetValue("backup-name", out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : Path.GetFileNameWithoutExtension(Library.Utility.Utility.getEntryAssembly().Location);
    }

    /// <inheritdoc />
    public void OnStart(string operationname, ref string remoteurl, ref string[]? localpath)
    {
        m_operationName = operationname;
    }

    /// <inheritdoc />
    public void OnFinish(IBasicResults? result, Exception? exception)
    {
        if ((m_textfile == null && m_pushgatewayUrl == null) || m_operationName == null || !m_operations.Contains(m_operationName))
            return;

        // A report that cannot be written does not fail the operation
        string metrics;
        try
        {
            metrics = FormatMetrics(m_backupName, m_operationName, result, exception, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "PrometheusFormatError", ex, Strings.PrometheusReport.FormatError(ex.Message));
            return;
        }

        if (m_textfile != null)
        {
            try
            {
                WriteTextfile(m_textfile, metrics);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "PrometheusTextfileError", ex, Strings.PrometheusReport.TextfileError(m_textfile, ex.Message));
            }
        }

        if (m_pushgatewayUrl != null)
        {
            try
            {
                Push(m_pushgatewayUrl, m_job, m_backupName, m_operationName, metrics);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "PrometheusPushError", ex, Strings.PrometheusReport.PushError(ex.Message));
            }
        }
    }

    /// <summary>
    /// Writes the metrics to the file at once, as the textfile collector may read it at any time
    /// </summary>
    /// <param name="path">The file</param>
    /// <param name="metrics">The metrics</param>
    internal static void WriteTextfile(string path, string metrics)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);

        // The collector only reads files that end with .prom, so it does not read the file while it is written
        var temp = full + "." + Path.GetRandomFileName() + ".tmp";
        try
        {
            File.WriteAllText(temp, metrics, new UTF8Encoding(false));
            File.Move(temp, full, true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    /// <summary>
    /// Pushes the metrics to the Pushgateway, replacing the earlier metrics of the same backup and operation
    /// </summary>
    /// <param name="baseUrl">The URL of the Pushgateway</param>
    /// <param name="job">The job name</param>
    /// <param name="backupName">The name of the backup</param>
    /// <param name="operation">The name of the operation</param>
    /// <param name="metrics">The metrics</param>
    private void Push(string baseUrl, string job, string backupName, string operation, string metrics)
    {
        var uri = new Uri(GetPushUrl(baseUrl, job, backupName, operation));

        // HttpClient ignores the user and password in a URL, so send them as Basic authentication
        AuthenticationHeaderValue? authorization = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var userinfo = uri.UserInfo.Split(':', 2);
            var credentials = Uri.UnescapeDataString(userinfo[0]) + ":" + (userinfo.Length > 1 ? Uri.UnescapeDataString(userinfo[1]) : "");
            authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
            uri = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        }

        using var handler = m_handler == null ? new HttpClientHandler() : null;
        using var client = m_handler == null ? HttpClientHelper.CreateClient(handler!) : new HttpClient(m_handler, false);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri)
        {
            Content = new StringContent(metrics, new UTF8Encoding(false))
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(CONTENT_TYPE);
        request.Headers.Authorization = authorization;

        using var response = client.SendAsync(request).Await();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(Strings.PrometheusReport.PushRejected((int)response.StatusCode, response.ReasonPhrase ?? "", response.Content.ReadAsStringAsync().Await().Trim()));
    }

    /// <summary>
    /// Makes the URL that groups the metrics by job, backup and operation. The values are given in base64,
    /// so any name, also one with a slash, is a single part of the path.
    /// </summary>
    /// <param name="baseUrl">The URL of the Pushgateway</param>
    /// <param name="job">The job name</param>
    /// <param name="backupName">The name of the backup</param>
    /// <param name="operation">The name of the operation</param>
    /// <returns>The URL to push to</returns>
    internal static string GetPushUrl(string baseUrl, string job, string backupName, string operation)
        => baseUrl.TrimEnd('/')
            + "/metrics/job@base64/" + Base64UrlValue(job)
            + "/backup@base64/" + Base64UrlValue(backupName)
            + "/operation@base64/" + Base64UrlValue(operation);

    /// <summary>
    /// Encodes a label value as the Pushgateway reads it after "@base64"
    /// </summary>
    /// <param name="value">The value</param>
    /// <returns>The encoded value</returns>
    private static string Base64UrlValue(string value)
        // The Pushgateway reads a single "=" as the empty value
        => value.Length == 0 ? "=" : Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Formats the result of the operation in the Prometheus text format
    /// </summary>
    /// <param name="backupName">The name of the backup</param>
    /// <param name="operation">The name of the operation</param>
    /// <param name="result">The result, if there is one</param>
    /// <param name="exception">The exception that ended the operation, if any</param>
    /// <param name="now">The time used when the result has no end time</param>
    /// <returns>The metrics</returns>
    internal static string FormatMetrics(string backupName, string operation, IBasicResults? result, Exception? exception, DateTime now)
    {
        var sb = new StringBuilder();
        var labels = $"backup=\"{EscapeLabel(backupName)}\",operation=\"{EscapeLabel(operation)}\"";

        void Gauge(string name, string help, double value)
        {
            sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            sb.Append("# TYPE ").Append(name).Append(" gauge\n");
            sb.Append(name).Append('{').Append(labels).Append("} ").Append(FormatValue(value)).Append('\n');
        }

        var begin = result?.BeginTime ?? now;
        var end = result == null || result.EndTime < result.BeginTime ? now : result.EndTime;

        var outcome = result?.ParsedResult ?? ParsedResultType.Fatal;
        if (exception != null && outcome != ParsedResultType.Error)
            outcome = ParsedResultType.Fatal;

        Gauge("duplicati_last_run_start_timestamp_seconds", "When the last run of the operation started, in seconds since the Unix epoch.", UnixSeconds(begin));
        Gauge("duplicati_last_run_end_timestamp_seconds", "When the last run of the operation ended, in seconds since the Unix epoch.", UnixSeconds(end));
        Gauge("duplicati_last_run_duration_seconds", "How long the last run of the operation took.", Math.Max(0, (end - begin).TotalSeconds));

        // One sample for each result, as a state set: the one of the last run is 1
        sb.Append("# HELP duplicati_last_run_result The result of the last run of the operation: the sample with its result is 1, the others are 0.\n");
        sb.Append("# TYPE duplicati_last_run_result gauge\n");
        foreach (var type in Enum.GetValues<ParsedResultType>())
            sb.Append("duplicati_last_run_result{").Append(labels).Append(",result=\"").Append(type.ToString().ToLowerInvariant()).Append("\"} ").Append(type == outcome ? "1" : "0").Append('\n');

        Gauge("duplicati_last_run_warnings", "The number of warnings in the last run of the operation.", result?.Warnings?.Count() ?? 0);
        Gauge("duplicati_last_run_errors", "The number of errors in the last run of the operation.", (result?.Errors?.Count() ?? 0) + (exception != null && result == null ? 1 : 0));
        Gauge("duplicati_last_run_interrupted", "1 if the last run of the operation was stopped before it was done, else 0.", result?.Interrupted == true ? 1 : 0);

        if (result is IBackupResults backup)
        {
            Gauge("duplicati_backup_examined_files", "The number of source files the last backup examined.", backup.ExaminedFiles);
            Gauge("duplicati_backup_examined_bytes", "The size of the source files the last backup examined.", backup.SizeOfExaminedFiles);
            Gauge("duplicati_backup_added_files", "The number of files the last backup added.", backup.AddedFiles);
            Gauge("duplicati_backup_added_bytes", "The size of the files the last backup added.", backup.SizeOfAddedFiles);
            Gauge("duplicati_backup_modified_files", "The number of files the last backup found modified.", backup.ModifiedFiles);
            Gauge("duplicati_backup_modified_bytes", "The size of the files the last backup found modified.", backup.SizeOfModifiedFiles);
            Gauge("duplicati_backup_deleted_files", "The number of files the last backup found deleted.", backup.DeletedFiles);
            Gauge("duplicati_backup_files_with_error", "The number of files the last backup could not read.", backup.FilesWithError);
            Gauge("duplicati_backup_partial", "1 if the last backup stopped before all files were backed up, else 0.", backup.PartialBackup ? 1 : 0);
        }

        if (result is IBackendStatsticsReporter reporter && reporter.BackendStatistics != null)
        {
            var stats = reporter.BackendStatistics;
            Gauge("duplicati_backend_uploaded_bytes", "The bytes the last run of the operation uploaded to the destination.", stats.BytesUploaded);
            Gauge("duplicati_backend_downloaded_bytes", "The bytes the last run of the operation downloaded from the destination.", stats.BytesDownloaded);
            Gauge("duplicati_backend_uploaded_files", "The files the last run of the operation uploaded to the destination.", stats.FilesUploaded);
            Gauge("duplicati_backend_downloaded_files", "The files the last run of the operation downloaded from the destination.", stats.FilesDownloaded);
            Gauge("duplicati_backend_deleted_files", "The files the last run of the operation deleted from the destination.", stats.FilesDeleted);
            Gauge("duplicati_backend_retry_attempts", "The retries the last run of the operation needed at the destination.", stats.RetryAttempts);

            if (stats is IParsedBackendStatistics parsed)
            {
                Gauge("duplicati_backend_known_files", "The number of backup files at the destination.", parsed.KnownFileCount);
                Gauge("duplicati_backend_known_bytes", "The size of the backup files at the destination.", parsed.KnownFileSize);
                Gauge("duplicati_backend_versions", "The number of backup versions at the destination.", parsed.KnownFilesets);
                if (parsed.TotalQuotaSpace >= 0)
                    Gauge("duplicati_backend_quota_total_bytes", "The total space at the destination, as the destination reports it.", parsed.TotalQuotaSpace);
                if (parsed.FreeQuotaSpace >= 0)
                    Gauge("duplicati_backend_quota_free_bytes", "The free space at the destination, as the destination reports it.", parsed.FreeQuotaSpace);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Writes a time as seconds since the Unix epoch
    /// </summary>
    private static double UnixSeconds(DateTime time)
        => (time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>
    /// Writes a value in the form Prometheus reads
    /// </summary>
    private static string FormatValue(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Escapes a label value: a backslash, a double quote and a line feed are written with a backslash
    /// </summary>
    internal static string EscapeLabel(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
