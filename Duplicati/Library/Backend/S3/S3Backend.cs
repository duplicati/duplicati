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

using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend
{
    public class S3 : IBackend, IStreamingBackend, IRenameEnabledBackend, IFolderEnabledBackend, IFolderDeleteEnabledBackend, ILockingBackend, IFileInfoEnabledBackend, IArchiveRestoreEnabledBackend
    {
        private const string AUTH_USERNAME_OPTION = "aws-access-key-id";
        private const string AUTH_PASSWORD_OPTION = "aws-secret-access-key";

        private const string STORAGECLASS_OPTION = "s3-storage-class";
        private const string SERVER_NAME = "s3-server-name";
        private const string LOCATION_OPTION = "s3-location-constraint";
        private const string SSL_OPTION = "use-ssl";
        private const string S3_CLIENT_OPTION = "s3-client";
        private const string S3_DISABLE_CHUNK_ENCODING_OPTION = "s3-disable-chunk-encoding";
        private const string S3_DISABLE_PAYLOAD_SIGNING_OPTION = "s3-disable-payload-signing";
        private const string S3_RECURSIVE_LIST = "s3-recursive-list";
        private const string S3_LOCK_MODE_OPTION = "s3-lock-mode";
        private const string S3_AUTHENTICATION_REGION_OPTION = "s3-authentication-region";
        private const string S3_ARCHIVE_RESTORE_DAYS_OPTION = "s3-archive-restore-days";
        private const string S3_ARCHIVE_RESTORE_TIER_OPTION = "s3-archive-restore-tier";
        private const int DEFAULT_ARCHIVE_RESTORE_DAYS = 7;
        private const string DEFAULT_ARCHIVE_RESTORE_TIER = "Standard";

        public static readonly Dictionary<string, string?> KNOWN_S3_PROVIDERS = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) {
            { "Amazon S3", "s3.amazonaws.com" },
            { "Impossible Cloud (US)", "us-west-1.storage.impossibleapi.net" },
            { "Scaleway (Amsterdam, The Netherlands)", "s3.nl-ams.scw.cloud" },
            { "Scaleway (Paris, France)", "s3.fr-par.scw.cloud" },
            { "Scaleway (Warsaw, Poland)", "s3.pl-waw.scw.cloud" },
            { "Hosteurope", "cs.hosteurope.de" },
            { "Dunkel", "dcs.dunkel.de" },
            { "DreamHost", "objects.dreamhost.com" },
            { "Poli Systems - 02 (CH)", "s3-02.polisystems.ch" },
            { "Poli Systems - 03 (CH)", "s3-03.polisystems.ch" },
            { "IBM COS (S3) Public US (legacy SoftLayer)", "s3-api.us-geo.objectstorage.softlayer.net" },
            { "IBM COS (S3) Public US (appdomain)", "s3.us.cloud-object-storage.appdomain.cloud" },
            { "Storadera", "eu-east-1.s3.storadera.com" },
            { "Blomp Cloud Storage", "storage.blomp.com" },
            { "Wasabi US East 1 (N. Virginia)", "s3.wasabisys.com" },
            { "Wasabi US East 2 (N. Virginia)", "s3.us-east-2.wasabisys.com" },
            { "Wasabi US Central 1 (Texas)", "s3.us-central-1.wasabisys.com" },
            { "Wasabi US West 1 (Oregon)", "s3.us-west-1.wasabisys.com" },
            { "Wasabi US West 2 (San Jose)", "s3.us-west-2.wasabisys.com" },
            { "Wasabi CA Central 1 (Toronto)", "s3.ca-central-1.wasabisys.com" },
            { "Wasabi EU Central 1 (Amsterdam)", "s3.eu-central-1.wasabisys.com" },
            { "Wasabi EU Central 2 (Frankfurt)", "s3.eu-central-2.wasabisys.com" },
            { "Wasabi EU West 1 (London)", "s3.eu-west-1.wasabisys.com" },
            { "Wasabi EU West 2 (Paris)", "s3.eu-west-2.wasabisys.com" },
            { "Wasabi EU West 3 (London)", "s3.eu-west-3.wasabisys.com" },
            { "Wasabi EU South 1 (Milan)", "s3.eu-south-1.wasabisys.com" },
            { "Wasabi AP Northeast 1 (Tokyo)", "s3.ap-northeast-1.wasabisys.com" },
            { "Wasabi AP Northeast 2 (Osaka)", "s3.ap-northeast-2.wasabisys.com" },
            { "Wasabi AP Southeast 1 (Singapore)", "s3.ap-southeast-1.wasabisys.com" },
            { "Wasabi AP Southeast 2 (Sydney)", "s3.ap-southeast-2.wasabisys.com" },
            { "Infomaniak Swiss Backup cluster 1", "s3.swiss-backup.infomaniak.com" },
            { "Infomaniak Swiss Backup cluster 2", "s3.swiss-backup02.infomaniak.com" },
            { "Infomaniak Swiss Backup cluster 3", "s3.swiss-backup03.infomaniak.com" },
            { "Infomaniak Swiss Backup cluster 4", "s3.swiss-backup04.infomaniak.com" },
            { "Infomaniak Public Cloud 1", "s3.pub1.infomaniak.cloud" },
            { "Infomaniak Public Cloud 2", "s3.pub2.infomaniak.cloud" },
            { "さくらのクラウド (Sakura Cloud)", "s3.isk01.sakurastorage.jp" },
            { "Seagate Lyve - US-East-1", "s3.us-east-1.lyvecloud.seagate.com" },
            { "Seagate Lyve - US-West-1", "s3.us-west-1.lyvecloud.seagate.com" },
            { "Seagate Lyve - AP-Southeast-1", "s3.ap-southeast-1.lyvecloud.seagate.com" },
            { "Seagate Lyve - EU-West-1", "s3.eu-west-1.lyvecloud.seagate.com" },
            { "Seagate Lyve - US-Central-2", "s3.us-central-2.lyvecloud.seagate.com" },
            { "Mega S4 - Amsterdam", "eu-central-1.s4.mega.io" },
            { "Mega S4 - Bettembourg", "eu-central-2.s4.mega.io" },
            { "Mega S4 - Montreal", "ca-central-1.s4.mega.io" },
            { "Mega S4 - Vancouver", "ca-west-1.s4.mega.io" },
            { "Mega S4 - Amsterdam (s3)", "s3.eu-amsterdam.megas4.com" },
            { "Mega S4 - Luxembourg (s3)", "s3.eu-luxembourg.megas4.com" },
            { "Mega S4 - Paris (s3)", "s3.eu-paris.megas4.com" },
            { "Mega S4 - Barcelona (s3)", "s3.eu-barcelona.megas4.com" },
            { "Mega S4 - Montreal (s3)", "s3.ca-montreal.megas4.com" },
            { "Mega S4 - Vancouver (s3)", "s3.ca-vancouver.megas4.com" },
            { "Mega S4 - Tokyo (s3)", "s3.ap-tokyo.megas4.com" },
            { "Rabata US East 1 (Washington)", "s3.us-east-1.rabata.io" },
            { "Rabata EU West 2 (Netherlands)", "s3.eu-west-2.rabata.io" },
            { "Internxt US Central 1 (Texas)", "s3.us-central-1.internxt.com" },
            { "Internxt EU Central 1 (Amsterdam)", "s3.eu-central-1.internxt.com" },
            { "Cloudflare R2", ".r2.cloudflarestorage.com" },
            { "Neon Object Storage", ".neon.tech" },
            { "Selectel S3 ru-1", "s3.ru-1.storage.selcloud.ru" },
            { "Selectel S3 ru-3", "s3.ru-3.storage.selcloud.ru" },
            { "Selectel S3 ru-7", "s3.ru-7.storage.selcloud.ru" },
            { "Selectel S3 gis-1", "s3.gis-1.storage.selcloud.ru" },
            { "Selectel S3 uz-2", "s3.uz-2.srvstorage.uz" },
            { "Selectel S3 kz-1", "s3.kz-1.srvstorage.kz" },
            { "RelAix Aachen-1 (Germany)", "s3-gw1.relaix.net" },
            { "RelAix Aachen-2 (Germany)", "s3-gw2.relaix.net" }
        };

        //Updated list: http://docs.amazonwebservices.com/general/latest/gr/rande.html#s3_region
        public static readonly Dictionary<string, string?> KNOWN_S3_LOCATIONS = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) {
            { "(default)", "" },
            { "US East (Ohio)", "us-east-2" },
            { "US East (N. Virginia)", "us-east-1" },
            { "US West (N. California)", "us-west-1" },
            { "US West (Oregon)", "us-west-2" },
            { "Africa (Cape Town)", "af-south-1" },
            { "Asia Pacific (Hong Kong)", "ap-east-1" },
            { "Asia Pacific (Hyderabad)", "ap-south-2" },
            { "Asia Pacific (Jakarta)", "ap-southeast-3" },
            { "Asia Pacific (Melbourne)", "ap-southeast-4" },
            { "Asia Pacific (Mumbai)", "ap-south-1" },
            { "Asia Pacific (Osaka)", "ap-northeast-3" },
            { "Asia Pacific (Seoul)", "ap-northeast-2" },
            { "Asia Pacific (Singapore)", "ap-southeast-1" },
            { "Asia Pacific (Sydney)", "ap-southeast-2" },
            { "Asia Pacific (Tokyo)", "ap-northeast-1" },
            { "Canada (Central)", "ca-central-1" },
            { "Canada West (Calgary)", "ca-west-1" },
            { "Europe (Frankfurt)", "eu-central-1" },
            { "Europe (Ireland)", "eu-west-1" },
            { "Europe (London)", "eu-west-2" },
            { "Europe (Milan)", "eu-south-1" },
            { "Europe (Paris)", "eu-west-3" },
            { "Europe (Spain)", "eu-south-2" },
            { "Europe (Stockholm)", "eu-north-1" },
            { "Europe (Zurich)", "eu-central-2" },
            { "Israel (Tel Aviv)", "il-central-1" },
            { "Middle East (Bahrain)", "me-south-1" },
            { "Middle East (UAE)", "me-central-1" },
            { "South America (São Paulo)", "sa-east-1" },
            { "AWS GovCloud (US-East)", "us-gov-east-1" },
            { "AWS GovCloud (US-West)", "us-gov-west-1" },

            // No longer listed on the AWS site
            { "China (Beijing)", "cn-north-1" },
            { "China (Ningxia)", "cn-northwest-1" },

            // For backwards compatibility, should no longer be used
            { "EU", "eu-west-1" }
        };

        public static readonly Dictionary<string, string?> DIGITALOCEAN_REGIONS = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            { "New York (nyc3)", "nyc3" },
            { "Amsterdam (ams3)", "ams3" },
            { "Singapore (sgp1)", "sgp1" },
            { "Frankfurt (fra1)", "fra1" },
            { "Sydney (syd1)", "syd1" }
        };

        public static readonly Dictionary<string, string?> HETZNER_REGIONS = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            { "Falkenstein (fsn1)", "fsn1" },
            { "Nuremberg (nbg1)", "nbg1" },
            { "Helsinki (hel1)", "hel1" },
            { "Ashburn, VA (ash)", "ash" }
        };

        public static readonly Dictionary<string, string?> DEFAULT_S3_LOCATION_BASED_HOSTS;

        public static readonly Dictionary<string, string?> KNOWN_S3_STORAGE_CLASSES;

        static S3()
        {
            var ns = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) {
                { "(default)", "" },
                { "Standard", "STANDARD" },
                { "Infrequent Access (IA)", "STANDARD_IA" },
                { "One Zone Infrequent Access (One Zone IA)", "ONEZONE_IA" },
                { "Glacier", "GLACIER" },
                { "Deep Archive", "DEEP_ARCHIVE" },
                { "Reduced Redundancy Storage (RRS)", "REDUCED_REDUNDANCY" },
            };

            try
            {
                foreach (var sc in ReadStorageClasses())
                    if (!ns.Select(x => x.Value).Contains(sc.Value, StringComparer.OrdinalIgnoreCase))
                        ns.Add(sc.Key, sc.Value);
            }
            catch
            {
            }

            KNOWN_S3_STORAGE_CLASSES = ns;

            DEFAULT_S3_LOCATION_BASED_HOSTS = KNOWN_S3_LOCATIONS
                .Where(x => !string.IsNullOrWhiteSpace(x.Value))
                .Select(x => new KeyValuePair<string, string?>(x.Value!, $"s3.{x.Value}.amazonaws.com"))
                .Append(new KeyValuePair<string, string?>("EU", "s3.eu-west-1.amazonaws.com"))
                .DistinctBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        }
        /// <summary>
        /// Fetch storage classes from the API through reflection so we are always updated
        /// </summary>
        /// <returns>The storage classes.</returns>
        private static IEnumerable<KeyValuePair<string, string>> ReadStorageClasses()
        {
            foreach (var f in typeof(Amazon.S3.S3StorageClass).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Public))
            {
                if (f.FieldType == typeof(Amazon.S3.S3StorageClass))
                {
                    var name = new Regex("([a-z])([A-Z])").Replace(f.Name, "$1 $2");
                    var prop = f.GetValue(null) as Amazon.S3.S3StorageClass;
                    if (prop != null && prop.Value != null)
                        yield return new KeyValuePair<string, string>(name, prop.Value);
                }
            }
        }

        private readonly string m_bucket;
        private readonly string m_prefix;
        private readonly bool m_recurseLists;

        /// <summary>
        /// The log tag for messages from this backend
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<S3>();

        /// <summary>
        /// Whether the warning about a folder path that starts with a separator was given
        /// </summary>
        private bool m_warnedOfLeadingSlash;

        /// <summary>
        /// The UTC point in time to read the destination at, or <c>null</c> to read the current state
        /// </summary>
        private readonly DateTime? m_pointInTime;
        /// <summary>
        /// The version id current at the point in time, by full key, filled while listing and resolving
        /// </summary>
        private readonly ConcurrentDictionary<string, string> m_versionIds = new();

        private const string DEFAULT_S3_HOST = "s3.amazonaws.com";
        private readonly IS3Client m_s3Client;

        /// <summary>
        /// The number of days a copy brought back from archive storage is kept
        /// </summary>
        private readonly int m_archiveRestoreDays = DEFAULT_ARCHIVE_RESTORE_DAYS;
        /// <summary>
        /// The retrieval tier asked for when bringing files back from archive storage
        /// </summary>
        private readonly string m_archiveRestoreTier = DEFAULT_ARCHIVE_RESTORE_TIER;

        public S3()
        {
            m_bucket = null!;
            m_prefix = null!;
            m_s3Client = null!;
        }

        /// <summary>
        /// Creates a backend over a given client, for tests
        /// </summary>
        /// <param name="url">The backend url</param>
        /// <param name="options">The backend options</param>
        /// <param name="client">The client to use</param>
        internal S3(string url, Dictionary<string, string?> options, IS3Client client)
        {
            var uri = new Utility.RelaxedUri(url);
            uri.RequireHost();

            m_bucket = uri.Host ?? "";
            m_prefix = NormalizePrefix(uri.Path);
            m_recurseLists = Utility.Utility.ParseBoolOption(options, S3_RECURSIVE_LIST);
            m_pointInTime = PointInTimeOptionsHelper.Parse(options);
            (m_archiveRestoreDays, m_archiveRestoreTier) = ParseArchiveRestoreOptions(options);
            m_s3Client = client;
        }

        public S3(string url, Dictionary<string, string?> options)
        {
            var uri = new Utility.RelaxedUri(url);
            uri.RequireHost();

            m_bucket = uri.Host ?? "";
            m_prefix = NormalizePrefix(uri.Path);
            var timeout = TimeoutOptionsHelper.Parse(options);

            var auth = AuthOptionsHelper.ParseWithAlias(options, uri.Username, uri.Password, AUTH_USERNAME_OPTION, AUTH_PASSWORD_OPTION);

            // A role assumed with a web identity token needs no access key
            var usesWebIdentity = !string.IsNullOrWhiteSpace(options.GetValueOrDefault(S3AwsClient.S3_WEB_IDENTITY_TOKEN_FILE_OPTION))
                && !string.IsNullOrWhiteSpace(options.GetValueOrDefault(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION));
            if (!usesWebIdentity)
            {
                if (!auth.HasUsername)
                    throw new UserInformationException(Strings.S3Backend.NoAMZUserIDError, "S3NoAmzUserID");
                if (!auth.HasPassword)
                    throw new UserInformationException(Strings.S3Backend.NoAMZKeyError, "S3NoAmzKey");
            }

            var useSSL = Utility.Utility.ParseBoolOption(options, SSL_OPTION);
            options.TryGetValue(LOCATION_OPTION, out var locationConstraint);
            options.TryGetValue(STORAGECLASS_OPTION, out var storageClass);
            options.TryGetValue(S3_AUTHENTICATION_REGION_OPTION, out var authenticationRegion);

            options.TryGetValue(SERVER_NAME, out var hostname);
            if (string.IsNullOrEmpty(hostname))
            {
                hostname = DEFAULT_S3_HOST;

                //Change in S3, now requires that you use location specific endpoint
                if (!string.IsNullOrEmpty(locationConstraint))
                {
                    if (DEFAULT_S3_LOCATION_BASED_HOSTS.TryGetValue(locationConstraint, out var s3hostmatch))
                        if (!string.IsNullOrEmpty(s3hostmatch))
                            hostname = s3hostmatch;
                }
            }

            m_recurseLists = Utility.Utility.ParseBoolOption(options, S3_RECURSIVE_LIST);
            m_pointInTime = PointInTimeOptionsHelper.Parse(options);
            (m_archiveRestoreDays, m_archiveRestoreTier) = ParseArchiveRestoreOptions(options);

            // Check if hostname is actually an URL
            if (System.Uri.IsWellFormedUriString(hostname, UriKind.Absolute))
            {
                var uriToTest = hostname.Contains("://") ? hostname : "http://" + hostname;
                var hosturi = new System.Uri(uriToTest);
                if (hosturi.PathAndQuery.Length > 1)
                    throw new UserInformationException(Strings.S3Backend.NoPathAllowedInEndpointError, "S3NoPathInEndpoint");

                hostname = hosturi.Authority;
                if (!options.ContainsKey(SSL_OPTION))
                    useSSL = hosturi.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            }

            // Validate that hostname doesn't contain a path
            hostname = hostname.Trim('/').Trim('\\');
            if (hostname.Contains('/') || hostname.Contains('\\'))
                throw new UserInformationException(Strings.S3Backend.NoPathAllowedInEndpointError, "S3NoPathInEndpoint");

            // Auto-disable DNS lookup for non-AWS configurations
            if (!options.ContainsKey("s3-ext-forcepathstyle") && !IsAwsHost(hostname))
                options["s3-ext-forcepathstyle"] = "true";

            // Many S3-compatible providers reject chunked (streaming) uploads, such as
            // Wasabi, Cloudflare R2, Alibaba OSS and Oracle OCI. The upload hash is computed
            // before the upload anyway, so a plain signed upload costs nothing extra.
            if (!options.ContainsKey(S3_DISABLE_CHUNK_ENCODING_OPTION) && !IsAwsHost(hostname))
                options[S3_DISABLE_CHUNK_ENCODING_OPTION] = "true";


            var s3ClientOptionValue = options.GetValueOrDefault(S3_CLIENT_OPTION);

            (var awsID, var awsKey) = usesWebIdentity ? (auth.Username, auth.Password) : auth.GetCredentials();
            var lockMode = options.GetValueOrDefault(S3_LOCK_MODE_OPTION, "governance") ?? "governance";

            if (string.Equals(s3ClientOptionValue, "minio", StringComparison.OrdinalIgnoreCase))
            {
                // The Minio client was removed, so a saved --s3-client=minio uses the AWS client.
                // The Minio client listed with the v2 API unless told otherwise, so keep that.
                Logging.Log.WriteWarningMessage(LOGTAG, "S3MinioClientRemoved", null, Strings.S3Backend.MinioClientRemovedWarning(S3_CLIENT_OPTION));
                if (!options.ContainsKey(S3AwsClient.S3_LIST_API_VERSION_OPTION) && !options.ContainsKey(S3AwsClient.S3_LEGACY_LIST_API_VERSION_OPTION))
                    options[S3AwsClient.S3_LIST_API_VERSION_OPTION] = "v2";
            }
            else if (!string.IsNullOrWhiteSpace(s3ClientOptionValue) && !string.Equals(s3ClientOptionValue, "aws", StringComparison.OrdinalIgnoreCase))
            {
                throw new UserInformationException(Strings.S3Backend.UnknownS3ClientError(s3ClientOptionValue), "UnknownS3Client");
            }

            var disableChunkEncoding = Utility.Utility.ParseBoolOption(options, S3_DISABLE_CHUNK_ENCODING_OPTION);
            var disablePayloadSigning = Utility.Utility.ParseBoolOption(options, S3_DISABLE_PAYLOAD_SIGNING_OPTION);
            m_s3Client = new S3AwsClient(awsID, awsKey, locationConstraint, hostname, storageClass, useSSL, disableChunkEncoding, disablePayloadSigning, timeout, options, lockMode, authenticationRegion);
        }

        /// <summary>
        /// Checks whether a server name is an Amazon S3 endpoint, with or without a port
        /// </summary>
        /// <param name="hostname">The server name, without scheme or path</param>
        /// <returns>True for Amazon S3, including the China regions</returns>
        internal static bool IsAwsHost(string hostname)
        {
            var host = hostname.Split(':')[0].TrimEnd('.');
            return host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".amazonaws.com.cn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Trims the prefix and makes it end in a separator, unless it is empty
        /// </summary>
        /// <param name="prefix">The prefix from the url</param>
        /// <returns>The normalized prefix</returns>
        private static string NormalizePrefix(string prefix)
        {
            prefix = prefix.Trim();
            return prefix.Length == 0 ? prefix : Util.AppendDirSeparator(prefix, "/");
        }

        public static bool IsValidHostname(string bucketname)
        {
            return !string.IsNullOrEmpty(bucketname) && Amazon.S3.Util.AmazonS3Util.ValidateV2Bucket(bucketname);
        }

        #region IBackend Members

        /// <inheritdoc/>
        public string DisplayName => Strings.S3Backend.DisplayName;

        /// <inheritdoc/>
        public string ProtocolKey => "s3";

        /// <inheritdoc/>
        // Object keys are compared byte for byte
        public bool HasCaseSensitivePaths => true;

        /// <inheritdoc/>
        public bool SupportsStreaming => true;

        /// <inheritdoc/>
        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancelToken)
        {
            WarnOfLeadingSlash();
            return m_pointInTime.HasValue
                ? ListAtPointInTimeAsync(m_prefix, cancelToken)
                : Connection.ListBucketAsync(m_bucket, m_prefix, m_recurseLists, cancelToken);
        }

        /// <summary>
        /// Warns, once for this backend, that a folder path starting with a separator gives object names that start with one,
        /// which many S3 compatible servers refuse or store without it, so the uploads fail or the files are not listed
        /// </summary>
        private void WarnOfLeadingSlash()
        {
            if (m_warnedOfLeadingSlash || !m_prefix.StartsWith('/'))
                return;

            m_warnedOfLeadingSlash = true;
            Logging.Log.WriteWarningMessage(LOGTAG, "LeadingSlashInFolder", null, Strings.S3Backend.LeadingSlashInFolderWarning(m_prefix));
        }

        /// <summary>
        /// Lists the objects under a prefix as they were at the point in time, remembering the version of each
        /// </summary>
        /// <param name="prefix">The full prefix to list, ending in a separator unless empty</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The objects that existed at the point in time</returns>
        private async IAsyncEnumerable<IFileEntry> ListAtPointInTimeAsync(string prefix, [EnumeratorCancellation] CancellationToken cancelToken)
        {
            await foreach (var (entry, versionId) in Connection.ListBucketVersionsAtAsync(m_bucket, prefix, m_recurseLists, m_pointInTime!.Value, cancelToken).ConfigureAwait(false))
            {
                if (!entry.IsFolder)
                    m_versionIds[prefix + entry.Name] = versionId;
                yield return entry;
            }
        }

        /// <summary>
        /// Finds the version of a key that was current at the point in time
        /// </summary>
        /// <param name="key">The full key</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The entry and version id, or <c>null</c> if the key did not exist at the point in time</returns>
        private async Task<(IFileEntry Entry, string VersionId)?> FindVersionAtPointInTimeAsync(string key, CancellationToken cancelToken)
        {
            // The key is the prefix, so the match has an empty relative name; the listing is recursive so no delimiter cuts it off
            await foreach (var (entry, versionId) in Connection.ListBucketVersionsAtAsync(m_bucket, key, true, m_pointInTime!.Value, cancelToken).ConfigureAwait(false))
            {
                if (entry.Name.Length != 0 || entry.IsFolder)
                    continue;

                m_versionIds[key] = versionId;
                return (new FileEntry(key, entry.Size, entry.LastModification, entry.LastModification) { IsArchived = entry.IsArchived }, versionId);
            }

            return null;
        }

        /// <summary>
        /// Resolves the version of a key that was current at the point in time
        /// </summary>
        /// <param name="key">The full key</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>The version id</returns>
        /// <exception cref="FileMissingException">The key did not exist at the point in time</exception>
        private async Task<string> ResolveVersionIdAsync(string key, CancellationToken cancelToken)
        {
            if (m_versionIds.TryGetValue(key, out var cached))
                return cached;

            var found = await FindVersionAtPointInTimeAsync(key, cancelToken).ConfigureAwait(false);
            if (found == null)
                throw new FileMissingException(string.Format("File {0} not found at {1:u}", key, m_pointInTime!.Value));

            return found.Value.VersionId;
        }

        /// <summary>
        /// Throws if the destination is read-only because a point in time is set
        /// </summary>
        private void EnsureWritable()
        {
            if (m_pointInTime.HasValue)
                throw PointInTimeOptionsHelper.CreateReadOnlyException();
        }

        /// <inheritdoc/>
        public async Task PutAsync(string remotename, string localname, CancellationToken cancelToken)
        {
            EnsureWritable();
            using (FileStream fs = File.Open(localname, FileMode.Open, FileAccess.Read, FileShare.Read))
                await PutAsync(remotename, fs, cancelToken);
        }

        /// <inheritdoc/>
        public async Task PutAsync(string remotename, Stream input, CancellationToken cancelToken)
        {
            EnsureWritable();
            await Connection.AddFileStreamAsync(m_bucket, GetFullKey(remotename), input, cancelToken);
        }

        /// <summary>
        /// Puts a file with the provided hashes and content length, if supported by the client. This allows for optimized uploads where the hashes are already known and for put'ing files with non-seekable streams. If the client does not support this method, it will fall back to a normal PutAsync without the hashes and length.
        /// </summary>
        /// <param name="remotename">The remote filename, relative to the URL.</param>
        /// <param name="input">The stream to read from.</param>
        /// <param name="md5">The precomputed MD5 hash of the file.</param>
        /// <param name="sha256">The precomputed SHA256 hash of the file.</param>
        /// <param name="length">The length of the file.</param>
        /// <param name="cancelToken">Token to cancel the operation.</param>
        /// <returns></returns>
        public async Task PutWithHashAsync(string remotename, Stream input, string md5, string sha256, long length, CancellationToken cancelToken)
        {
            EnsureWritable();
            if (Connection is S3AwsClient awsClient)
                await awsClient.AddFileStreamAsync(m_bucket, GetFullKey(remotename), input, md5, sha256, length, cancelToken).ConfigureAwait(false);
            else
                await PutAsync(remotename, input, cancelToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task GetAsync(string remotename, string localname, CancellationToken cancelToken)
        {
            using (var fs = File.Open(localname, FileMode.Create, FileAccess.Write, FileShare.None))
                await GetAsync(remotename, fs, cancelToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task GetAsync(string remotename, Stream output, CancellationToken cancelToken)
        {
            var key = GetFullKey(remotename);
            if (m_pointInTime.HasValue)
            {
                var versionId = await ResolveVersionIdAsync(key, cancelToken).ConfigureAwait(false);
                await Connection.GetFileStreamAsync(m_bucket, key, versionId, output, cancelToken).ConfigureAwait(false);
            }
            else
            {
                await Connection.GetFileStreamAsync(m_bucket, key, output, cancelToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public Task DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            EnsureWritable();
            return Connection.DeleteObjectAsync(m_bucket, GetFullKey(remotename), cancelToken);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Reads the object metadata with a HEAD request instead of listing the prefix.
        /// The lookup verifies uploads, so it reads the current version of the object,
        /// also when a point in time is set.
        /// </remarks>
        public Task<IFileEntry?> GetFileInfoAsync(string remotename, CancellationToken cancelToken)
            => Connection.GetFileEntryAsync(m_bucket, GetFullKey(remotename), cancelToken);

        /// <inheritdoc/>
        /// <remarks>
        /// Reports the lock on the current version of the object, also when a point in time is set,
        /// as the lock state is what protects the older versions.
        /// </remarks>
        public Task<DateTime?> GetObjectLockUntilAsync(string remotename, CancellationToken cancelToken)
            => Connection.GetObjectLockUntilAsync(m_bucket, GetFullKey(remotename), cancelToken);

        /// <inheritdoc/>
        public Task SetObjectLockUntilAsync(string remotename, DateTime lockUntilUtc, CancellationToken cancelToken)
        {
            EnsureWritable();
            return Connection.SetObjectLockUntilAsync(m_bucket, GetFullKey(remotename), lockUntilUtc, cancelToken);
        }

        /// <summary>
        /// Reads the options for bringing files back from archive storage
        /// </summary>
        /// <param name="options">The backend options</param>
        /// <returns>The number of days to keep the copy, and the retrieval tier</returns>
        private static (int Days, string Tier) ParseArchiveRestoreOptions(Dictionary<string, string?> options)
        {
            var days = Utility.Utility.ParseIntOption(options, S3_ARCHIVE_RESTORE_DAYS_OPTION, DEFAULT_ARCHIVE_RESTORE_DAYS);
            if (days < 1)
                throw new UserInformationException(string.Format("The option --{0} must be at least 1", S3_ARCHIVE_RESTORE_DAYS_OPTION), "S3ArchiveRestoreDaysInvalid");

            var tier = options.GetValueOrDefault(S3_ARCHIVE_RESTORE_TIER_OPTION);
            return (days, string.IsNullOrWhiteSpace(tier) ? DEFAULT_ARCHIVE_RESTORE_TIER : tier.Trim());
        }

        /// <inheritdoc/>
        public Task<ArchiveRestoreState> GetArchiveRestoreStateAsync(string remotename, CancellationToken cancellationToken)
            => Connection.GetArchiveRestoreStateAsync(m_bucket, GetFullKey(remotename), cancellationToken);

        /// <inheritdoc/>
        public Task RequestArchiveRestoreAsync(string remotename, CancellationToken cancellationToken)
            => Connection.RequestArchiveRestoreAsync(m_bucket, GetFullKey(remotename), m_archiveRestoreDays, m_archiveRestoreTier, cancellationToken);

        /// <inheritdoc/>
        public IList<ICommandLineArgument> SupportedCommands
        {
            get
            {
                var hostnames = new StringBuilder();
                var locations = new StringBuilder();
                foreach (var s in KNOWN_S3_PROVIDERS)
                    hostnames.AppendLine(string.Format("{0}: {1}", s.Key, s.Value));

                foreach (var s in KNOWN_S3_LOCATIONS)
                    locations.AppendLine(string.Format("{0}: {1}", s.Key, s.Value));

                var exts = S3AwsClient.GetAwsExtendedOptions();

                return [
                    new CommandLineArgument(AUTH_USERNAME_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.AMZUserIDDescriptionShort, Strings.S3Backend.AMZUserIDDescriptionLong, null, [AuthOptionsHelper.AuthUsernameOption], null),
                    new CommandLineArgument(AUTH_PASSWORD_OPTION, CommandLineArgument.ArgumentType.Password, Strings.S3Backend.AMZKeyDescriptionShort, Strings.S3Backend.AMZKeyDescriptionLong,null, [AuthOptionsHelper.AuthPasswordOption], null ),
                    new CommandLineArgument(STORAGECLASS_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.S3StorageclassDescriptionShort, Strings.S3Backend.S3StorageclassDescriptionLong, "", null, KNOWN_S3_STORAGE_CLASSES.Select(x => x.Value).WhereNotNullOrWhiteSpace().ToArray()),
                    new CommandLineArgument(SERVER_NAME, CommandLineArgument.ArgumentType.String, Strings.S3Backend.S3ServerNameDescriptionShort, Strings.S3Backend.S3ServerNameDescriptionLong(hostnames.ToString()), DEFAULT_S3_HOST),
                    new CommandLineArgument(LOCATION_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.S3LocationDescriptionShort, Strings.S3Backend.S3LocationDescriptionLong(locations.ToString())),
                    new CommandLineArgument(SSL_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.S3Backend.DescriptionUseSSLShort, Strings.S3Backend.DescriptionUseSSLLong),
                    new CommandLineArgument(S3_CLIENT_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.S3ClientDescriptionShort, Strings.S3Backend.S3ClientDescriptionLong, "aws", null, new string[] { "aws", "minio" }),
                    new CommandLineArgument(S3_DISABLE_CHUNK_ENCODING_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.S3Backend.DescriptionDisableChunkEncodingShort, Strings.S3Backend.DescriptionDisableChunkEncodingLong, "false"),
                    new CommandLineArgument(S3_DISABLE_PAYLOAD_SIGNING_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.S3Backend.DescriptionDisablePayloadSigningShort, Strings.S3Backend.DescriptionDisablePayloadSigningLong, "false"),
                    new CommandLineArgument(S3AwsClient.S3_ARCHIVE_CLASSES_OPTION, CommandLineArgument.ArgumentType.Flags, Strings.S3Backend.S3ArchiveClassesDescriptionShort, Strings.S3Backend.S3ArchiveClassesDescriptionLong, string.Join(",", S3AwsClient.DEFAULT_ARCHIVE_CLASSES.Select(x => x.Value)), null, KNOWN_S3_STORAGE_CLASSES.Select(x => x.Value).WhereNotNullOrWhiteSpace().ToArray()),
                    new CommandLineArgument(S3_ARCHIVE_RESTORE_DAYS_OPTION, CommandLineArgument.ArgumentType.Integer, Strings.S3Backend.S3ArchiveRestoreDaysShort, Strings.S3Backend.S3ArchiveRestoreDaysLong, DEFAULT_ARCHIVE_RESTORE_DAYS.ToString()),
                    new CommandLineArgument(S3_ARCHIVE_RESTORE_TIER_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.S3ArchiveRestoreTierShort, Strings.S3Backend.S3ArchiveRestoreTierLong, DEFAULT_ARCHIVE_RESTORE_TIER, null, ["Standard", "Bulk", "Expedited"]),
                    new CommandLineArgument(S3AwsClient.S3_LIST_API_VERSION_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.DescriptionListApiVersionShort, Strings.S3Backend.DescriptionListApiVersionLong, "v1", null, ["v1", "v2"]),
                    new CommandLineArgument(S3AwsClient.S3_LEGACY_LIST_API_VERSION_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.DescriptionListApiVersionShort, Strings.S3Backend.DescriptionListApiVersionLong, "v1", null, ["v1", "v2"], Strings.S3Backend.ListApiVersionDeprecated(S3AwsClient.S3_LEGACY_LIST_API_VERSION_OPTION, S3AwsClient.S3_LIST_API_VERSION_OPTION)),
                    new CommandLineArgument(S3_RECURSIVE_LIST, CommandLineArgument.ArgumentType.Boolean, Strings.S3Backend.DescriptionRecursiveListShort, Strings.S3Backend.DescriptionRecursiveListLong, "false"),
                    new CommandLineArgument(S3_LOCK_MODE_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.DescriptionLockModeShort, Strings.S3Backend.DescriptionLockModeLong, nameof(Amazon.S3.ObjectLockRetentionMode.Governance), null, typeof(Amazon.S3.ObjectLockRetentionMode).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public).Select(x => x.Name).ToArray()),
                    .. PointInTimeOptionsHelper.GetOptions(),
                    new CommandLineArgument(S3_AUTHENTICATION_REGION_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.S3AuthenticationRegionDescriptionShort, Strings.S3Backend.S3AuthenticationRegionDescriptionLong),
                    new CommandLineArgument(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.AssumeRoleArnDescriptionShort, Strings.S3Backend.AssumeRoleArnDescriptionLong(S3_CLIENT_OPTION)),
                    new CommandLineArgument(S3AwsClient.S3_ASSUME_ROLE_SESSION_NAME_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.AssumeRoleSessionNameDescriptionShort, Strings.S3Backend.AssumeRoleSessionNameDescriptionLong(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION), S3AssumeRoleCredentials.DEFAULT_SESSION_NAME),
                    new CommandLineArgument(S3AwsClient.S3_ASSUME_ROLE_EXTERNAL_ID_OPTION, CommandLineArgument.ArgumentType.Password, Strings.S3Backend.AssumeRoleExternalIdDescriptionShort, Strings.S3Backend.AssumeRoleExternalIdDescriptionLong(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION)),
                    new CommandLineArgument(S3AwsClient.S3_STS_ENDPOINT_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.StsEndpointDescriptionShort, Strings.S3Backend.StsEndpointDescriptionLong(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION)),
                    new CommandLineArgument(S3AwsClient.S3_WEB_IDENTITY_TOKEN_FILE_OPTION, CommandLineArgument.ArgumentType.Path, Strings.S3Backend.WebIdentityTokenFileDescriptionShort, Strings.S3Backend.WebIdentityTokenFileDescriptionLong(S3AwsClient.S3_ASSUME_ROLE_ARN_OPTION, S3AwsClient.S3_STS_ENDPOINT_OPTION)),
                    new CommandLineArgument(S3AwsClient.S3_SERVER_SIDE_ENCRYPTION_OPTION, CommandLineArgument.ArgumentType.Enumeration, Strings.S3Backend.S3ServerSideEncryptionDescriptionShort, Strings.S3Backend.S3ServerSideEncryptionDescriptionLong(S3AwsClient.S3_SERVER_SIDE_ENCRYPTION_KMS_KEY_ID_OPTION), "none", null, ["none", S3AwsClient.SSE_S3, S3AwsClient.SSE_KMS]),
                    new CommandLineArgument(S3AwsClient.S3_SERVER_SIDE_ENCRYPTION_KMS_KEY_ID_OPTION, CommandLineArgument.ArgumentType.String, Strings.S3Backend.S3ServerSideEncryptionKmsKeyIdDescriptionShort, Strings.S3Backend.S3ServerSideEncryptionKmsKeyIdDescriptionLong(S3AwsClient.S3_SERVER_SIDE_ENCRYPTION_OPTION)),
                    .. TimeoutOptionsHelper.GetOptions(),
                    .. exts
                ];
            }
        }

        public string Description => Strings.S3Backend.Description_v2;

        /// <inheritdoc/>
        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => this.TestBackendAsync(alsoWrite, cancelToken);

        /// <inheritdoc/>
        public async Task CreateFolderAsync(CancellationToken cancelToken)
        {
            EnsureWritable();

            try
            {
                await Connection.AddBucketAsync(m_bucket, cancelToken)
                    .ConfigureAwait(false);
            }
            catch (Amazon.S3.AmazonS3Exception ex)
                when (ex.ErrorCode == "BucketAlreadyOwnedByYou")
            {
                // The bucket already exists. S3 folders are represented
                // by object-key prefixes, so no folder creation is needed.
            }
        }

        #endregion

        #region IRenameEnabledBackend Members

        /// <inheritdoc/>
        public Task RenameAsync(string source, string target, CancellationToken cancelToken)
        {
            EnsureWritable();
            return Connection.RenameFileAsync(m_bucket, GetFullKey(source), GetFullKey(target), cancelToken);
        }

        #endregion

        #region IFolderDeleteEnabledBackend Members

        /// <inheritdoc/>
        public Task DeleteFolderRecursiveAsync(string path, CancellationToken cancellationToken)
        {
            BackendExtensions.ValidateFolderDeletePath(path);
            EnsureWritable();
            return Connection.DeleteFolderAsync(m_bucket, GetFullKey(path), cancellationToken);
        }

        #endregion

        #region IDisposable Members

        /// <inheritdoc/>
        public void Dispose()
        {
            m_s3Client?.Dispose();
        }

        #endregion

        private IS3Client Connection => m_s3Client;

        /// <inheritdoc/>
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
        {
            var host = m_s3Client.GetDnsHost();
            return Task.FromResult<string[]>(
                string.IsNullOrWhiteSpace(host)
                ? []
                : [host]
            );
        }

        private string GetFullKey(string? name)
            //AWS SDK encodes the filenames correctly
            => $"{m_prefix}{name}";

        /// <inheritdoc/>
        public IAsyncEnumerable<IFileEntry> ListAsync(string? path, CancellationToken cancellationToken)
        {
            var filterPath = GetFullKey(path);
            if (!string.IsNullOrWhiteSpace(filterPath))
                filterPath = Util.AppendDirSeparator(filterPath, "/");

            return m_pointInTime.HasValue
                ? ListAtPointInTimeAsync(filterPath, cancellationToken)
                : m_s3Client.ListBucketAsync(m_bucket, filterPath, m_recurseLists, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<IFileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new FileEntry(string.Empty) { IsFolder = true };

            if (m_pointInTime.HasValue)
            {
                var key = GetFullKey(path);
                if (await FindVersionAtPointInTimeAsync(key, cancellationToken).ConfigureAwait(false) is { } version)
                    return version.Entry;

                // A folder is only a prefix of other keys, so it is found by what was below it
                await foreach (var _ in Connection.ListBucketVersionsAtAsync(m_bucket, Util.AppendDirSeparator(key, "/"), true, m_pointInTime.Value, cancellationToken).ConfigureAwait(false))
                    return new FileEntry(key) { IsFolder = true };

                return null;
            }

            return await m_s3Client.GetFileEntryAsync(m_bucket, GetFullKey(path), cancellationToken).ConfigureAwait(false);
        }
    }
}
