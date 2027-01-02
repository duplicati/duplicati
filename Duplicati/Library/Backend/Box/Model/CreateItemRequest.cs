using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class CreateItemRequest
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("parent")] public IDReference? Parent { get; set; }
}