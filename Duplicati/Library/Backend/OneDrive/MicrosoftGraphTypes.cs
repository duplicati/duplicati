// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Duplicati.Library.Backend.MicrosoftGraph
{
    /// Types are based on definitions from:
    /// https://developer.microsoft.com/en-us/graph/docs/api-reference/v1.0/resources/onedrive
    ///
    /// Note that some classes don't have the full set of properties defined, particularly if they don't seem like they are needed.

    /// <summary>
    /// Writes an enum in camel case, as Microsoft Graph names the values, and reads it in any case
    /// </summary>
    /// <typeparam name="T">The enum type</typeparam>
    public class GraphEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase)
        where T : struct, Enum
    {
    }

    public class Identity
    {
        [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        [JsonPropertyName("displayName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DisplayName { get; set; }
    }

    public class IdentitySet
    {
        /// <summary>
        /// The optional application associated with this action
        /// </summary>
        [JsonPropertyName("application"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Identity? Application { get; set; }

        /// <summary>
        /// The optional device associated with this action
        /// </summary>
        [JsonPropertyName("device"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Identity? Device { get; set; }

        /// <summary>
        /// The optional user associated with this action
        /// </summary>
        [JsonPropertyName("user"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Identity? User { get; set; }
    }

    public class BaseItem
    {
        [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        [JsonPropertyName("createdBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IdentitySet? CreatedBy { get; set; }

        [JsonPropertyName("createdDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? CreatedDateTime { get; set; }

        [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Description { get; set; }

        [JsonPropertyName("lastModifiedBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IdentitySet? LastModifiedBy { get; set; }

        [JsonPropertyName("lastModifiedDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? LastModifiedDateTime { get; set; }

        /// <summary>
        /// Note: OneDrive and OneDrive for Business don't allow the following characters in file names:
        ///   &quot; * : &lt; &gt; ? / \ |
        /// https://support.office.com/en-us/article/Invalid-file-names-and-file-types-in-OneDrive-OneDrive-for-Business-and-SharePoint-64883a5d-228e-48f5-b3d2-eb39e07630fa
        /// If appears it also follows the Windows conventions for handling leading and trailing spaces,
        /// meaning the ASCII space character is trimmed off of both the front and back of the file name:
        /// https://support.microsoft.com/en-us/help/2829981/support-for-whitespace-characters-in-file-and-folder-names-for-windows
        /// </summary>
        [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonPropertyName("webUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? WebUrl { get; set; }
    }

    [JsonConverter(typeof(GraphEnumConverter<QuotaState>))]
    public enum QuotaState
    {
        /// <summary>
        /// The drive has plenty of remaining quota
        /// </summary>
        Normal,

        /// <summary>
        /// Remaining quota is under 10%
        /// </summary>
        Nearing,

        /// <summary>
        /// Remaining quota is under 1%
        /// </summary>
        Critical,

        /// <summary>
        /// No remaining quota - files can only be deleted and no new files can be added
        /// </summary>
        Exceeded,
    }

    public class Quota
    {
        [JsonPropertyName("total"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Total { get; set; }

        [JsonPropertyName("used"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Used { get; set; }

        [JsonPropertyName("remaining"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Remaining { get; set; }

        [JsonPropertyName("deleted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Deleted { get; set; }

        [JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public QuotaState? State { get; set; }
    }

    [JsonConverter(typeof(GraphEnumConverter<DriveType>))]
    public enum DriveType
    {
        /// <summary>
        /// OneDrive personal drives
        /// </summary>
        Personal,

        /// <summary>
        /// OneDrive for Business drives
        /// </summary>
        Business,

        /// <summary>
        /// SharePoint document libraries
        /// </summary>
        DocumentLibrary,
    }

    public class Drive : BaseItem
    {
        [JsonPropertyName("driveType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DriveType? DriveType { get; set; }

        [JsonPropertyName("owner"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IdentitySet? Owner { get; set; }

        [JsonPropertyName("quota"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Quota? Quota { get; set; }
    }

    public class HashesType
    {
        /// <summary>
        /// SHA1 hash
        /// Available only in OneDrive personal
        /// </summary>
        [JsonPropertyName("sha1Hash"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sha1Hash { get; set; }

        /// <summary>
        /// CRC32 hash
        /// Available only in OneDrive personal
        /// </summary>
        [JsonPropertyName("crc32Hash"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Crc32Hash { get; set; }

        /// <summary>
        /// A proprietary hash of the file that can be used to determine if the file's contents have changed.
        /// Available on in OneDrive for Business and SharePoint Server 2016.
        /// </summary>
        [JsonPropertyName("quickXorHash"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? QuickXorHash { get; set; }
    }

    public class FileFacet
    {
        [JsonPropertyName("hashes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HashesType? Hashes { get; set; }

        [JsonPropertyName("mimeType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MimeType { get; set; }
    }

    [JsonConverter(typeof(GraphEnumConverter<SortBy>))]
    public enum SortBy
    {
        Default = 0,

        /// <summary>
        /// Sorted by 'name' property
        /// </summary>
        Name,

        /// <summary>
        /// Sorted by type of item
        /// </summary>
        Type,

        /// <summary>
        /// Sorted by 'size' property
        /// </summary>
        Size,

        /// <summary>
        /// Sorted by 'takenDateTime' property of the photos facet, or 'createdDateTime' if that isn't available
        /// </summary>
        TakenOrCreatedDateTime,

        /// <summary>
        /// Sorted by 'lastModifiedDateTime' property
        /// </summary>
        LastModifiedDateTime,

        /// <summary>
        /// Sorted by a custom user specified sequence
        /// </summary>
        Sequence,
    }

    [JsonConverter(typeof(GraphEnumConverter<SortOrder>))]
    public enum SortOrder
    {
        Ascending,
        Descending,
    }

    [JsonConverter(typeof(GraphEnumConverter<ViewType>))]
    public enum ViewType
    {
        Default = 0,
        Icons,
        Details,
        Thumbnails,
    }

    public class FolderView
    {
        [JsonPropertyName("sortBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SortBy? SortBy { get; set; }

        [JsonPropertyName("sortOrder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SortOrder? SortOrder { get; set; }

        [JsonPropertyName("viewType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ViewType? ViewType { get; set; }
    }

    public class FolderFacet
    {
        [JsonPropertyName("childCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? ChildCount { get; set; }

        [JsonPropertyName("view"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FolderView? View { get; set; }
    }

    /// <summary>
    /// Note: These results are different from those in the core DriveItem type -
    /// they are the times the client reported from the local file system.
    /// For example, if a file is created locally on Monday, but uploaded on Tuesday,
    /// the DriveItem.CreatedDateTime will be Tuesday, but FileSystemInfoFacet.CreatedDateTime will be Monday.
    /// </summary>
    public class FileSystemInfoFacet
    {
        [JsonPropertyName("createdDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? CreatedDateTime { get; set; }

        /// <summary>
        /// This is not available in OneDrive for Business or SharePoint.
        /// </summary>
        [JsonPropertyName("lastAccessedDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? LastAccessedDateTime { get; set; }

        [JsonPropertyName("lastModifiedDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? LastModifiedDateTime { get; set; }
    }

    public class PackageFacet
    {
        /// <summary>
        /// Package type - currently only oneNote is defined, but others could be used.
        /// </summary>
        [JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Type { get; set; }
    }

    public class DeletedFacet
    {
        [JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? State { get; set; }
    }

    public class RemoteItemFacet
    {
        [JsonPropertyName("remoteItem"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RemoteItemFacet? RemoteItem { get; set; }
    }

    public class RootFacet
    {
    }

    public class SpecialFolderFacet
    {
        /// <summary>
        /// The unique identifier which can be used under /drive/special/
        /// </summary>
        [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }
    }

    /// <summary>
    /// To get an item from one of these references:
    /// GET https://graph.microsoft.com/v1.0/drives/{driveId}/items/{id}
    /// </summary>
    public class ItemReference
    {
        [JsonPropertyName("driveId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DriveId { get; set; }

        [JsonPropertyName("driveType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DriveType? DriveType { get; set; }

        [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Path { get; set; }
    }

    [JsonConverter(typeof(GraphEnumConverter<ConflictBehavior>))]
    public enum ConflictBehavior
    {
        Fail,
        Replace,
        Rename,
    }

    public class DriveItem : BaseItem
    {
        [JsonPropertyName("parentReference"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ItemReference? ParentReference { get; set; }

        [JsonPropertyName("size"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Size { get; set; }

        [JsonPropertyName("file"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FileFacet? File { get; set; }

        [JsonPropertyName("folder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FolderFacet? Folder { get; set; }

        [JsonPropertyName("fileSystemInfo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FileSystemInfoFacet? FileSystemInfo { get; set; }

        [JsonPropertyName("package"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PackageFacet? Package { get; set; }

        [JsonPropertyName("deleted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DeletedFacet? Deleted { get; set; }

        [JsonPropertyName("remoteItem"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RemoteItemFacet? RemoteItem { get; set; }

        [JsonPropertyName("root"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RootFacet? Root { get; set; }

        [JsonPropertyName("specialFolder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpecialFolderFacet? SpecialFolder { get; set; }

        [JsonPropertyName("@microsoft.graph.conflictBehavior"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ConflictBehavior? ConflictBehavior { get; set; }

        [JsonPropertyName("@microsoft.graph.downloadUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DownloadUrl { get; set; }

        [JsonIgnore]
        public bool IsFile
        {
            get
            {
                return this.File != null;
            }
        }

        [JsonIgnore]
        public bool IsFolder
        {
            get
            {
                return this.Folder != null;
            }
        }

        [JsonIgnore]
        public bool IsPackage
        {
            get
            {
                return this.Package != null;
            }
        }

        [JsonIgnore]
        public bool TreatLikeFolder
        {
            get
            {
                return this.IsFolder || this.IsPackage;
            }
        }

        [JsonIgnore]
        public bool IsDeleted
        {
            get
            {
                return this.Deleted != null;
            }
        }

        [JsonIgnore]
        public bool IsRemoteItem
        {
            get
            {
                return this.RemoteItem != null;
            }
        }

        [JsonIgnore]
        public bool IsRoot
        {
            get
            {
                return this.Root != null;
            }
        }

        [JsonIgnore]
        public bool IsSpecialFolder
        {
            get
            {
                return this.SpecialFolder != null;
            }
        }
    }

    public class GraphCollection<T>
    {
        [JsonPropertyName("value"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public T[]? Value { get; set; }

        [JsonPropertyName("@odata.nextLink"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ODataNextLink { get; set; }
    }

    public class UploadSession
    {
        [JsonPropertyName("uploadUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? UploadUrl { get; set; }

        [JsonPropertyName("expirationDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? ExpirationDateTime { get; set; }

        [JsonPropertyName("nextExpectedRanges"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? NextExpectedRanges { get; set; }

        [JsonPropertyName("item"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DriveItem? Item { get; set; }
    }

    public class SharePointSite : BaseItem
    {
    }

    public class Group : BaseItem
    {
        [JsonPropertyName("mail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Mail { get; set; }

        [JsonPropertyName("proxyAddresses"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? ProxyAddresses { get; set; }

        [JsonPropertyName("mailNickname"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MailNickname { get; set; }

        [JsonPropertyName("groupTypes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? GroupTypes { get; set; }

        [JsonIgnore]
        public bool IsUnifiedGroup
        {
            get
            {
                if (this.GroupTypes != null)
                {
                    return this.GroupTypes.Any(type => string.Equals("Unified", type, StringComparison.OrdinalIgnoreCase));
                }

                return false;
            }
        }
    }
}
