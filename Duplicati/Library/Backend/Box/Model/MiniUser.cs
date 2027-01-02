using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class MiniUser : IDReference
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("login")] public string? Login { get; set; }
}