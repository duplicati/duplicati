using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class UploadEmail
{
    [JsonPropertyName("access")] public string? Access { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
}