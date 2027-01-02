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

namespace Duplicati.Library.Backend.AzureBlob.Strings;

internal static class AzureBlobBackend
{
    public static string DescriptionV2 => LC.L(@"This backend can read and write data to Azure blob storage. Allowed format is ""azure://bucketname/folder"".");
    public static string DisplayName => LC.L(@"Azure blob");
    public static string ContainerNameDescriptionLong => LC.L(@"All files will be written to the container specified.");
    public static string ContainerNameDescriptionShort => LC.L(@"The name of the storage container");
    public static string NoStorageAccountName => LC.L(@"No Azure storage account name given");
    public static string StorageAccountNameDescriptionLong => LC.L(@"The Azure storage account name which can be obtained by clicking the ""Manage Access Keys"" button on the storage account dashboard.");
    public static string StorageAccountNameDescriptionShort => LC.L(@"The storage account name");
    public static string AccessKeyDescriptionLong => LC.L(@"The Azure access key which can be obtained by clicking the ""Manage Access Keys"" button on the storage account dashboard.");
    public static string AccessKeyDescriptionShort => LC.L(@"The access key");
    public static string SasTokenDescriptionLong => LC.L(@"The Azure shared access signature (SAS) token which can be obtained by selecting the ""Shared access signature"" blade on the storage account dashboard, or inside a container blade.");
    public static string SasTokenDescriptionShort => LC.L(@"The SAS token");
    public static string NoAccessKeyOrSasToken => LC.L(@"No Azure access key or SAS token given");
    public static string AccessTierDescriptionShort => LC.L(@"Specify the access tier");
    public static string AccessTierDescriptionLong => LC.L(@"Use this option to specify the access tier. If this option is not used, the server will choose a default access tier.");
    public static string RehydrateTierDescriptionShort => LC.L(@"The tier archived blobs are brought back to");
    public static string RehydrateTierDescriptionLong => LC.L(@"When the unfreeze command brings blobs back from the archive tier, they are moved to this tier. Blobs in the hot tier cost more to keep, and less to read.");
    public static string RehydratePriorityDescriptionShort => LC.L(@"The priority for bringing archived blobs back");
    public static string RehydratePriorityDescriptionLong => LC.L(@"The rehydration priority the unfreeze command asks for. Standard can take up to 15 hours, High is faster for blobs under 10 GB and costs more.");
    public static string ArchiveClassesDescriptionShort => LC.L(@"The storage classes that are considered archive classes");
    public static string ArchiveClassesDescriptionLong => LC.L(@"Use this option to specify what storage classes are considered archive storage classes. With this option it is possible to allow lifecycle policies to move data to cheaper storage classes and prevent {AppName} from accessing archived data.");
    public static string InternalRetriesDescriptionShort => LC.L(@"The number of retries for Azure operations");
    public static string InternalRetriesDescriptionLong => LC.L(@"Use this option to specify the number of retries for Azure blob operations. Set to 0 to disable retries.");
    public static string ImmutabilityPolicyModeDescriptionShort => LC.L(@"The immutability policy mode");
    public static string ImmutabilityPolicyModeDescriptionLong => LC.L(@"Use this option to specify the immutability policy mode. The default is 'Unlocked'.");
    public static string UploadBlockSizeDescriptionShort => LC.L(@"The size of each uploaded block");
    public static string UploadBlockSizeDescriptionLong => LC.L(@"Files are uploaded in blocks of this size, and each block must be sent within the read-write timeout. Use a smaller value on slow connections, or a larger value to reduce the number of requests on fast connections.");
    public static string EndpointDescriptionShort => LC.L(@"The address of the blob service");
    public static string EndpointDescriptionLong => LC.L(@"The address of the blob service, such as https://account.blob.core.chinacloudapi.cn for an account in another Azure cloud, or http://127.0.0.1:10000/devstoreaccount1 for the Azurite emulator. If the option is not set, the address of the account in the public Azure cloud is used.");
    public static string InvalidEndpoint(string optionName) => LC.L(@"The option --{0} must be an http or https address without a query string, a fragment, a user name or a semicolon.", optionName);
    public static string EndpointPathNotSupported(string optionName) => LC.L(@"The option --{0} can only have a path, such as the account name for the Azurite emulator, if the host is an IP address or the port is the default port of the emulator (10000).", optionName);
    public static string InvalidAccountName => LC.L(@"The name of the storage account must be 3 to 24 letters and digits.");
    public static string InvalidUploadBlockSize(string optionName) => LC.L(@"The option --{0} must be larger than zero and no more than 4000MB.", optionName);
}