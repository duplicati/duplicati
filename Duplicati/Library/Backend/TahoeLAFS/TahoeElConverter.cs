using System.Text.Json;
using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend;

/// <summary>
/// Reads a node, which is an array with the type of the node and an object with its details
/// </summary>
internal class TahoeElConverter : JsonConverter<TahoeEl>
{
    /// <inheritdoc/>
    public override bool HandleNull => true;

    /// <inheritdoc/>
    public override TahoeEl Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("A node must be an array");

        var result = new TahoeEl();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    result.Nodetype = reader.GetString();
                    break;
                case JsonTokenType.StartObject:
                    result.Node = JsonSerializer.Deserialize<TahoeNode>(ref reader, options);
                    break;
                default:
                    reader.Skip();
                    break;
            }

        return result;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, TahoeEl value, JsonSerializerOptions options)
        => throw new NotImplementedException();
}
