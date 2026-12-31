using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class IDReference
{
    [JsonPropertyName("id")] public string? ID { get; set; }
}