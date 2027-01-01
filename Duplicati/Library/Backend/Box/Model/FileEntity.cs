using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class FileEntity : MiniFolder
{
    public FileEntity()
    {
        Size = -1;
    }

    [JsonPropertyName("sha1")] public string? SHA1 { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("modified_at")]
    public DateTime? ModifiedAt { get; set; }
}