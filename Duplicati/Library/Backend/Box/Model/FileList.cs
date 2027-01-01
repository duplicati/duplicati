using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class FileList
{
    [JsonPropertyName("total_count")] public long TotalCount { get; set; }
    [JsonPropertyName("entries")] public FileEntity[]? Entries { get; set; }
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("limit")] public long Limit { get; set; }
}