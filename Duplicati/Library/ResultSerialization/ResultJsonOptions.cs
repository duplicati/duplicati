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
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Duplicati.Library.Interface;

namespace Duplicati.Library.ResultSerialization
{
    /// <summary>
    /// Creates the options used to serialize results to JSON
    /// </summary>
    internal static class ResultJsonOptions
    {
        /// <summary>
        /// Creates options that write results by their actual types, without the task control members
        /// </summary>
        /// <param name="excludes">The names of further properties to leave out.</param>
        /// <param name="excludeUnsetStatistics">Leave out the properties the backend statistics never assign.</param>
        /// <returns>The options.</returns>
        public static JsonSerializerOptions Create(IEnumerable<string> excludes, bool excludeUnsetStatistics)
        {
            var excluded = new HashSet<string>(excludes, StringComparer.Ordinal) { "TaskReader", "TaskControl" };

            return new JsonSerializerOptions
            {
                IncludeFields = true,
                // The reports are not embedded in HTML, and are read by people as well
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                Converters = { new JsonStringEnumConverter(), new ActualTypeConverterFactory() },
                TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info => RemoveProperties(info, excluded, excludeUnsetStatistics) }
                }
            };
        }

        /// <summary>
        /// The properties the backend statistics inherit from the result base class without
        /// ever assigning them, so they serialize as a zero DateTime and an empty duration.
        /// The text output leaves them out for the same reason; see BasicResults.ToString.
        /// </summary>
        private static readonly HashSet<string> UnsetOnBackendStatistics = new HashSet<string>(StringComparer.Ordinal)
        {
            "MainOperation",
            "BeginTime",
            "EndTime",
            "Duration"
        };

        /// <summary>
        /// Removes the properties that are not part of the output, and leaves out those
        /// the result asks not to write with a ShouldSerialize method
        /// </summary>
        private static void RemoveProperties(JsonTypeInfo info, HashSet<string> excluded, bool excludeUnsetStatistics)
        {
            if (info.Kind != JsonTypeInfoKind.Object)
                return;

            var isBackendStatistics = typeof(IBackendStatstics).IsAssignableFrom(info.Type);
            for (var i = info.Properties.Count - 1; i >= 0; i--)
            {
                var property = info.Properties[i];
                if (excluded.Contains(property.Name)
                    || typeof(Task).IsAssignableFrom(property.PropertyType)
                    // Callbacks, such as the one that watches the upload limit, are not part of the result
                    || typeof(Delegate).IsAssignableFrom(property.PropertyType)
                    // The backend statistics return themselves as their own backend statistics
                    || (isBackendStatistics && property.Name == nameof(IBackendStatsticsReporter.BackendStatistics))
                    || (isBackendStatistics && excludeUnsetStatistics && UnsetOnBackendStatistics.Contains(property.Name)))
                    info.Properties.RemoveAt(i);
                else if (property.AttributeProvider is MemberInfo member
                    && info.Type.GetMethod("ShouldSerialize" + member.Name, Type.EmptyTypes) is { } method && method.ReturnType == typeof(bool))
                    property.ShouldSerialize = (obj, _) => (bool)method.Invoke(obj, null)!;
            }
        }

        /// <summary>
        /// Writes values declared as an interface by their actual type. The results are declared
        /// as interfaces, which would otherwise only write the members of that interface.
        /// </summary>
        private sealed class ActualTypeConverterFactory : JsonConverterFactory
        {
            /// <inheritdoc />
            public override bool CanConvert(Type typeToConvert)
                => typeToConvert.IsInterface && !typeof(IEnumerable).IsAssignableFrom(typeToConvert);

            /// <inheritdoc />
            public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
                => (JsonConverter)Activator.CreateInstance(typeof(ActualTypeConverter<>).MakeGenericType(typeToConvert))!;
        }

        /// <summary>
        /// Writes a value by its actual type
        /// </summary>
        /// <typeparam name="T">The declared type.</typeparam>
        private sealed class ActualTypeConverter<T> : JsonConverter<T>
            where T : class
        {
            /// <inheritdoc />
            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => throw new NotSupportedException();

            /// <inheritdoc />
            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
                => JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }
}
