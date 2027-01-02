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

using System.Collections.Specialized;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Backend.WebApi
{
    public static class GoogleCloudStorage
    {
        // From: https://cloud.google.com/storage/docs/bucket-locations
        public static readonly KeyValuePair<string, string?>[] KNOWN_GCS_LOCATIONS = {
            new KeyValuePair<string, string?>("(default)", null),
            new KeyValuePair<string, string?>("Europe", "EU"),
            new KeyValuePair<string, string?>("United States", "US"),
            new KeyValuePair<string, string?>("Asia", "ASIA"),

            //Regional buckets: https://cloud.google.com/storage/docs/regional-buckets
            new KeyValuePair<string, string?>("Eastern Asia-Pacific", "ASIA-EAST1"),
            new KeyValuePair<string, string?>("Central United States 1", "US-CENTRAL1"),
            new KeyValuePair<string, string?>("Central United States 2", "US-CENTRAL2"),
            new KeyValuePair<string, string?>("Eastern United States 1", "US-EAST1"),
            new KeyValuePair<string, string?>("Eastern United States 2", "US-EAST2"),
            new KeyValuePair<string, string?>("Eastern United States 3", "US-EAST3"),
            new KeyValuePair<string, string?>("Western United States", "US-WEST1"),
        };


        public static readonly KeyValuePair<string, string?>[] KNOWN_GCS_STORAGE_CLASSES = {
            new KeyValuePair<string, string?>("(default)", null),
            new KeyValuePair<string, string?>("Standard", "STANDARD"),
            new KeyValuePair<string, string?>("Durable Reduced Availability (DRA)", "DURABLE_REDUCED_AVAILABILITY"),
            new KeyValuePair<string, string?>("Nearline", "NEARLINE"),
            new KeyValuePair<string, string?>("Coldline", "COLDLINE"),
            new KeyValuePair<string, string?>("Archive", "ARCHIVE"),
        };

        public static string[] Hosts(string? endpoint) =>
        [
            new System.Uri(Url.AtEndpoint(endpoint, Url.UPLOAD)).Host,
            new System.Uri(Url.AtEndpoint(endpoint, Url.API)).Host
        ];

        public static string DeleteUrl(string? endpoint, string bucketId, string objectId)
        {
            var path = BucketObjectPath(bucketId, objectId);

            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, path, null, false));
        }

        public static string CreateFolderUrl(string? endpoint, string projectId)
        {
            var queryParams = new NameValueCollection
            {
                { QueryParam.Project, projectId }
            };

            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilder(Url.API, Path.Bucket, queryParams, false));
        }

        public static string RenameUrl(string? endpoint, string bucketId, string objectId)
            => Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, BucketObjectPath(bucketId, objectId), null, false));

        public static string RewriteUrl(string? endpoint, string sourceBucket, string sourceObject, string destBucket, string destObject)
        {
            var path = UrlPath.Create(Path.Bucket).Append(sourceBucket).Append(Path.Object).Append(Utility.UrlEncoding.UrlPathEncode(sourceObject))
                .Append("rewriteTo").Append(Path.Bucket).Append(destBucket).Append(Path.Object).Append(Utility.UrlEncoding.UrlPathEncode(destObject)).ToString();
            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, path, null, false));
        }

        public static string ListUrl(string? endpoint, string bucketId, string prefix)
            => ListUrl(endpoint, bucketId, prefix, null);

        public static string ListUrl(string? endpoint, string bucketId, string prefix, string? token)
        {
            var queryParams = new NameValueCollection {
                    { QueryParam.Prefix, prefix },
                    { QueryParam.Delimiter, "/" }
                };

            if (token != null)
            {
                queryParams.Set(QueryParam.PageToken, token);
            }

            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilder(Url.API, BucketObjectPath(bucketId), queryParams, false));
        }

        public static string PutUrl(string? endpoint, string bucketId)
        {
            var queryParams = new NameValueCollection
            {
                { QueryParam.UploadType, QueryValue.Resumable }
            };
            var path = UrlPath.Create(Path.Bucket).Append(bucketId).Append(Path.Object).ToString();
            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilder(Url.UPLOAD, path, queryParams, false));
        }

        public static string GetUrl(string? endpoint, string bucketId, string objectId)
        {
            var queryParams = new NameValueCollection
                {
                    { QueryParam.Alt
                            , QueryValue.Media }
                };
            var path = BucketObjectPath(bucketId, objectId);

            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, path, queryParams, false));
        }

        public static string MetadataUrl(string? endpoint, string bucketId, string objectId)
        {
            var path = BucketObjectPath(bucketId, objectId);
            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, path, null, false));
        }

        public static string BucketRetentionUrl(string? endpoint, string bucketId)
        {
            var queryParams = new NameValueCollection
            {
                { QueryParam.Fields, QueryValue.ObjectRetention }
            };
            var path = UrlPath.Create(Path.Bucket).Append(bucketId).ToString();
            return Url.AtEndpoint(endpoint, Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.API, path, queryParams, false));
        }

        private static class Url
        {
            /// <summary>The address of Google Cloud Storage, used when no other endpoint is given</summary>
            private const string DEFAULT_ENDPOINT = "https://www.googleapis.com";

            /// <summary>The address the requests for buckets and objects are sent to</summary>
            public const string API = DEFAULT_ENDPOINT + "/storage/v1";

            /// <summary>The address the uploads are sent to</summary>
            public const string UPLOAD = DEFAULT_ENDPOINT + "/upload/storage/v1";

            /// <summary>
            /// Moves an address of Google Cloud Storage to the endpoint.
            /// The address is built for Google and the endpoint put in its place afterwards, so the endpoint is kept as it was given.
            /// The url builder decodes the path of the address it starts from, which turns a "+" or an escaped character
            /// in the path of an endpoint into another character.
            /// </summary>
            /// <param name="endpoint">The address of the service without a trailing slash, or <c>null</c> for Google Cloud Storage</param>
            /// <param name="url">An address that starts with the address of Google Cloud Storage</param>
            /// <returns>The same path and query at the endpoint</returns>
            public static string AtEndpoint(string? endpoint, string url)
            {
                if (endpoint == null)
                    return url;

                if (!url.StartsWith(DEFAULT_ENDPOINT + "/", StringComparison.Ordinal))
                    throw new ArgumentException("The address is not one of Google Cloud Storage", nameof(url));

                return endpoint + url.Substring(DEFAULT_ENDPOINT.Length);
            }
        }

        private static class QueryParam
        {
            public const string Project = "project";
            public const string Prefix = "prefix";
            public const string Delimiter = "delimiter";
            public const string PageToken = "pageToken";
            public const string UploadType = "uploadType";
            public const string Alt = "alt";
            public const string Fields = "fields";
        }

        private static class QueryValue
        {
            public const string Resumable = "resumable";
            public const string Media = "media";
            public const string ObjectRetention = "objectRetention";
        }

        private static class Path
        {
            public const string Bucket = "b";
            public const string Object = "o";
        }

        private static string BucketObjectPath(string bucketId, string? objectId = null)
            => UrlPath.Create(Path.Bucket)
                .Append(bucketId)
                .Append(Path.Object)
                .Append(objectId == null ? null : Utility.UrlEncoding.UrlPathEncode(objectId)).ToString();
    }

    /// <summary>
    /// The urls of the Drive API v3 (#4710)
    /// </summary>
    public static class GoogleDrive
    {
        /// <summary>
        /// The fields read from a file. Version 3 only returns a few fields of a file unless they are asked for.
        /// </summary>
        public const string FileFields = "id,name,mimeType,size,createdTime,modifiedTime";

        /// <summary>
        /// The alias Drive accepts for the id of the root folder of the user's own drive
        /// </summary>
        public const string RootFolderAlias = "root";

        public static string[] Hosts()
            => [new System.Uri(Url.DRIVE).Host, new System.Uri(Url.UPLOAD).Host];

        public static string GetUrl(string fileId)
            => FileQueryUrl(fileId, new NameValueCollection{
                { QueryParam.Alt, QueryValue.Media },
                { QueryParam.SupportsAllDrives, QueryValue.True }
            });

        public static string DeleteUrl(string fileId)
            => FileQueryUrl(fileId, AllDrivesParam());

        /// <summary>
        /// The url that moves a file to the trash, with a PATCH that sets <c>trashed</c>, as version 3
        /// has no trash method. Unlike a delete, this only needs the content manager role on a shared drive.
        /// </summary>
        /// <param name="fileId">The id of the file to trash</param>
        public static string TrashUrl(string fileId)
            => FileQueryUrl(fileId, AllDrivesParam());

        /// <summary>
        /// The url that starts a resumable upload: a POST for a new file, a PATCH for an existing one
        /// </summary>
        /// <param name="fileId">The id of the file to replace, or null for a new file</param>
        public static string PutUrl(string? fileId)
        {
            var queryParams = new NameValueCollection {
                { QueryParam.UploadType, QueryValue.Resumable },
                { QueryParam.SupportsAllDrives, QueryValue.True },
                { QueryParam.Fields, FileFields }
            };

            return !string.IsNullOrWhiteSpace(fileId) ?
                FileUploadUrl(fileId, queryParams) :
                FileUploadUrl(queryParams);
        }

        public static string ListUrl(string fileQuery, string? driveId)
            => ListUrl(fileQuery, driveId, null);

        public static string ListUrl(string fileQuery, string? driveId, string? token)
        {
            var queryParams = new NameValueCollection
            {
                { QueryParam.File, fileQuery },
                { QueryParam.Fields, $"nextPageToken,files({FileFields})" },
                { QueryParam.PageSize, QueryValue.MaxPageSize },
                { QueryParam.SupportsAllDrives, QueryValue.True }
            };

            if (driveId != null)
            {
                queryParams.Add(QueryParam.IncludeItemsFromAllDrives, QueryValue.True);
                queryParams.Add(QueryParam.DriveId, driveId);
                queryParams.Add(QueryParam.Corpora, QueryValue.Drive);
            }

            if (token != null)
                queryParams.Set(QueryParam.PageToken, token);

            return FileQueryUrl(queryParams);
        }

        public static string CreateFolderUrl()
            => FileQueryUrl(AllDrivesParam());

        /// <summary>
        /// The url of the quota of the user's own drive; version 3 needs the fields named
        /// </summary>
        public static string AboutInfoUrl()
            => Utility.RelaxedUri.UriBuilder(Url.DRIVE, Path.About, new NameValueCollection {
                { QueryParam.Fields, "storageQuota(limit,usage)" }
            }, false);

        private static class Url
        {
            public const string DRIVE = "https://www.googleapis.com/drive/v3";
            public const string UPLOAD = "https://www.googleapis.com/upload/drive/v3";
        }

        private static class Path
        {
            public const string File = "files";
            public const string About = "about";
        }

        private static class QueryParam
        {
            public const string SupportsAllDrives = "supportsAllDrives";
            public const string IncludeItemsFromAllDrives = "includeItemsFromAllDrives";
            public const string DriveId = "driveId";
            public const string Corpora = "corpora";
            public const string File = "q";
            public const string Fields = "fields";
            public const string PageSize = "pageSize";
            public const string PageToken = "pageToken";
            public const string UploadType = "uploadType";
            public const string Alt = "alt";
        }

        private static class QueryValue
        {
            public const string True = "true";
            public const string Resumable = "resumable";
            public const string Media = "media";
            public const string Drive = "drive";
            public const string MaxPageSize = "1000";
        }

        private static string FileQueryUrl(NameValueCollection values)
            => Utility.RelaxedUri.UriBuilder(Url.DRIVE, Path.File, values, false);

        private static string FileQueryUrl(string fileId, NameValueCollection? values = null)
            => Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.DRIVE, UrlPath.Create(Path.File).Append(Utility.UrlEncoding.UrlPathEncode(fileId)).ToString(), values, false);

        private static string FileUploadUrl(string fileId, NameValueCollection? values)
            => Utility.RelaxedUri.UriBuilderWithEncodedPath(Url.UPLOAD, UrlPath.Create(Path.File).Append(Utility.UrlEncoding.UrlPathEncode(fileId)).ToString(), values, false);

        private static string FileUploadUrl(NameValueCollection values)
            => Utility.RelaxedUri.UriBuilder(Url.UPLOAD, Path.File, values, false);

        /// <summary>
        /// The parameter that a request on a file in a shared drive needs
        /// </summary>
        private static NameValueCollection AllDrivesParam()
            => new NameValueCollection { { QueryParam.SupportsAllDrives, QueryValue.True } };
    }
}