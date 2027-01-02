using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class MiniFolder : IDReference
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("etag")] public string? ETag { get; set; }
    [JsonPropertyName("sequence_id")] public string? SequenceID { get; set; }
}