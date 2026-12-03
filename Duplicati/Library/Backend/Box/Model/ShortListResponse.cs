using Newtonsoft.Json;

namespace Duplicati.Library.Backend.Box;

public class ShortListResponse : FileList
{
    [JsonProperty("order")] public OrderEntry[]? Order { get; set; }
    /// <summary>
    /// The marker of the next page in marker paging; null or empty on the last page
    /// </summary>
    [JsonProperty("next_marker")] public string? NextMarker { get; set; }
}
