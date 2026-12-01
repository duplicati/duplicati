// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Text.Encodings.Web;
using System.Text.Json;

namespace Duplicati.Proprietary.Office365;

/// <summary>
/// Writes directory objects as JSON that is the same from one backup to the next for as
/// long as the object is not changed, so that an unchanged object is stored as unchanged.
/// </summary>
internal static class DirectoryJson
{
    /// <summary>
    /// The annotation that is kept; it tells the kinds of a mixed collection apart.
    /// </summary>
    internal const string ODATA_TYPE = "@odata.type";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly IReadOnlyCollection<string> NO_EXCLUDED_PROPERTIES = [];

    /// <summary>
    /// Serializes a directory object. The properties are written in name order, and the
    /// OData annotations, which carry the request URL, are left out.
    /// </summary>
    /// <param name="element">The object as returned by Graph.</param>
    /// <param name="excludedProperties">The names of top-level properties to leave out.</param>
    /// <returns>The serialized object.</returns>
    public static byte[] Serialize(JsonElement element, IReadOnlyCollection<string> excludedProperties)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, WriterOptions))
            Write(writer, element, excludedProperties);
        return ms.ToArray();
    }

    /// <summary>
    /// Serializes a collection of directory objects, ordered by their ID as Graph does not
    /// return a collection in a fixed order.
    /// </summary>
    /// <param name="items">The objects as returned by Graph.</param>
    /// <returns>The serialized collection.</returns>
    public static byte[] SerializeCollection(IEnumerable<JsonElement> items)
    {
        var ordered = items
            .Select(x => (Key: GetString(x, "id") ?? x.GetRawText(), Item: x))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, WriterOptions))
        {
            writer.WriteStartArray();
            foreach (var (_, item) in ordered)
                Write(writer, item, NO_EXCLUDED_PROPERTIES);
            writer.WriteEndArray();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Gets a string property of an object.
    /// </summary>
    /// <param name="element">The object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The value, or <c>null</c> if the property is missing, empty or not a string.</returns>
    public static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(value.GetString())
                ? value.GetString()
                : null;

    private static void Write(Utf8JsonWriter writer, JsonElement element, IReadOnlyCollection<string> excludedProperties)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    if (property.Name.Contains('@') && property.Name != ODATA_TYPE)
                        continue;
                    if (excludedProperties.Contains(property.Name))
                        continue;

                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value, NO_EXCLUDED_PROPERTIES);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    Write(writer, item, NO_EXCLUDED_PROPERTIES);
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
