using System;
using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Box;

public class ListFolderResponse : MiniFolder
{
    [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
    [JsonPropertyName("modified_at")] public DateTime ModifiedAt { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("path_collection")] public FolderList? PathCollection { get; set; }
    [JsonPropertyName("created_by")] public MiniUser? CreatedBy { get; set; }
    [JsonPropertyName("modified_by")] public MiniUser? ModifiedBy { get; set; }
    [JsonPropertyName("owned_by")] public MiniUser? OwnedBy { get; set; }
    [JsonPropertyName("shared_link")] public MiniUser? SharedLink { get; set; }
    [JsonPropertyName("folder_upload_email")] public UploadEmail? FolderUploadEmail { get; set; }
    [JsonPropertyName("parent")] public MiniFolder? Parent { get; set; }
    [JsonPropertyName("item_status")] public string? ItemStatus { get; set; }
    [JsonPropertyName("item_collection")] public FileList? ItemCollection { get; set; }
}