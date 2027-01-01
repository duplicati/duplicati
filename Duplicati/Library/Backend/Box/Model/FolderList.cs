using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class FolderList
{
    [JsonPropertyName("total_count")] public long TotalCount { get; set; }
    [JsonPropertyName("entries")] public MiniFolder[]? Entries { get; set; }
}