using System.Text.Json;
using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class ErrorResponse
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("status")] public int Status { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("help_url")] public string? HelpUrl { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("context_info")] public ErrorContextInfo? ContextInfo { get; set; }

    /// <summary>
    /// Gets the items that already use the requested name, if the error reports any
    /// </summary>
    /// <returns>The conflicting items</returns>
    public IEnumerable<MiniFolder> GetConflictingItems()
    {
        if (ContextInfo?.Conflicts is not { } conflicts)
            return [];

        var result = new List<MiniFolder>();
        foreach (var item in conflicts.ValueKind == JsonValueKind.Array ? conflicts.EnumerateArray().AsEnumerable() : [conflicts])
        {
            try
            {
                var parsed = item.Deserialize<MiniFolder>(JsonWebHelperHttpClient.JsonOptions);
                if (parsed != null)
                    result.Add(parsed);
            }
            catch (JsonException)
            {
                // Not an item description, so there is nothing to use here
            }
        }

        return result;
    }
}

public class ErrorContextInfo
{
    /// <summary>
    /// The items that already use the requested name.
    /// Box reports a list when creating a folder and a single item for file
    /// operations, so this is kept untyped and read through
    /// <see cref="ErrorResponse.GetConflictingItems"/>.
    /// </summary>
    [JsonPropertyName("conflicts")] public JsonElement? Conflicts { get; set; }
}
