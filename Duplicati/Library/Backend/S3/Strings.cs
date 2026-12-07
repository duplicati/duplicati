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
using Duplicati.Library.Localization.Short;
namespace Duplicati.Library.Backend.Strings
{
    internal static class S3Backend
    {
        public static string Description_v2 { get { return LC.L(@"This backend can read and write data to an S3 compatible server. Allowed format is ""s3://bucketname/prefix""."); } }
        public static string DisplayName { get { return LC.L(@"S3 compatible"); } }
        public static string AMZKeyDescriptionLong { get { return LC.L(@"Secret Access Key can be obtained after logging into your account. This can also be supplied through the option --{0}.", "auth-password"); } }
        public static string AMZKeyDescriptionShort { get { return LC.L(@"Secret Access Key"); } }
        public static string AMZUserIDDescriptionLong { get { return LC.L(@"Access Key ID can be obtained after logging into your account. This can also be supplied through the option --{0}.", "auth-username"); } }
        public static string AMZUserIDDescriptionShort { get { return LC.L(@"Access Key ID"); } }
        public static string AuthPasswordDescriptionLong { get { return LC.L(@"The password used to connect to the server. This may also be supplied as the environment variable ""AUTH_PASSWORD""."); } }
        public static string AuthPasswordDescriptionShort { get { return LC.L(@"Supply the password used to connect to the server"); } }
        public static string AuthUsernameDescriptionLong { get { return LC.L(@"The username used to connect to the server. This may also be supplied as the environment variable ""AUTH_USERNAME""."); } }
        public static string AuthUsernameDescriptionShort { get { return LC.L(@"Supply the username used to connect to the server"); } }
        public static string NoAMZKeyError { get { return LC.L(@"No S3 secret key given"); } }
        public static string LeadingSlashInFolderWarning(string prefix) { return LC.L(@"The folder path ""{0}"" starts with ""/"", so the names of the uploaded files start with ""/"" too. Many S3 compatible servers, such as MinIO, do not accept such names: uploads can fail with a signature error, or uploaded files can be missing from the file list. Remove the leading ""/"" from the folder path, unless the server is known to keep such names.", prefix); }
        public static string NoAMZUserIDError { get { return LC.L(@"No S3 userID given"); } }
        public static string S3LocationDescriptionLong(string regions) { return LC.L(@"This option is only used when creating new buckets. Use this option to change what region the data is stored in. Amazon charges slightly more for non-US buckets. Known bucket locations:
{0}", regions); }
        public static string S3LocationDescriptionShort { get { return LC.L(@"Specify S3 location constraints"); } }
        public static string S3ServerNameDescriptionLong(string providers) { return LC.L(@"Companies other than Amazon are now supporting the S3 API, meaning that this backend can read and write data to those providers as well. Use this option to set the hostname. Currently known providers are:
{0}", providers); }
        public static string S3ServerNameDescriptionShort { get { return LC.L(@"Specify an alternate S3 server name"); } }
        public static string S3ClientDescriptionLong { get { return LC.L(@"The AWS SDK is used to communicate with S3 services. The value minio is still accepted, and uses the AWS SDK as well."); } }
        public static string MinioClientRemovedWarning(string clientoption) { return LC.L(@"The Minio client was removed, so --{0}=minio uses the AWS client. Remove the option to stop this warning.", clientoption); }
        public static string S3ClientDescriptionShort { get { return LC.L(@"Specify the S3 client library to use"); } }
        public static string DescriptionUseSSLLong { get { return LC.L(@"Use this option to communicate using Secure Socket Layer (SSL) over http (https). Note that bucket names containing a period has problems with SSL connections."); } }
        public static string DescriptionUseSSLShort { get { return LC.L(@"Instruct {AppName} to use an SSL (https) connection"); } }
        public static string DescriptionDisableChunkEncodingLong { get { return LC.L(@"This disables chunk encoding for the aws client, which is not supported by all S3 providers. It is disabled by default for servers other than Amazon S3; set it to false to use chunk encoding with such a server."); } }
        public static string DescriptionDisableChunkEncodingShort { get { return LC.L(@"Disable chunk encoding (aws client only)"); } }
        public static string DescriptionDisablePayloadSigningLong { get { return LC.L(@"This disables payload signing for the aws client, which is not supported by all S3 providers."); } }
        public static string DescriptionDisablePayloadSigningShort { get { return LC.L(@"Disable payload signing (aws client only)"); } }
        public static string S3StorageclassDescriptionLong { get { return LC.L(@"Use this option to specify a storage class. If this option is not used, the server will choose a default storage class."); } }
        public static string S3StorageclassDescriptionShort { get { return LC.L(@"Specify storage class"); } }
        public static string S3ArchiveClassesDescriptionShort { get { return LC.L(@"Specify archive storage class"); } }
        public static string S3ArchiveClassesDescriptionLong { get { return LC.L(@"Use this option to specify what storage classes are considered archive storage classes. With this option it is possible to allow lifecycle policies to move data to cheaper storage classes and prevent {AppName} from accessing archived data. This option is only supported for the AWS client."); } }
        public static string ArchiveRestoreNotSupported { get { return LC.L(@"Bringing files back from archive storage is not supported by this S3 client. Bring the files back with the tools of the storage provider."); } }
        public static string S3ArchiveRestoreDaysShort { get { return LC.L(@"Days to keep files brought back from archive storage"); } }
        public static string S3ArchiveRestoreDaysLong { get { return LC.L(@"When the unfreeze command asks for files to be brought back from archive storage, such as S3 Glacier Flexible Retrieval or Deep Archive, a temporary copy is made that can be read for this number of days. The restore has to run within that time."); } }
        public static string S3ArchiveRestoreTierShort { get { return LC.L(@"Retrieval tier for files in archive storage"); } }
        public static string S3ArchiveRestoreTierLong { get { return LC.L(@"The retrieval tier the unfreeze command asks for when it brings files back from archive storage. Expedited is the fastest and most expensive, Bulk the slowest and cheapest. Deep Archive does not support Expedited."); } }
        public static string DescriptionListApiVersionShort { get { return LC.L(@"Specify the S3 list API version to use"); } }
        public static string DescriptionListApiVersionLong { get { return LC.L(@"Use this option to specify the S3 list API version to use. This can be used to work around issues with some S3 providers."); } }
        public static string ListApiVersionDeprecated(string legacyOption, string option) { return LC.L(@"The option {0} is deprecated, use {1} instead.", legacyOption, option); }
        public static string DescriptionRecursiveListShort { get { return LC.L(@"Use this option to list all files in the bucket"); } }
        public static string DescriptionRecursiveListLong { get { return LC.L(@"To reduce the number of objects listed, the default is to only list the first level of objects. Use this option to list all objects in the bucket."); } }
        public static string DescriptionLockModeShort { get { return LC.L(@"Specify the S3 object lock mode"); } }
        public static string DescriptionLockModeLong { get { return LC.L(@"Use this option to specify the S3 object lock mode. Governance mode allows users with special permissions to bypass the lock, while Compliance mode enforces strict immutability."); } }
        public static string S3AuthenticationRegionDescriptionShort { get { return LC.L(@"Specify the authentication region"); } }
        public static string S3AuthenticationRegionDescriptionLong { get { return LC.L(@"Use this option to specify the region used when signing requests. Authentication will use this value or fall back to the location constraint region if not supplied."); } }
        public static string S3ServerSideEncryptionDescriptionShort { get { return LC.L(@"Request server-side encryption"); } }
        public static string S3ServerSideEncryptionDescriptionLong(string kmsKeyOption) { return LC.L(@"Use this option to ask the server to encrypt the files it stores, by sending the x-amz-server-side-encryption header with each upload. Use AES256 for keys managed by the server, or aws:kms for keys managed by the key management service, optionally with the key given by --{0}. If this option is not used, the server applies the default encryption of the bucket, if any. This is in addition to the encryption {AppName} does itself.", kmsKeyOption); }
        public static string S3ServerSideEncryptionKmsKeyIdDescriptionShort { get { return LC.L(@"Key for server-side encryption"); } }
        public static string S3ServerSideEncryptionKmsKeyIdDescriptionLong(string encryptionOption) { return LC.L(@"Use this option to choose the key management service key that encrypts the files, by its id, alias or ARN. It requires --{0}=aws:kms. If this option is not used, the default key of the account is used.", encryptionOption); }
        public static string UnknownServerSideEncryptionError(string value, string encryptionOption) { return LC.L(@"The server-side encryption ""{0}"" given by --{1} is not supported, use AES256 or aws:kms.", value, encryptionOption); }
        public static string KmsKeyWithoutKmsEncryptionError(string kmsKeyOption, string encryptionOption) { return LC.L(@"The option --{0} requires --{1}=aws:kms.", kmsKeyOption, encryptionOption); }
        public static string UnknownS3ClientError(string client) { return LC.L(@"Unknown S3 client: {0}", client); }
        public static string AssumeRoleArnDescriptionShort { get { return LC.L(@"The role to assume"); } }
        public static string AssumeRoleArnDescriptionLong(string clientoption) { return LC.L(@"Use this option to access the bucket with a role assumed through STS, given by its ARN, such as arn:aws:iam::123456789012:role/backup. The access key is then only used to assume the role, and the requests are signed with the temporary credentials of the role, which are renewed before they expire. Only the aws client supports this, see --{0}.", clientoption); }
        public static string AssumeRoleSessionNameDescriptionShort { get { return LC.L(@"The name of the role session"); } }
        public static string AssumeRoleSessionNameDescriptionLong(string roleoption) { return LC.L(@"Use this option to name the session of the role given with --{0}, which shows in the logs of AWS.", roleoption); }
        public static string AssumeRoleExternalIdDescriptionShort { get { return LC.L(@"The external id of the role"); } }
        public static string AssumeRoleExternalIdDescriptionLong(string roleoption) { return LC.L(@"Use this option to give the external id that the trust policy of the role given with --{0} requires.", roleoption); }
        public static string StsEndpointDescriptionShort { get { return LC.L(@"The STS endpoint"); } }
        public static string WebIdentityTokenFileDescriptionShort { get { return LC.L(@"A file with a web identity token"); } }
        public static string WebIdentityTokenFileDescriptionLong(string roleoption, string stsoption) { return LC.L(@"Use this option to assume the role given with --{0} with an OpenID Connect token read from this file, through AssumeRoleWithWebIdentity, instead of with an access key, which is then not needed. The file is read again each time the credentials of the role are renewed, so it can be a token file that is replaced while the backup runs, such as the one Kubernetes gives a pod. To use the STS of a storage server other than AWS, such as Ceph RGW or RustFS, give its URL with --{1}.", roleoption, stsoption); }
        public static string WebIdentityTokenFileWithoutRoleError(string tokenoption, string roleoption) { return LC.L(@"The option --{0} needs the role to assume, given with --{1}", tokenoption, roleoption); }
        public static string ExternalIdWithWebIdentityError(string externalidoption, string tokenoption) { return LC.L(@"The option --{0} cannot be used with --{1}, as a role assumed with a web identity token takes no external id", externalidoption, tokenoption); }
        public static string WebIdentityTokenFileReadError(string path, string message) { return LC.L(@"Failed to read the web identity token from {0}: {1}", path, message); }
        public static string WebIdentityTokenFileEmptyError(string path) { return LC.L(@"The web identity token file {0} is empty", path); }
        public static string StsEndpointDescriptionLong(string roleoption) { return LC.L(@"Use this option to assume the role given with --{0} through another STS endpoint than the one of AWS, such as the one of a MinIO server, given as a URL. Without it, the global endpoint of AWS is used, or the one of the authentication region.", roleoption); }
        public static string NoPathAllowedInEndpointError { get { return LC.L(@"No path allowed in endpoint"); } }
    }

    internal static class S3Config
    {
        public static string DisplayName => LC.L("S3 configuration module");
        public static string Description => LC.L("Expose S3 configuration as a web module");
        public static string ConfigTypeShort => LC.L("The config to get");
        public static string ConfigTypeLong => LC.L("Provide different config values");
    }

    internal static class S3IAM
    {
        public static string DisplayName => LC.L("S3 IAM support module");
        public static string Description => LC.L("Expose S3 IAM manipulation as a web module");
        public static string OperationShort => LC.L("The operation to perform");
        public static string OperationLong => LC.L("Select the operation to perform");
        public static string UsernameShort => LC.L("The username to use");
        public static string UsernameLong => LC.L("The Amazon Access Key ID");
        public static string PasswordShort => LC.L("The password to use");
        public static string PasswordLong => LC.L("The Amazon Secret Key");
    }

}
