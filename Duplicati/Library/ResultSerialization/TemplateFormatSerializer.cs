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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using HandlebarsDotNet;

namespace Duplicati.Library.ResultSerialization
{
    /// <summary>
    /// Implements serialization of results using Handlebars templates.
    /// This allows users to fully customize the report output format.
    /// </summary>
    public class TemplateFormatSerializer : IResultFormatSerializer
    {
        /// <summary>
        /// The Handlebars instance configured for report rendering
        /// </summary>
        private readonly IHandlebars _handlebars;

        /// <summary>
        /// The compiled template function
        /// </summary>
        private readonly HandlebarsTemplate<object, object> _template;

        /// <summary>
        /// The template source string (for debugging/logging)
        /// </summary>
        private readonly string _templateSource;

        /// <summary>
        /// Default template name to use when no custom template is provided
        /// </summary>
        public const string DefaultTemplateName = "default";

        /// <summary>
        /// Prefix of the embedded template resource names
        /// </summary>
        private const string TemplateResourcePrefix = "Duplicati.Library.ResultSerialization.Templates.";

        /// <summary>
        /// Creates a new instance with the default embedded template
        /// </summary>
        public TemplateFormatSerializer()
            : this(LoadEmbeddedTemplate(DefaultTemplateName), false)
        {
        }

        /// <summary>
        /// Creates a new instance with the specified template source or name
        /// </summary>
        /// <param name="templateSourceOrName">The Handlebars template source or template name</param>
        /// <param name="isTemplateName">If true, templateSourceOrName is treated as a template name; if false, as template content</param>
        public TemplateFormatSerializer(string templateSourceOrName, bool isTemplateName)
        {
            string templateSource;
            if (isTemplateName)
                templateSource = LoadEmbeddedTemplate(templateSourceOrName);
            else
                templateSource = templateSourceOrName;

            _templateSource = templateSource ?? throw new ArgumentNullException(nameof(templateSourceOrName));
            _handlebars = Handlebars.Create(new HandlebarsConfiguration
            {
                FormatProvider = CultureInfo.InvariantCulture
            });
            RegisterHelpers();
            _template = _handlebars.Compile(templateSource);
        }

        /// <summary>
        /// Whether the template renders HTML, which is the case when it starts with a tag,
        /// such as a doctype. Values written with <c>{{value}}</c> are HTML encoded by the template.
        /// </summary>
        public bool IsHtml => _templateSource.TrimStart().StartsWith("<", StringComparison.Ordinal);

        /// <summary>
        /// Creates a serializer from a template file path
        /// </summary>
        /// <param name="filePath">Path to the template file</param>
        /// <returns>A new TemplateFormatSerializer instance</returns>
        public static TemplateFormatSerializer FromFile(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"Template file not found: {filePath}", filePath);

            var templateContent = File.ReadAllText(filePath);
            return new TemplateFormatSerializer(templateContent, false);
        }

        /// <summary>
        /// Registers custom Handlebars helpers for report formatting
        /// </summary>
        private void RegisterHelpers()
        {
            // Helper to format file sizes in human-readable form
            _handlebars.RegisterHelper("formatSize", (output, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                {
                    output.Write("0 B");
                    return;
                }

                if (!long.TryParse(argument.ToString(), out var bytes))
                {
                    output.Write(argument.ToString());
                    return;
                }

                string[] sizes = { "B", "KB", "MB", "GB", "TB" };
                int order = 0;
                double size = bytes;
                while (size >= 1024 && order < sizes.Length - 1)
                {
                    order++;
                    size /= 1024;
                }
                output.Write($"{size.ToString("0.##", CultureInfo.InvariantCulture)} {sizes[order]}");
            });

            // Helper to format durations
            _handlebars.RegisterHelper("formatDuration", (output, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                {
                    output.Write("0s");
                    return;
                }

                if (argument is TimeSpan ts)
                {
                    output.Write(FormatTimeSpan(ts));
                    return;
                }

                if (double.TryParse(argument.ToString(), out var seconds))
                {
                    output.Write(FormatTimeSpan(TimeSpan.FromSeconds(seconds)));
                    return;
                }

                output.Write(argument.ToString());
            });

            // Helper to format dates
            _handlebars.RegisterHelper("formatDate", (output, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                {
                    output.Write("");
                    return;
                }

                var format = arguments.Length > 1 ? arguments[1]?.ToString() : "yyyy-MM-dd HH:mm:ss";

                if (argument is DateTime dt)
                {
                    output.Write(dt.ToString(format));
                    return;
                }

                if (DateTime.TryParse(argument.ToString(), out var parsed))
                {
                    output.Write(parsed.ToString(format));
                    return;
                }

                output.Write(argument.ToString());
            });

            // Helper to format dates in local time with English month and day names
            _handlebars.RegisterHelper("formatLocalDate", (output, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                    return;

                var format = arguments.Length > 1 ? arguments[1]?.ToString() : "yyyy-MM-dd HH:mm:ss";

                DateTime date;
                if (argument is DateTime dt)
                    date = dt;
                else if (!DateTime.TryParse(argument.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out date))
                    return;

                // A time that was never set is left out
                if (date.Ticks == 0)
                    return;

                output.Write(date.ToLocalTime().ToString(format, CultureInfo.InvariantCulture));
            });

            // Helper to format whole numbers with thousands separators
            _handlebars.RegisterHelper("formatNumber", (output, context, arguments) =>
            {
                output.Write(FormatNumber(arguments.Length == 0 ? 0 : ParseNumber(arguments[0])));
            });

            // Helper to write a count with the singular or plural word that goes with it
            _handlebars.RegisterHelper("plural", (output, context, arguments) =>
            {
                var count = arguments.Length == 0 ? 0 : ParseNumber(arguments[0]);
                output.Write(FormatNumber(count));
                if (arguments.Length > 2)
                    output.Write($" {(count == 1 ? arguments[1] : arguments[2])}");
            });

            // Helper to add numbers, for use as a subexpression, e.g. {{formatSize (sum a b)}}
            _handlebars.RegisterHelper("sum", (context, arguments) =>
            {
                long total = 0;
                foreach (var argument in arguments)
                    total += ParseNumber(argument);
                return total;
            });

            // Helper to format durations in words, e.g. "26 minutes 30 seconds"
            _handlebars.RegisterHelper("formatDurationLong", (output, context, arguments) =>
            {
                var duration = TimeSpan.Zero;
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument != null)
                {
                    if (argument is TimeSpan ts)
                        duration = ts;
                    else if (TimeSpan.TryParse(argument.ToString(), CultureInfo.InvariantCulture, out var parsed))
                        duration = parsed;
                    else if (double.TryParse(argument.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                        duration = TimeSpan.FromSeconds(seconds);
                }

                output.Write(FormatTimeSpanLong(duration));
            });

            // Helper for conditional equality
            _handlebars.RegisterHelper("eq", (output, options, context, arguments) =>
            {
                if (arguments.Length < 2)
                {
                    options.Inverse(output, context);
                    return;
                }

                var left = arguments[0]?.ToString() ?? "";
                var right = arguments[1]?.ToString() ?? "";

                if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
                    options.Template(output, context);
                else
                    options.Inverse(output, context);
            });

            // Helper for status-based CSS classes or indicators
            _handlebars.RegisterHelper("statusClass", (output, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                {
                    output.Write("unknown");
                    return;
                }

                var status = (argument.ToString() ?? string.Empty).ToLowerInvariant();
                var result = status switch
                {
                    "success" => "success",
                    "warning" => "warning",
                    "error" => "error",
                    "fatal" => "fatal",
                    _ => "unknown"
                };
                output.Write(result);
            });

            // Helper to iterate over object properties
            _handlebars.RegisterHelper("eachProperty", (output, options, context, arguments) =>
            {
                var argument = arguments.Length == 0 ? null : arguments[0];
                if (argument == null)
                    return;

                var obj = argument;
                if (obj is IDictionary<string, object> dict)
                {
                    foreach (var kvp in dict)
                    {
                        options.Template(output, new { Key = kvp.Key, Value = kvp.Value });
                    }
                }
                else if (obj is IDictionary<string, string> stringDict)
                {
                    foreach (var kvp in stringDict)
                    {
                        options.Template(output, new { Key = kvp.Key, Value = kvp.Value });
                    }
                }
                else
                {
                    var type = obj.GetType();
                    foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        try
                        {
                            var value = prop.GetValue(obj);
                            options.Template(output, new { Key = prop.Name, Value = value });
                        }
                        catch
                        {
                            // Skip properties that throw exceptions
                        }
                    }
                }
            });
        }

        private static string FormatTimeSpan(TimeSpan ts)
        {
            if (ts.TotalDays >= 1)
                return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
            if (ts.TotalMinutes >= 1)
                return $"{(int)ts.TotalMinutes}m {ts.Seconds}s";
            return $"{ts.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s";
        }

        /// <summary>
        /// Reads a whole number from a template value; a missing or non-numeric value counts as zero
        /// </summary>
        /// <param name="value">The template value</param>
        /// <returns>The number</returns>
        private static long ParseNumber(object? value)
        {
            if (value == null)
                return 0;
            if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                return number;
            if (double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
                return (long)fraction;
            return 0;
        }

        /// <summary>
        /// Formats a whole number with thousands separators
        /// </summary>
        /// <param name="number">The number</param>
        /// <returns>The formatted number</returns>
        private static string FormatNumber(long number)
            => number.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>
        /// Formats a duration in words, leaving out the units that are zero
        /// </summary>
        /// <param name="ts">The duration</param>
        /// <returns>The formatted duration</returns>
        private static string FormatTimeSpanLong(TimeSpan ts)
        {
            static string Unit(long count, string singular, string plural)
                => $"{FormatNumber(count)} {(count == 1 ? singular : plural)}";

            var parts = new List<string>();
            if (ts.Days > 0)
                parts.Add(Unit(ts.Days, "day", "days"));
            if (ts.Hours > 0)
                parts.Add(Unit(ts.Hours, "hour", "hours"));
            if (ts.Minutes > 0)
                parts.Add(Unit(ts.Minutes, "minute", "minutes"));
            if (ts.Seconds > 0 || parts.Count == 0)
                parts.Add(Unit(Math.Max(0, ts.Seconds), "second", "seconds"));

            return string.Join(" ", parts);
        }

        /// <summary>
        /// Loads an embedded template by name
        /// </summary>
        private static string LoadEmbeddedTemplate(string templateName)
        {
            var assembly = typeof(TemplateFormatSerializer).Assembly;
            var resourceName = $"{TemplateResourcePrefix}{templateName}.hbs";

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                // Fall back to the default template if the requested one does not exist
                var defaultResource = $"{TemplateResourcePrefix}{DefaultTemplateName}.hbs";
                using var defaultStream = assembly.GetManifestResourceStream(defaultResource);
                if (defaultStream == null)
                    return GetFallbackTemplate();

                using var defaultReader = new StreamReader(defaultStream);
                return defaultReader.ReadToEnd();
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// Returns a simple fallback template if no embedded templates are found
        /// </summary>
        private static string GetFallbackTemplate()
        {
            return @"Duplicati {{OperationName}} Report
======================================

Status: {{ParsedResult}}
Backup Name: {{BackupName}}
Machine: {{MachineName}}

{{#if Data}}
{{#eachProperty Data}}
{{Key}}: {{Value}}
{{/eachProperty}}
{{/if}}

{{#if LogLines}}
Log Messages:
{{#each LogLines}}
  {{this}}
{{/each}}
{{/if}}

{{#if Exception}}
Exception: {{Exception}}
{{/if}}
";
        }

        /// <summary>
        /// Returns a list of available embedded template names
        /// </summary>
        public static IEnumerable<string> GetAvailableTemplates()
        {
            var assembly = typeof(TemplateFormatSerializer).Assembly;
            var prefix = TemplateResourcePrefix;
            var suffix = ".hbs";

            return assembly.GetManifestResourceNames()
                .Where(n => n.StartsWith(prefix) && n.EndsWith(suffix))
                .Select(n => n.Substring(prefix.Length, n.Length - prefix.Length - suffix.Length))
                .OrderBy(n => n);
        }

        /// <summary>
        /// Serialize the specified result using the Handlebars template
        /// </summary>
        public string Serialize(object? result, Exception? exception, IEnumerable<string>? loglines, Dictionary<string, string>? additional)
        {
            var context = new Dictionary<string, object?>
            {
                ["Data"] = result,
                ["Exception"] = exception?.ToString(),
                ["LogLines"] = loglines?.ToList() ?? new List<string>()
            };

            // Add additional parameters directly to the context
            if (additional != null)
            {
                foreach (var kvp in additional)
                {
                    context[kvp.Key] = kvp.Value;
                }
            }

            return _template(context);
        }

        /// <summary>
        /// Returns the format that the serializer represents
        /// </summary>
        public ResultExportFormat Format => ResultExportFormat.Template;
    }
}
