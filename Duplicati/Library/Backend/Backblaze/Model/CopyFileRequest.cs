using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.Backblaze.Model
{
    public class CopyFileRequest
    {
        [JsonPropertyName("sourceFileId")]
        public string SourceFileId { get; set; }

        [JsonPropertyName("fileName")]
        public string FileName { get; set; }

        [JsonPropertyName("metadataDirective")]
        public string MetadataDirective { get; set; } = "COPY";

        public CopyFileRequest(string sourceFileId, string fileName)
        {
            SourceFileId = sourceFileId;
            FileName = fileName;
        }
    }
}
