using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class OrderEntry
{
    [JsonPropertyName("by")] public string? By { get; set; }
    [JsonPropertyName("direction")] public string? Direction { get; set; }
}