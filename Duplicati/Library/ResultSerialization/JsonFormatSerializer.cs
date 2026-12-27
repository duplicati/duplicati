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
using System.Text.Json;
using Duplicati.Library.Interface;

namespace Duplicati.Library.ResultSerialization
{
    /// <summary>
    /// Implements serialization of results to JSON
    /// </summary>
    public class JsonFormatSerializer : IResultFormatSerializer
    {
        /// <summary>
        /// The options for reports, where the messages are sent as log lines instead
        /// </summary>
        private static readonly JsonSerializerOptions ReportOptions = ResultJsonOptions.Create(
            [
                nameof(IBasicResults.Warnings),
                nameof(IBasicResults.Errors),
                nameof(IBasicResults.Messages)
            ],
            excludeUnsetStatistics: true);

        /// <summary>
        /// The options for the results stored in the operation log
        /// </summary>
        private static readonly JsonSerializerOptions ResultOptions = ResultJsonOptions.Create([], excludeUnsetStatistics: true);

        /// <summary>
        /// Serialize the specified result and logLines.
        /// </summary>
        /// <returns>The serialized result string.</returns>
        /// <param name="result">The result to serialize.</param>
        /// <param name="exception">The exception, if any</param>
        /// <param name="loglines">The log lines to serialize.</param>
        /// <param name="additional">Additional parameters to include</param>
        public string Serialize(object? result, Exception? exception, IEnumerable<string>? loglines, Dictionary<string, string>? additional)
        {
            return JsonSerializer.Serialize(
                new
                {
                    // Exceptions have members that cannot be serialized
                    Data = result is Exception ? result.ToString() : result,
                    Extra = additional,
                    LogLines = loglines,
                    Exception = exception?.ToString()
                },
                ReportOptions
            );
        }

        /// <summary>
        /// Serializes the results for the operation log.
        /// </summary>
        /// <returns>The serialized result string.</returns>
        /// <param name="result">The result to serialize.</param>
        public string SerializeResults(IBasicResults result)
            => JsonSerializer.Serialize(result, ResultOptions);

        /// <summary>
        /// Returns the format that the serializer represents
        /// </summary>
        public ResultExportFormat Format => ResultExportFormat.Json;
    }
}
