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
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.ResultSerialization;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Modules.Builtin
{
    /// <summary>
    /// A helper module that contains all shared code used in the various reporting modules
    /// </summary>
    public abstract class ReportHelper : IGenericCallbackModule, IOptionActivatedModule
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<ReportHelper>();

        /// <summary>
        /// Name of the option used to specify subject
        /// </summary>
        protected abstract string SubjectOptionName { get; }
        /// <summary>
        /// Name of the option used to specify the body
        /// </summary>
        protected abstract string BodyOptionName { get; }

        /// <summary>
        /// Name of the option used to specify the level on which the operation is activated
        /// </summary>
        protected abstract string ActionLevelOptionName { get; }

        /// <summary>
        /// Name of the option used to specify if reports are sent for other operations than backups
        /// </summary>
        protected abstract string ActionOnAnyOperationOptionName { get; }

        /// <summary>
        /// Name of the option used to specify the list of operation names that send reports.
        /// This is the companion to <see cref="ActionOnAnyOperationOptionName"/>; the list is ignored if all operations send reports.
        /// </summary>
        protected abstract string ActionOnOperationsOptionName { get; }

        /// <summary>
        /// Name of the option used to specify the log level
        /// </summary>
        protected abstract string LogLevelOptionName { get; }

        /// <summary>
        /// Name of the option used to specify the log filter
        /// </summary>
        protected abstract string LogFilterOptionName { get; }

        /// <summary>
        /// Name of the option used to specify the maximum number of log lines to include
        /// </summary>
        protected abstract string LogLinesOptionName { get; }

        /// <summary>
        /// Name of the option used to the output format
        /// </summary>
        protected abstract string ResultFormatOptionName { get; }
        /// <summary>
        /// Name of the option used to pick the bundled template that renders the result
        /// </summary>
        protected abstract string ResultTemplateOptionName { get; }
        /// <summary>
        /// Name of the option used to specify extra data to include in the report
        /// </summary>
        protected abstract string ExtraDataOptionName { get; }

        /// <summary>
        /// The option used to disable path redaction in log messages, mirrored from Options.cs
        /// </summary>
        protected const string OPTION_ALLOW_PATHS_IN_LOG_MESSAGES = "allow-paths-in-log-messages";

        /// <summary>
        /// The default subject or title line
        /// </summary>
        protected virtual string DEFAULT_SUBJECT { get; } = "Duplicati %OPERATIONNAME% report for %backup-name%";
        /// <summary>
        /// The default report level
        /// </summary>
        protected virtual string DEFAULT_LEVEL { get; } = "all";
        /// <summary>
        /// The default list of operation names that send reports
        /// </summary>
        protected virtual string DEFAULT_OPERATIONS { get; } = nameof(OperationMode.Backup);

        /// <summary>
        /// The names of the operations that can be used in the option named by <see cref="ActionOnOperationsOptionName"/>
        /// </summary>
        protected static string[] ValidOperationNames => Enum.GetNames(typeof(OperationMode));
        /// <summary>
        /// The default report body
        /// </summary>
        protected virtual string DEFAULT_BODY { get; } = "%RESULT%";

        /// <summary>
        /// The default maximum number of log lines
        /// </summary>
        protected virtual int DEFAULT_LOGLINES { get; } = 100;

        /// <summary>
        /// The default log level
        /// </summary>
        protected virtual Logging.LogMessageType DEFAULT_LOG_LEVEL { get; } = Logging.LogMessageType.Warning;

        /// <summary>
        /// The default export format
        /// </summary>
        protected virtual ResultExportFormat DEFAULT_EXPORT_FORMAT { get; } = ResultExportFormat.Duplicati;

        /// <summary>
        /// The module key
        /// </summary>
        public abstract string Key { get; }

        /// <summary>
        /// The options that give the report a destination; without one of them the module sends nothing.
        /// Empty for a module that does not say, which is then not checked.
        /// </summary>
        public virtual IReadOnlyCollection<string> ActivatingOptions => [];
        /// <summary>
        /// The module display name
        /// </summary>
        public abstract string DisplayName { get; }
        /// <summary>
        /// The module description
        /// </summary>
        public abstract string Description { get; }
        /// <summary>
        /// The module default load setting
        /// </summary>
        public abstract bool LoadAsDefault { get; }
        /// <summary>
        /// The list of supported commands
        /// </summary>
        public abstract IList<ICommandLineArgument> SupportedCommands { get; }

        /// <summary>
        /// Returns the format used by the serializer
        /// </summary>
        protected ResultExportFormat ExportFormat => m_resultFormatSerializer.Format;

        /// <summary>
        /// The cached name of the operation
        /// </summary>
        protected string? m_operationname;
        /// <summary>
        /// The cached remote url
        /// </summary>
        protected string? m_remoteurl;
        /// <summary>
        /// The cached local path
        /// </summary>
        protected string[]? m_localpath;
        /// <summary>
        /// The cached set of options
        /// </summary>
        protected IReadOnlyDictionary<string, string?> m_options = null!; // Set by Configure
        /// <summary>
        /// The parsed result level
        /// </summary>
        protected string m_parsedresultlevel = string.Empty;
        /// <summary>
        /// The maximum number of log lines to include
        /// </summary>
        protected int m_maxmimumLogLines;

        /// <summary>
        /// A value indicating if this instance is configured
        /// </summary>
        private bool m_isConfigured;
        /// <summary>
        /// The mail subject
        /// </summary>
        private string m_subject = "";
        /// <summary>
        /// The mail body
        /// </summary>
        private string m_body = "";
        /// <summary>
        /// The mail send level
        /// </summary>
        private string[] m_levels = [];
        /// <summary>
        /// True to send all operations
        /// </summary>
        private bool m_sendAll;
        /// <summary>
        /// The set of operations that send reports, used when not sending all operations
        /// </summary>
        private HashSet<OperationMode> m_sendOperations = [];
        /// <summary>
        /// The extra values to include in the report
        /// </summary>
        private Dictionary<string, string?>? m_extraValues;
        /// <summary>
        /// The log scope that should be disposed
        /// </summary>
        private IDisposable? m_logscope;
        /// <summary>
        /// The log storage
        /// </summary>
        private FileBackedStringList m_logstorage = null!; // Set by Configure
        /// <summary>
        /// Serializer to use when serializing the message.
        /// </summary>
        private IResultFormatSerializer m_resultFormatSerializer = null!; // Set by Configure

        /// <summary>
        /// The bundled template picked with the template option or the template file given as body, or <c>null</c> to use the default template
        /// </summary>
        private TemplateFormatSerializer? m_templateSerializer;
        /// <summary>
        /// Whether the picked template renders HTML
        /// </summary>
        private bool m_templateIsHtml;

        /// <summary>
        /// True if paths are allowed in log messages
        /// </summary>
        private bool m_allowPathsInLogMessages;

        /// <summary>
        /// Whether reports are reduced to log message ids (reduced reporting)
        /// </summary>
        private bool m_reducedReporting;

        /// <summary>
        /// Configures the module
        /// </summary>
        /// <returns><c>true</c>, if module should be used, <c>false</c> otherwise.</returns>
        /// <param name="commandlineOptions">A set of commandline options passed to Duplicati</param>
        protected abstract bool ConfigureModule(IDictionary<string, string?> commandlineOptions);

        /// <summary>
        /// Sends the email message
        /// </summary>
        /// <param name="subject">The subject line.</param>
        /// <param name="body">The message body.</param>
        protected abstract void SendMessage(string subject, string body);

        /// <summary>
        /// Whether the message body is HTML. The values put into it, such as log lines and options,
        /// are then escaped.
        /// </summary>
        protected virtual bool BodyIsHtml => false;

        /// <summary>
        /// Whether the picked template renders HTML, which makes the message HTML.
        /// Such a template has HTML encoded its own values.
        /// </summary>
        protected bool TemplateIsHtml => m_templateIsHtml;

        /// <summary>
        /// The body that is only the result, which a template file given as body is rendered into
        /// </summary>
        private const string RESULT_ONLY_BODY = "%RESULT%";

        /// <summary>
        /// The extension of a Handlebars template file
        /// </summary>
        private const string TEMPLATE_FILE_EXTENSION = ".hbs";

        /// <summary>
        /// Adds how a template file is given with the body option to the description of that option
        /// </summary>
        /// <param name="description">The description of the body option.</param>
        /// <returns>The description, followed by the use of a template file.</returns>
        protected string WithTemplateDescription(string description)
            => description + Environment.NewLine + Environment.NewLine
                + Strings.ReportHelper.TemplateBodyLong(ResultFormatOptionName, ResultExportFormat.Template.ToString(), TEMPLATE_FILE_EXTENSION, ResultTemplateOptionName);

        /// <summary>
        /// The argument for the option that picks the bundled template, with the bundled templates as its values
        /// </summary>
        protected ICommandLineArgument ResultTemplateArgument
            => new CommandLineArgument(
                ResultTemplateOptionName,
                CommandLineArgument.ArgumentType.Enumeration,
                Strings.ReportHelper.ResultTemplateShort,
                Strings.ReportHelper.ResultTemplateLong(ResultFormatOptionName, ResultExportFormat.Template.ToString(), BodyOptionName, TEMPLATE_FILE_EXTENSION),
                TemplateFormatSerializer.DefaultTemplateName,
                null,
                TemplateFormatSerializer.GetAvailableTemplates().ToArray());

        /// <summary>
        /// Picks the template for the Template format: the template file the body names, or else the
        /// bundled template picked with the template option. Without either, the default template is used.
        /// </summary>
        private void SelectTemplate()
        {
            SelectTemplateFromBody();
            if (m_templateSerializer != null)
                return;

            m_options.TryGetValue(ResultTemplateOptionName, out var name);
            name = name?.Trim();
            if (string.IsNullOrEmpty(name))
                return;

            var bundled = TemplateFormatSerializer.GetAvailableTemplates()
                .FirstOrDefault(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
            if (bundled == null)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "ReportTemplateUnknown", null, "The template \"{0}\" is not a bundled template, using the default template", name);
                return;
            }

            m_templateSerializer = new TemplateFormatSerializer(bundled, true);
            m_templateIsHtml = m_templateSerializer.IsHtml;
        }

        /// <summary>
        /// Picks the template when the body is the path to a template file. The body then becomes the
        /// rendered template only. Any other body, such as one with <c>%RESULT%</c>, is left as it is.
        /// </summary>
        private void SelectTemplateFromBody()
        {
            var name = m_body?.Trim();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(['\r', '\n', '%']) >= 0)
                return;

            if (!name.EndsWith(TEMPLATE_FILE_EXTENSION, StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                m_templateSerializer = TemplateFormatSerializer.FromFile(name);
                m_templateIsHtml = m_templateSerializer.IsHtml;
                m_body = RESULT_ONLY_BODY;
            }
            catch (Exception ex)
            {
                // The path of the file is not the report, and would be sent as it is
                Logging.Log.WriteWarningMessage(LOGTAG, "ReportTemplateError", ex, "Unable to read the template file given as body, using the default template: {0}", ex.Message);
                m_templateSerializer = null;
                m_body = DEFAULT_BODY;
            }
        }

        /// <summary>
        /// Redacts the paths in a text put into a report, unless paths are allowed in log messages
        /// </summary>
        /// <param name="text">The text to redact.</param>
        /// <returns>The text, with its paths redacted unless paths are allowed.</returns>
        private string RedactPathsUnlessAllowed(string text)
            => m_allowPathsInLogMessages ? text : SensitiveDataFilter.RedactPaths(text);

        /// <summary>
        /// Redacts the paths in the string values of a JSON report, unless paths are allowed in log messages.
        /// The values are redacted one by one, as the path detection on the compact JSON text would also
        /// take the quotes and the following properties as part of a path.
        /// </summary>
        /// <param name="json">The JSON report.</param>
        /// <returns>The JSON report, with the paths in its values redacted unless paths are allowed.</returns>
        private string RedactJsonPathsUnlessAllowed(string json)
        {
            if (m_allowPathsInLogMessages || string.IsNullOrEmpty(json))
                return json;

            using var document = JsonDocument.Parse(json);
            using var buffer = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                WriteWithRedactedPaths(writer, document.RootElement);

            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        /// <summary>
        /// Writes a JSON element with the paths in its string values redacted.
        /// Numbers are written as they were read.
        /// </summary>
        /// <param name="writer">The writer to write to.</param>
        /// <param name="element">The element to write.</param>
        private static void WriteWithRedactedPaths(Utf8JsonWriter writer, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        WriteWithRedactedPaths(writer, property.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray())
                        WriteWithRedactedPaths(writer, item);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    writer.WriteStringValue(SensitiveDataFilter.RedactPaths(element.GetString()!));
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        /// <summary>
        /// This method is the interception where the module can interact with the execution environment and modify the settings.
        /// </summary>
        /// <param name="commandlineOptions">A set of commandline options passed to Duplicati</param>
        public void Configure(IDictionary<string, string?> commandlineOptions)
        {
            m_isConfigured = false;
            if (!ConfigureModule(commandlineOptions))
                return;

            m_options = commandlineOptions.AsReadOnly();
            m_isConfigured = true;
            m_reducedReporting = Utility.Utility.ParseBoolOption(m_options, Logging.ReducedReportFormat.OPTION_REDUCED_REPORTING);
            m_allowPathsInLogMessages = !m_reducedReporting && Utility.Utility.ParseBoolOption(m_options, OPTION_ALLOW_PATHS_IN_LOG_MESSAGES);
            m_options.TryGetValue(SubjectOptionName, out var subject);
            m_subject = subject ?? "";
            m_options.TryGetValue(BodyOptionName, out var body);
            m_body = body ?? "";
            m_options.TryGetValue(ExtraDataOptionName, out var extraData);
            if (!string.IsNullOrWhiteSpace(extraData))
            {
                if (extraData.Trim().StartsWith("{") && extraData.Trim().EndsWith("}"))
                {
                    try
                    {
                        // The values can also be written as numbers or booleans
                        m_extraValues = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(extraData)?
                            .ToDictionary(x => x.Key, x => x.Value.ValueKind switch
                            {
                                System.Text.Json.JsonValueKind.Null => null,
                                System.Text.Json.JsonValueKind.String => x.Value.GetString(),
                                _ => x.Value.GetRawText()
                            });
                    }
                    catch (System.Text.Json.JsonException ex)
                    {
                        // The report is still sent, and the operation is not stopped by it
                        Logging.Log.WriteWarningMessage(LOGTAG, "InvalidExtraParameters", ex, "The extra parameters in the option --{0} are not used, because they are not a valid JSON object: {1}", ExtraDataOptionName, ex.Message);
                    }
                }
                else
                {
                    var values = Utility.UrlEncoding.ParseQueryString(extraData, true);
                    m_extraValues = values.AllKeys
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToDictionary(key => key!, key => values[key]);
                }
            }

            m_options.TryGetValue(ActionLevelOptionName, out var tmp);
            if (!string.IsNullOrEmpty(tmp))
                m_levels =
                    tmp
                    .Split(new string[] { "," }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .ToArray();

            if (m_levels == null || m_levels.Length == 0)
                m_levels =
                    DEFAULT_LEVEL
                    .Split(new string[] { "," }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .ToArray();

            m_sendAll = Utility.Utility.ParseBoolOption(m_options, ActionOnAnyOperationOptionName);
            m_sendOperations = Utility.Utility.ParseEnumsOption(
                m_options,
                ActionOnOperationsOptionName,
                Utility.Utility.ParseEnums(DEFAULT_OPERATIONS, [OperationMode.Backup])
            ).ToHashSet();

            ResultExportFormat resultFormat;
            if (!m_options.TryGetValue(ResultFormatOptionName, out var tmpResultFormat))
                resultFormat = DEFAULT_EXPORT_FORMAT;
            else if (!Enum.TryParse(tmpResultFormat, true, out resultFormat))
                resultFormat = DEFAULT_EXPORT_FORMAT;

            m_templateSerializer = null;
            m_templateIsHtml = false;
            if (resultFormat == ResultExportFormat.Template)
                SelectTemplate();

            m_resultFormatSerializer = GetSerializer(resultFormat);

            m_options.TryGetValue(LogLinesOptionName, out var loglinestr);
            if (!int.TryParse(loglinestr, out m_maxmimumLogLines))
                m_maxmimumLogLines = DEFAULT_LOGLINES;

            if (string.IsNullOrEmpty(m_subject))
                m_subject = DEFAULT_SUBJECT;
            if (string.IsNullOrEmpty(m_body))
                m_body = DEFAULT_BODY;

            m_options.TryGetValue(LogFilterOptionName, out var logfilterstring);
            var filter = FilterExpression.ParseLogFilter(logfilterstring);
            var logLevel = Utility.Utility.ParseEnumOption(m_options, LogLevelOptionName, DEFAULT_LOG_LEVEL);

            m_logstorage = new FileBackedStringList();
            // Paths are redacted as the line is captured, while the unformatted arguments
            // are still available: whole path arguments are dropped (which also covers
            // paths with spaces), then the formatted text is filtered as a fallback.
            // In reduced mode only the timestamp, filter tag (level, tag, message id) and
            // exception type are kept, so nothing from the message or its arguments leaves the machine
            m_logscope = Logging.Log.StartScope(m => m_logstorage.Add(
                m_reducedReporting
                    ? Logging.ReducedReportFormat.FormatLogLine(m)
                    : m_allowPathsInLogMessages
                        ? m.AsString(true)
                        : SensitiveDataFilter.RedactPaths(m.WithArguments(SensitiveDataFilter.RedactPathArguments(m.Arguments)).AsString(true))), m =>
            {

                if (filter.Matches(m.FilterTag, out var result, out var match))
                    return result;
                else if (m.Level < logLevel)
                    return false;

                return true;
            });
        }

        /// <summary>
        /// Called when the operation starts
        /// </summary>
        /// <param name="operationname">The full name of the operation</param>
        /// <param name="remoteurl">The remote backend url</param>
        /// <param name="localpath">The local path, if required</param>
        public virtual void OnStart(string operationname, ref string remoteurl, ref string[]? localpath)
        {
            m_operationname = operationname;
            m_remoteurl = remoteurl;
            m_localpath = localpath;
        }

        /// <summary>
        /// Helper method to perform template expansion
        /// </summary>
        /// <returns>The expanded template.</returns>
        /// <param name="input">The input template.</param>
        /// <param name="result">The result object.</param>
        /// <param name="exception">An optional exception that has stopped the backup</param>
        /// <param name="subjectline">If set to <c>true</c>, the result is intended for a subject or title line.</param>
        protected virtual string ReplaceTemplate(string input, object? result, Exception? exception, bool subjectline)
            => ReplaceTemplate(input, result, exception, subjectline, m_resultFormatSerializer);

        /// <summary>
        /// Helper method to perform template expansion
        /// </summary>
        /// <returns>The expanded template.</returns>
        /// <param name="input">The input template.</param>
        /// <param name="result">The result object.</param>
        /// <param name="exception">An optional exception that has stopped the backup</param>
        /// <param name="subjectline">If set to <c>true</c>, the result is intended for a subject or title line.</param>
        /// <param name="format">The format to use when serializing the result</param>
        protected virtual string ReplaceTemplate(string input, object? result, Exception? exception, bool subjectline, ResultExportFormat format)
            => ReplaceTemplate(input, result, exception, subjectline, GetSerializer(format));

        /// <summary>
        /// Gets the serializer for a format, wrapped so it renders the reduced view when reports are reduced
        /// </summary>
        /// <param name="format">The export format</param>
        /// <returns>The serializer</returns>
        protected IResultFormatSerializer GetSerializer(ResultExportFormat format)
        {
            var serializer = format == ResultExportFormat.Template && m_templateSerializer != null
                ? m_templateSerializer
                : ResultFormatSerializerProvider.GetSerializer(format);
            return m_reducedReporting ? new ReducedResultFormatSerializer(serializer) : serializer;
        }

        /// <summary>
        /// Whether reports are reduced to log message ids (reduced reporting)
        /// </summary>
        protected bool ReducedReporting => m_reducedReporting;

        /// <summary>
        /// Marks the start of a value placeholder while a template is expanded (a private use character)
        /// </summary>
        private const char VALUE_MARKER_START = '';
        /// <summary>
        /// Marks the end of a value placeholder while a template is expanded (a private use character)
        /// </summary>
        private const char VALUE_MARKER_END = '';
        /// <summary>
        /// The operation name template key
        /// </summary>
        private const string OPERATIONNAME = "OperationName";
        /// <summary>
        /// The remote url template key
        /// </summary>
        private const string REMOTEURL = "RemoteUrl";
        /// <summary>
        /// The local path template key
        /// </summary>
        private const string LOCALPATH = "LocalPath";
        /// <summary>
        /// The parsed result template key
        /// </summary>
        private const string PARSEDRESULT = "ParsedResult";
        /// <summary>
        /// The machine id template key
        /// </summary>
        private const string MACHINE_ID = "machine-id";
        /// <summary>
        /// The backup id template key
        /// </summary>
        private const string BACKUP_ID = "backup-id";
        /// <summary>
        /// The backup name template key
        /// </summary>
        private const string BACKUP_NAME = "backup-name";
        /// <summary>
        /// The machine name template key
        /// </summary>
        private const string MACHINE_NAME = "machine-name";
        /// <summary>
        /// The operating system template key
        /// </summary>
        private const string OPERATING_SYSTEM = "operating-system";
        /// <summary>
        /// The operating system detailed template key
        /// </summary>
        private const string OPERATING_SYSTEM_DETAILED = "operating-system-detailed";
        /// <summary>
        /// The installation type template key
        /// </summary>
        private const string INSTALLATION_TYPE = "installation-type";
        /// <summary>
        /// The entry assembly template key
        /// </summary>
        private const string ENTRY_ASSEMBLY = "entry-assembly";
        /// <summary>
        /// The destination type template key
        /// </summary>
        private const string DESTINATION_TYPE = "destination-type";
        /// <summary>
        /// The destination host suffix template key
        /// </summary>
        private const string DESTINATION_HOST_SUFFIX = "destination-host-suffix";
        /// <summary>
        /// The next scheduled run template key
        /// </summary>
        private const string NEXT_SCHEDULED_RUN = "next-scheduled-run";
        /// <summary>
        /// The destination type template key
        /// </summary>
        private const string UPDATE_CHANNEL = "update-channel";
        /// <summary>
        /// The operation start time template key
        /// </summary>
        private const string BEGINTIME = "BeginTime";
        /// <summary>
        /// The operation end time template key
        /// </summary>
        private const string ENDTIME = "EndTime";
        /// <summary>
        /// The operation duration template key
        /// </summary>
        private const string DURATION = "Duration";

        /// <summary>
        /// The format of the start and end times, in local time, the same as the default of the formatDate template helper
        /// </summary>
        private const string RESULT_TIME_FORMAT = "yyyy-MM-dd HH:mm:ss";

        /// <summary>
        /// The template keys taken from the result of the operation.
        /// They are expanded after the options and extra parameters, so an option with the same name keeps its value.
        /// </summary>
        private static readonly IReadOnlyList<string> RESULT_TIME_TEMPLATE_KEYS = [BEGINTIME, ENDTIME, DURATION];

        /// <summary>
        /// Gets the value of a template key taken from the result of the operation
        /// </summary>
        /// <param name="name">The name of the template key</param>
        /// <param name="result">The result of the operation</param>
        /// <param name="value">The formatted value</param>
        /// <returns><c>true</c> if the result has the value; <c>false</c> if the result is not an <see cref="IBasicResults"/></returns>
        private static bool TryGetResultTimeValue(string name, object? result, out string value)
        {
            value = "";
            if (result is not IBasicResults basicResults)
                return false;

            static string FormatTime(DateTime time)
                => time.Ticks == 0 ? "" : time.ToLocalTime().ToString(RESULT_TIME_FORMAT, System.Globalization.CultureInfo.InvariantCulture);

            switch (name)
            {
                case BEGINTIME:
                    value = FormatTime(basicResults.BeginTime);
                    return true;
                case ENDTIME:
                    value = FormatTime(basicResults.EndTime);
                    return true;
                case DURATION:
                    // Whole seconds, as "hh:mm:ss", or "d.hh:mm:ss" for a day or more
                    var duration = basicResults.Duration;
                    value = TimeSpan.FromSeconds(Math.Floor(duration.TotalSeconds)).ToString("c", System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The list of regular template keys
        /// </summary>
        private static readonly IReadOnlySet<string> OPERATION_TEMPLATE_KEYS = new HashSet<string>([
            OPERATIONNAME, REMOTEURL, LOCALPATH, PARSEDRESULT
        ], StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The list of extra template keys
        /// </summary>
        internal static readonly IReadOnlySet<string> EXTRA_TEMPLATE_KEYS = new HashSet<string>([
            MACHINE_ID, BACKUP_ID, BACKUP_NAME, MACHINE_NAME,
            OPERATING_SYSTEM, INSTALLATION_TYPE, ENTRY_ASSEMBLY, DESTINATION_TYPE, NEXT_SCHEDULED_RUN,
            UPDATE_CHANNEL, OPERATING_SYSTEM_DETAILED, DESTINATION_HOST_SUFFIX
        ], StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the default value for a template key.
        /// </summary>
        /// <param name="name">The name of the template key.</param>
        /// <returns>The default value.</returns>
        private string? GetDefaultValue(string name)
        {
            switch (name)
            {
                case OPERATIONNAME:
                    return m_operationname;
                case REMOTEURL:
                    return m_remoteurl;
                case LOCALPATH:
                    return m_localpath == null ? "" : string.Join(System.IO.Path.PathSeparator.ToString(), m_localpath);
                case PARSEDRESULT:
                    return m_parsedresultlevel;
                case MACHINE_ID:
                    // Honor an explicit "machine-id" option, falling back to the machine default
                    return (m_options != null && m_options.TryGetValue(MACHINE_ID, out var machineId) && !string.IsNullOrWhiteSpace(machineId))
                        ? machineId
                        : DataFolderManager.GetMachineID(probeOnly: true);
                case BACKUP_ID:
                    return Utility.Utility.CalculateBackupId(m_remoteurl);
                case BACKUP_NAME:
                    return System.IO.Path.GetFileNameWithoutExtension(Utility.Utility.getEntryAssembly().Location);
                case MACHINE_NAME:
                    return DataFolderManager.MachineName;
                case OPERATING_SYSTEM:
                    return UpdaterManager.OperatingSystemName;
                case OPERATING_SYSTEM_DETAILED:
                    return OSInfoHelper.PlatformString;
                case INSTALLATION_TYPE:
                    return UpdaterManager.PackageTypeId;
                case ENTRY_ASSEMBLY:
                    return PackageHelper.EntryAssemblyName;
                case DESTINATION_TYPE:
                    // Only return the url scheme, as the rest could contain sensitive information
                    var ix = m_remoteurl?.IndexOf("://", StringComparison.OrdinalIgnoreCase) ?? -1;
                    return Utility.Utility.GuessScheme(m_remoteurl) ?? "file";
                case DESTINATION_HOST_SUFFIX:
                    return Utility.Utility.GuessHostSuffixSafe(m_remoteurl);
                case UPDATE_CHANNEL:
                    return UpdaterManager.CurrentChannel.ToString();
                default:
                    return null;
            }
        }

        /// <summary>
        /// Gets the values the Handlebars report templates refer to by name
        /// </summary>
        /// <returns>The template values.</returns>
        private Dictionary<string, string?> GetTemplateValues()
        {
            string? ConfiguredOrDefault(string key)
                => m_options.TryGetValue(key, out var configured) && !string.IsNullOrWhiteSpace(configured)
                    ? configured
                    : GetDefaultValue(key);

            return new Dictionary<string, string?>
            {
                ["OperationName"] = GetDefaultValue(OPERATIONNAME),
                ["ParsedResult"] = GetDefaultValue(PARSEDRESULT),
                ["BackupName"] = ConfiguredOrDefault(BACKUP_NAME),
                ["MachineName"] = ConfiguredOrDefault(MACHINE_NAME),
                ["MachineId"] = ConfiguredOrDefault(MACHINE_ID),
                ["OperatingSystem"] = ConfiguredOrDefault(OPERATING_SYSTEM)
            };
        }

        /// <summary>
        /// Helper method to perform template expansion
        /// </summary>
        /// <returns>The expanded template.</returns>
        /// <param name="input">The input template.</param>
        /// <param name="result">The result object.</param>
        /// <param name="exception">An optional exception that has stopped the backup</param>
        /// <param name="subjectline">If set to <c>true</c>, the result is intended for a subject or title line.</param>
        /// <param name="resultFormatSerializer">The serializer to use when serializing the result</param>
        protected virtual string ReplaceTemplate(string input, object? result, Exception? exception, bool subjectline, IResultFormatSerializer resultFormatSerializer)
        {
            // For JSON, ignore the template and just use the contents
            if (resultFormatSerializer.Format == ResultExportFormat.Json && !subjectline)
            {
                // The values can be null; they are passed to the serializer as before
                var extra = new Dictionary<string, string?>();

                if (m_reducedReporting)
                {
                    // Only the environment metadata keys and the mode marker: no template-referenced
                    // options, no operator extra parameters, so the receivers can validate the set of keys
                    foreach (var key in EXTRA_TEMPLATE_KEYS)
                        extra[key] = m_options.TryGetValue(key, out var configured) && !string.IsNullOrWhiteSpace(configured)
                            ? configured
                            : GetDefaultValue(key);
                    extra[Logging.ReducedReportFormat.REPORT_MODE_KEY] = Logging.ReducedReportFormat.REDUCED_REPORT_MODE;

                    return RedactJsonPathsUnlessAllowed(resultFormatSerializer.Serialize(result, exception, LogLines, extra!));
                }

                // Add the default values, if found in the template
                foreach (var key in OPERATION_TEMPLATE_KEYS)
                    if (input.IndexOf($"%{key}%", StringComparison.OrdinalIgnoreCase) >= 0)
                        extra[key] = GetDefaultValue(key);

                // Add any options that are whitelisted or used in the template
                foreach (var kv in m_options)
                    if (EXTRA_TEMPLATE_KEYS.Contains(kv.Key) || input.IndexOf($"%{kv.Key}%", StringComparison.OrdinalIgnoreCase) >= 0)
                        extra[kv.Key] = kv.Value;

                // Add any missing default values
                foreach (var key in EXTRA_TEMPLATE_KEYS)
                    if (!extra.ContainsKey(key))
                        extra[key] = GetDefaultValue(key);

                // Add the times of the operation, if found in the template and not set by an option
                foreach (var key in RESULT_TIME_TEMPLATE_KEYS)
                    if (!extra.ContainsKey(key) && input.IndexOf($"%{key}%", StringComparison.OrdinalIgnoreCase) >= 0 && TryGetResultTimeValue(key, result, out var timeValue))
                        extra[key] = timeValue;

                if (m_extraValues != null)
                    foreach (var v in m_extraValues)
                        extra[v.Key] = v.Value;

                // The template is not used, so every value in the result is redacted
                return RedactJsonPathsUnlessAllowed(resultFormatSerializer.Serialize(result, exception, LogLines, extra!));
            }
            else
            {
                // Each key is first replaced by a marker without '%', and the values are put in last,
                // so a '%' in a value (a log line in the result, an option) is not expanded as a key
                // by a later pass or removed as an unknown key
                // A template that renders HTML makes the body HTML, as the body option of the module can
                var htmlTemplate = resultFormatSerializer.Format == ResultExportFormat.Template && m_templateIsHtml;
                var htmlBody = !subjectline && (BodyIsHtml || htmlTemplate);

                var values = new List<string>();
                string Store(string value)
                {
                    values.Add(value);
                    return $"{VALUE_MARKER_START}{values.Count - 1}{VALUE_MARKER_END}";
                }

                string Mark(string? value)
                {
                    // Only the values are redacted: the text of the template is written by the user
                    value = RedactPathsUnlessAllowed(value ?? "");
                    if (htmlBody)
                        value = System.Net.WebUtility.HtmlEncode(value);
                    return Store(value);
                }

                // A template that renders HTML has encoded its own values, and the slashes of its
                // closing tags would be taken for paths, so the paths are found in the text it shows
                string MarkHtml(string html)
                    => Store(m_allowPathsInLogMessages ? html ?? "" : SensitiveDataFilter.RedactPathsInHtml(html ?? ""));

                // Keys come from options and extra parameters, so they are matched literally
                string Expand(string text, string key, Func<string?> value)
                    => Regex.Replace(text, "%" + Regex.Escape(key) + "%", _ => Mark(value()), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                foreach (var key in OPERATION_TEMPLATE_KEYS)
                {
                    // Source paths and the remote URL are content; the reduced form leaves them out
                    var reducedOut = m_reducedReporting && (key == LOCALPATH || key == REMOTEURL);
                    input = Expand(input, key, () => reducedOut ? "" : GetDefaultValue(key));
                }

                if (subjectline)
                {
                    input = Expand(input, "RESULT", () => m_parsedresultlevel);
                }
                else
                {
                    if (input.IndexOf("%RESULT%", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // Values go through an evaluator so a '$' in them is not read as a substitution
                        var templateValues = resultFormatSerializer.Format == ResultExportFormat.Template ? GetTemplateValues() : null;
                        var serialized = resultFormatSerializer.Serialize(result, exception, LogLines, templateValues!);
                        input = htmlTemplate
                            ? Regex.Replace(input, "%RESULT%", _ => MarkHtml(serialized), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                            : Expand(input, "RESULT", () => serialized);
                    }
                }

                foreach (KeyValuePair<string, string?> kv in m_options)
                {
                    // Reduced reports only expand the environment metadata keys, never arbitrary option values
                    if (m_reducedReporting && !EXTRA_TEMPLATE_KEYS.Contains(kv.Key))
                        continue;
                    input = Expand(input, kv.Key, () => kv.Value);
                }

                foreach (var key in EXTRA_TEMPLATE_KEYS)
                    if (!m_options.ContainsKey(key))
                        input = Expand(input, key, () => GetDefaultValue(key));

                if (m_extraValues != null && !m_reducedReporting)
                    foreach (var v in m_extraValues)
                        input = Expand(input, v.Key, () => v.Value);

                // The times of the operation come last, so an option or extra parameter with the same name keeps its value.
                // A result without times leaves the keys to be removed below, as before
                foreach (var key in RESULT_TIME_TEMPLATE_KEYS)
                    if (TryGetResultTimeValue(key, result, out var timeValue))
                        input = Expand(input, key, () => timeValue);

                // Remove any remaining template keys
                input = Regex.Replace(input, "\\%[^\\%]+\\%", "");

                // Text in the template that only looks like a marker is left as it is
                var expanded = Regex.Replace(input, $"{VALUE_MARKER_START}(\\d+){VALUE_MARKER_END}",
                    m => int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index < values.Count
                        ? values[index]
                        : m.Value);

                // A reduced report carries no file names, including the ones written in the template,
                // as reduced reporting may be required by someone else than the author of the template
                if (!m_reducedReporting)
                    return expanded;

                // The slashes of the closing tags in an HTML body would be taken for paths, so the paths are
                // detected in the text the body shows, and in its attributes and comments
                if (htmlBody)
                    return m_allowPathsInLogMessages ? expanded : SensitiveDataFilter.RedactPathsInHtml(expanded);

                return RedactPathsUnlessAllowed(expanded);
            }
        }

        /// <summary>
        /// Gets the filtered set of log lines.
        /// </summary>
        protected IEnumerable<string> LogLines
        {
            get
            {
                var logdata = m_logstorage.AsEnumerable();
                if (m_maxmimumLogLines > 0)
                {
                    logdata = logdata.Take(m_maxmimumLogLines);
                    // The truncation marker is free text, which a reduced report may not carry
                    if (m_logstorage.Count > m_maxmimumLogLines && !m_reducedReporting)
                        logdata = logdata.Concat(new string[] { $"... and {m_logstorage.Count - m_maxmimumLogLines} more" });
                }

                // The stored lines are already redacted (see Configure) when paths are not allowed
                return logdata;
            }
        }

        public void OnFinish(IBasicResults? result, Exception? exception)
        {
            // Dispose the current log scope
            if (m_logscope != null)
            {
                try { m_logscope.Dispose(); }
                catch { }
                m_logscope = null;
            }

            if (!m_isConfigured)
                return;

            //If we do not report this action, then skip
            var isKnownOperation = Utility.Utility.TryParseEnum<OperationMode>(m_operationname, out var operation);
            if (!m_sendAll && !(isKnownOperation && m_sendOperations.Contains(operation)))
                return;

            ParsedResultType level;
            if (exception != null)
                level = ParsedResultType.Fatal;
            else if (result != null)
                level = result.ParsedResult;
            else
                level = ParsedResultType.Error;

            m_parsedresultlevel = level.ToString();

            if (!m_levels.Any(x => string.Equals(x, "all", StringComparison.OrdinalIgnoreCase)))
            {
                //Check if this level should send a report
                if (!m_levels.Any(x => string.Equals(x, level.ToString(), StringComparison.OrdinalIgnoreCase)))
                    return;
            }

            try
            {
                string body = m_body;
                string subject = m_subject;
                // A body that is a single rooted path, without template keys, names a file with the template
                if (body != DEFAULT_BODY && System.IO.Path.IsPathRooted(body) && body.IndexOfAny(['\r', '\n', '%']) < 0)
                {
                    try
                    {
                        body = System.IO.File.ReadAllText(body);
                    }
                    catch (Exception ex)
                    {
                        // The path of the file is not the report, and would be sent as it is
                        Logging.Log.WriteWarningMessage(LOGTAG, "ReportSubmitError", ex, "Invalid path, or unable to read file given as body");
                        body = DEFAULT_BODY;
                    }
                }

                body = ReplaceTemplate(body, result, exception, false);
                subject = ReplaceTemplate(subject, result, exception, true);

                // The paths were redacted while the templates were expanded, see ReplaceTemplate,
                // as a module may expand and send the report itself
                SendMessage(subject, body);
            }
            catch (Exception ex)
            {
                Exception? top = ex;
                var sb = new StringBuilder();
                while (top != null)
                {
                    if (sb.Length != 0)
                        sb.Append("--> ");
                    sb.AppendFormat("{0}: {1}{2}", top.GetType().FullName, top.Message, Environment.NewLine);
                    top = top.InnerException;
                }

                Logging.Log.WriteWarningMessage(LOGTAG, "ReportSubmitError", ex, Strings.ReportHelper.SendMessageFailedError(sb.ToString()));
            }

        }
    }
}
