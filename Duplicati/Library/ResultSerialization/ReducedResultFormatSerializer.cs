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
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Duplicati.Library.Logging;

namespace Duplicati.Library.ResultSerialization
{
    /// <summary>
    /// Wraps any result serializer so the serialized result carries no text: the result is
    /// replaced by its reduced view (see <see cref="ReducedResultView"/>) and the exception by
    /// its type name and help id. Log lines and extra data are passed through unchanged, since
    /// the report modules reduce those at capture time.
    /// </summary>
    public sealed class ReducedResultFormatSerializer : IResultFormatSerializer
    {
        /// <summary>
        /// The serializer that renders the reduced view
        /// </summary>
        private readonly IResultFormatSerializer m_inner;

        /// <summary>
        /// Creates a reduced serializer around an existing one
        /// </summary>
        /// <param name="inner">The serializer that renders the reduced view</param>
        public ReducedResultFormatSerializer(IResultFormatSerializer inner)
        {
            m_inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <inheritdoc />
        public ResultExportFormat Format => m_inner.Format;

        /// <inheritdoc />
        public string Serialize(object? result, Exception? exception, IEnumerable<string>? loglines, Dictionary<string, string>? additional)
            => m_inner.Serialize(
                ReducedResultView.Create(result),
                exception == null ? null : new ReducedReportException(exception),
                loglines,
                additional);
    }

    /// <summary>
    /// An exception whose message and text are the reduced form of another exception: the type
    /// name and help id only. Passed to the inner serializers in place of the real exception, so
    /// every format renders the same reduced text without knowing about reduced mode.
    /// </summary>
    public sealed class ReducedReportException : Exception
    {
        /// <summary>
        /// The reduced text
        /// </summary>
        private readonly string m_text;

        /// <summary>
        /// Creates the reduced form of an exception
        /// </summary>
        /// <param name="source">The exception to reduce</param>
        public ReducedReportException(Exception source)
            : base(ReducedReportFormat.FormatException(source ?? throw new ArgumentNullException(nameof(source))))
        {
            m_text = Message;
        }

        /// <inheritdoc />
        public override string ToString() => m_text;
    }

    /// <summary>
    /// Builds the reduced view of a result object: numbers, booleans, dates, durations and a
    /// short allowlist of named strings are kept, every other string (messages, warnings,
    /// errors, paths, verification lists) is dropped at any depth. The view is a plain
    /// dictionary tree, which every serializer can render.
    /// </summary>
    public static class ReducedResultView
    {
        /// <summary>
        /// String-valued properties that survive the reduction. Mirrors the receivers' allowlist.
        /// Every name must only ever hold an enum name or a module name, never a message or a path.
        /// </summary>
        public static readonly IReadOnlySet<string> AllowedStringProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "MainOperation",
            "ParsedResult",
            "Mode",
            "Version",
            "EncryptionModule",
            "CompressionModule",
            "Reason"
        };

        /// <summary>
        /// Allowed properties whose value must also look like an enum member name to survive.
        /// "Reason" is the restore test failure and budget reason, but the name invites reuse
        /// for free text, so a sentence or a path under it is dropped like any other string.
        /// </summary>
        public static readonly IReadOnlySet<string> EnumValuedProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "Reason"
        };

        /// <summary>
        /// An enum member name: letters, digits and underscores only
        /// </summary>
        private static readonly Regex EnumNamePattern = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// A serialized date-time, which carries no report content
        /// </summary>
        private static readonly Regex DateTimePattern = new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// A serialized duration, which carries no report content
        /// </summary>
        private static readonly Regex DurationPattern = new Regex(@"^-?(\d+\.)?\d{2}:\d{2}:\d{2}(\.\d{1,7})?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// Creates the reduced view of a result. A null result stays null; an exception used as
        /// the result is reduced to its type name and help id.
        /// </summary>
        /// <param name="result">The result to reduce</param>
        /// <returns>The reduced view</returns>
        public static object? Create(object? result)
        {
            if (result == null)
                return null;

            if (result is Exception exception)
                return new ReducedReportException(exception);

            // Serialize the way the JSON report does, so the same properties are considered,
            // then strip on the element tree rather than on the typed object
            return Reduce(JsonSerializer.SerializeToElement(result, result.GetType(), Options));
        }

        /// <summary>
        /// The options that leave out the task control members and task-typed properties of the
        /// result classes, as the JSON report serializer does
        /// </summary>
        private static readonly JsonSerializerOptions Options = ResultJsonOptions.Create([], excludeUnsetStatistics: false);

        /// <summary>
        /// Returns whether a string value is a date-time or duration
        /// </summary>
        /// <param name="value">The value</param>
        /// <returns><c>true</c> when the value carries no report content</returns>
        public static bool IsDateOrDurationValue(string? value)
            => value != null && (DateTimePattern.IsMatch(value) || DurationPattern.IsMatch(value));

        /// <summary>
        /// Returns whether a string property survives the reduction: the name is allowed and,
        /// for an enum-valued property, the value is shaped like an enum member name
        /// </summary>
        /// <param name="name">The property name</param>
        /// <param name="value">The string value</param>
        /// <returns><c>true</c> when the value is kept</returns>
        public static bool IsAllowedStringProperty(string name, string? value)
            => value != null
                && AllowedStringProperties.Contains(name)
                && (!EnumValuedProperties.Contains(name) || EnumNamePattern.IsMatch(value));

        /// <summary>
        /// Reduces an element tree to a dictionary/list tree of allowed values
        /// </summary>
        /// <param name="element">The element to reduce</param>
        /// <returns>The reduced value, or null when nothing survives</returns>
        private static object? Reduce(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var dict = new Dictionary<string, object?>();
                    foreach (var prop in element.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            var text = prop.Value.GetString();
                            if (IsDateOrDurationValue(text))
                                dict[prop.Name] = NormalizeDate(text!);
                            else if (IsAllowedStringProperty(prop.Name, text))
                                dict[prop.Name] = text;
                            continue;
                        }

                        dict[prop.Name] = Reduce(prop.Value);
                    }
                    return dict;

                case JsonValueKind.Array:
                    var list = new List<object?>();
                    foreach (var item in element.EnumerateArray())
                    {
                        // Strings in arrays are messages, warnings, errors or paths; only dates survive
                        if (item.ValueKind == JsonValueKind.String && !IsDateOrDurationValue(item.GetString()))
                            continue;

                        list.Add(Reduce(item));
                    }
                    return list;

                case JsonValueKind.String:
                    var value = element.GetString();
                    return IsDateOrDurationValue(value) ? NormalizeDate(value!) : null;

                case JsonValueKind.Number:
                    return element.TryGetInt64(out var number) ? number : element.GetDouble();

                case JsonValueKind.True:
                    return true;

                case JsonValueKind.False:
                    return false;

                default:
                    return null;
            }
        }

        /// <summary>
        /// Returns a date-time with all its fractional digits, and any other value as it is
        /// </summary>
        /// <param name="value">The date-time or duration</param>
        /// <returns>The value</returns>
        private static string NormalizeDate(string value)
            => DateTimePattern.IsMatch(value) && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
                ? date.ToString("o")
                : value;
    }
}
