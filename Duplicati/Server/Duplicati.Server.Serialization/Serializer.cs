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

using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Duplicati.Server.Serialization
{
    /// <summary>
    /// Reads and writes the configuration as JSON, such as the exported backups
    /// </summary>
    public static class Serializer
    {
        /// <summary>
        /// The options for reading and writing JSON. As exported configurations are kept, and can be
        /// written by hand, the options for reading are lenient about how the values are written.
        /// </summary>
        public static JsonSerializerOptions JsonOptions { get; } = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            // The output is not placed inside HTML
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { AllowMissingValues } },
            Converters =
            {
                new DayOfWeekStringEnumConverter(),
                new JsonStringEnumConverter(),
                new InterfaceConverterFactory(),
                new LenientStringConverter(),
                new LenientBooleanConverter(),
                new LenientDateTimeConverter()
            }
        };

        /// <summary>
        /// The options for writing files that can be read by a person
        /// </summary>
        private static readonly JsonSerializerOptions IndentedOptions = new(JsonOptions) { WriteIndented = true };

        /// <summary>
        /// The <c>required</c> keyword is for the code creating the values,
        /// a file from another version does not have to hold them all
        /// </summary>
        private static void AllowMissingValues(JsonTypeInfo type)
        {
            foreach (var property in type.Properties)
                property.IsRequired = false;
        }

        public static void SerializeJson(TextWriter sw, object o, bool preventDispose = false)
        {
            using (preventDispose ? null : sw)
            {
                sw.Write(JsonSerializer.Serialize(o, o.GetType(), IndentedOptions));
                sw.Flush();
            }
        }

        /// <summary>
        /// Reads a value
        /// </summary>
        /// <param name="sr">The reader with the JSON text</param>
        /// <returns>The value, or the default value if there is no text</returns>
        public static T? Deserialize<T>(TextReader sr)
        {
            var text = sr.ReadToEnd();
            return string.IsNullOrWhiteSpace(text)
                ? default
                : JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
    }
}
