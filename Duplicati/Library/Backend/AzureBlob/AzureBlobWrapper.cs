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

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Runtime.CompilerServices;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using Duplicati.Library.Utility;
using Azure.Core.Pipeline;
using Duplicati.StreamUtil;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend.AzureBlob
{
    /// <summary>
    /// Azure blob storage facade.
    /// </summary>
    public class AzureBlobWrapper
    {
        private readonly BlobContainerClient _container;
        private readonly TimeoutOptionsHelper.Timeouts _timeouts;
        private readonly IReadOnlySet<AccessTier> _archiveClasses;
        private readonly AccessTier? _accessTier;

        /// <summary>
        /// The size of each request that uploads a file. Each request must finish within the
        /// read-write timeout, so a file is sent in blocks of this size rather than in a single request.
        /// </summary>
        private readonly long _uploadBlockSize;

        /// <summary>
        /// The blob name prefix from the backend URL path, ending with a '/' when
        /// non-empty. All blob names are prefixed with this value so a backend URL
        /// of azure://container/some/folder stores blobs under "some/folder/".
        /// </summary>
        private readonly string _prefix;

        /// <summary>
        /// Gets an array of DNS names associated with the blob container.
        /// </summary>
        /// <returns>An array of DNS hostnames for the primary and secondary URIs of the container.</returns>
        public string[] DnsNames
        {
            get
            {
                var lst = new List<string>();
                if (_container != null && _container.Uri != null) lst.Add(_container.Uri.Host);
                return lst.ToArray();
            }
        }

        /// <summary>
        /// Initializes a new instance of the AzureBlobWrapper class.
        /// </summary>
        /// <param name="accountName">The Azure storage account name.</param>
        /// <param name="accessKey">The access key for the storage account.</param>
        /// <param name="sasToken">The Shared Access Signature (SAS) token for authentication.</param>
        /// <param name="containerName">The name of the blob container.</param>
        /// <param name="prefix">The blob name prefix from the URL path; empty or ending with '/'.</param>
        /// <param name="accessTier">The access tier assigned to blobs on upload.</param>
        /// <param name="archiveClasses">The storage classes that are considered archive classes.</param>
        /// <param name="timeouts">The timeout options.</param>
        /// <param name="maxRetries">The maximum number of retries for Azure operations.</param>
        /// <param name="uploadBlockSize">The size of each block sent when uploading a file.</param>
        public AzureBlobWrapper(string accountName, string? accessKey, string? sasToken, string containerName, string prefix, AccessTier? accessTier, IReadOnlySet<AccessTier> archiveClasses, TimeoutOptionsHelper.Timeouts timeouts, int maxRetries, long uploadBlockSize)
            : this(accountName, accessKey, sasToken, containerName, prefix, accessTier, archiveClasses, timeouts, maxRetries, uploadBlockSize, null, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the AzureBlobWrapper class that sends its requests through the
        /// supplied handler, so the responses can be stubbed in tests.
        /// </summary>
        /// <param name="accountName">The Azure storage account name.</param>
        /// <param name="accessKey">The access key for the storage account.</param>
        /// <param name="sasToken">The Shared Access Signature (SAS) token for authentication.</param>
        /// <param name="containerName">The name of the blob container.</param>
        /// <param name="prefix">The blob name prefix from the URL path; empty or ending with '/'.</param>
        /// <param name="accessTier">The access tier assigned to blobs on upload.</param>
        /// <param name="archiveClasses">The storage classes that are considered archive classes.</param>
        /// <param name="timeouts">The timeout options.</param>
        /// <param name="maxRetries">The maximum number of retries for Azure operations.</param>
        /// <param name="uploadBlockSize">The size of each block sent when uploading a file.</param>
        /// <param name="handler">The handler that sends the requests, or null to use the default.</param>
        /// <param name="endpoint">The address of the blob service, or null to use the address of the account in the public Azure cloud.</param>
        internal AzureBlobWrapper(string accountName, string? accessKey, string? sasToken, string containerName, string prefix, AccessTier? accessTier, IReadOnlySet<AccessTier> archiveClasses, TimeoutOptionsHelper.Timeouts timeouts, int maxRetries, long uploadBlockSize, HttpMessageHandler? handler, Uri? endpoint)
        {
            BlobServiceClient blobServiceClient;
            var maxTicks = timeouts.ReadWriteTimeout.Ticks - TimeSpan.FromSeconds(1).Ticks;

            // If not infinite, then share the timeout across retries
            var delay = maxTicks <= 0
                ? TimeSpan.FromSeconds(1)
                : TimeSpan.FromTicks(maxTicks / Math.Max(1, maxRetries));

            var maxDelay = maxTicks <= 0
                ? TimeSpan.FromSeconds(10)
                : TimeSpan.FromTicks(maxTicks);

            var httpClient = handler == null ? new HttpClient() : new HttpClient(handler);
            httpClient.Timeout = Timeout.InfiniteTimeSpan;

            var blobServiceOptions = new BlobClientOptions()
            {
                Retry =
                {
                    MaxRetries = maxRetries,
                    Mode = Azure.Core.RetryMode.Exponential,
                    Delay = delay,
                    MaxDelay = maxDelay
                },
                Transport = new HttpClientTransport(httpClient)
            };

            // The account name is the first part of the name of the server, so a name with anything
            // but letters and digits in it could lead to another server, with the credentials
            if (endpoint == null && !System.Text.RegularExpressions.Regex.IsMatch(accountName ?? "", "^[A-Za-z0-9]{3,24}$"))
                throw new UserInformationException(Strings.AzureBlobBackend.InvalidAccountName, "AzureInvalidAccountName");

            if (sasToken != null)
            {
                var sasUri = endpoint == null
                    ? new Uri($"https://{accountName}.blob.core.windows.net/?{sasToken}")
                    : new UriBuilder(endpoint) { Query = sasToken }.Uri;
                blobServiceClient = new BlobServiceClient(sasUri, blobServiceOptions);
            }
            else
            {
                var connectionString = endpoint == null
                    ? $"DefaultEndpointsProtocol=https;AccountName={accountName};AccountKey={accessKey};EndpointSuffix=core.windows.net"
                    : $"AccountName={accountName};AccountKey={accessKey};BlobEndpoint={endpoint.AbsoluteUri}";
                blobServiceClient = new BlobServiceClient(connectionString, blobServiceOptions);
            }

            _accessTier = accessTier;
            _archiveClasses = archiveClasses;
            _container = blobServiceClient.GetBlobContainerClient(containerName);

            // The client library only keeps a path in the address for an IP address or one of the ports of the emulator.
            // For any other address it takes the first part of the path for the container, and addresses the blobs outside of the container.
            if (endpoint != null && !_container.GetBlobClient("probe").Uri.AbsolutePath.StartsWith(_container.Uri.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal))
                throw new UserInformationException(Strings.AzureBlobBackend.EndpointPathNotSupported(AzureBlobBackend.AZURE_BLOB_ENDPOINT_OPTION), "AzureEndpointPathNotSupported");

            _prefix = prefix ?? "";
            _timeouts = timeouts;
            _uploadBlockSize = uploadBlockSize;
        }

        /// <summary>
        /// Creates a new blob container asynchronously and sets its access permissions to private.
        /// </summary>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public async Task AddContainerAsync(CancellationToken cancellationToken)
        {
            await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, async ct =>
                // Even though PublicAccessType.None is by default, we set it explicitly to highlight it.
                await _container.CreateAsync(PublicAccessType.None, cancellationToken: ct).ConfigureAwait(false)
            ).ConfigureAwait(false);
        }

        /// <summary>
        /// Downloads a blob to a stream asynchronously.
        /// </summary>
        /// <param name="keyName">The name of the blob to download.</param>
        /// <param name="target">The stream to download the blob to.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous download operation.</returns>
        public async Task GetFileStreamAsync(string keyName, Stream target, CancellationToken cancellationToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);
            using var timeoutStream = target.ObserveWriteTimeout(_timeouts.ReadWriteTimeout, false, TimeoutMode.Gap);
            await blobClient.DownloadToAsync(timeoutStream, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Uploads a stream to a blob asynchronously.
        /// </summary>
        /// <param name="keyName">The name to give the uploaded blob.</param>
        /// <param name="source">The stream containing the data to upload.</param>
        /// <param name="cancelToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous upload operation.</returns>
        public async Task AddFileStream(string keyName, Stream source, CancellationToken cancelToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);
            using var timeoutStream = source.ObserveReadTimeout(_timeouts.ReadWriteTimeout, false, TimeoutMode.Gap);
            var options = new BlobUploadOptions()
            {
                Conditions = null, // Overwrite any existing blob
                AccessTier = _accessTier,
                TransferOptions = new Azure.Storage.StorageTransferOptions
                {
                    InitialTransferSize = _uploadBlockSize,
                    MaximumTransferSize = _uploadBlockSize,
                    // One block at a time, as the uploads of several files already share the bandwidth
                    MaximumConcurrency = 1
                }
            };

            await blobClient.UploadAsync(timeoutStream, options, cancelToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Deletes a blob if it exists asynchronously.
        /// </summary>
        /// <param name="keyName">The name of the blob to delete.</param>
        /// <param name="cancelToken">A token to monitor for cancellation requests.</param>
        public async Task DeleteObjectAsync(string keyName, CancellationToken cancelToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);
            await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, async ct =>
                await blobClient.DeleteIfExistsAsync(cancellationToken: ct).ConfigureAwait(false)
            ).ConfigureAwait(false);
        }

        /// <summary>
        /// Copies a blob to a new name asynchronously.
        /// </summary>
        /// <param name="sourceKeyName">The name of the source blob.</param>
        /// <param name="destinationKeyName">The name of the destination blob.</param>
        /// <param name="cancelToken">A token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous copy operation.</returns>
        public async Task CopyFileAsync(string sourceKeyName, string destinationKeyName, CancellationToken cancelToken)
        {
            var sourceBlobClient = _container.GetBlobClient(_prefix + sourceKeyName);
            var destinationBlobClient = _container.GetBlobClient(_prefix + destinationKeyName);

            // Start the copy operation
            var operation = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, async ct =>
                await destinationBlobClient.StartCopyFromUriAsync(sourceBlobClient.Uri, cancellationToken: ct).ConfigureAwait(false)
            ).ConfigureAwait(false);

            // Wait for the copy to complete
            await operation.WaitForCompletionAsync(cancelToken).ConfigureAwait(false);
        }

        /// <summary>
        /// List container files.
        /// </summary>
        /// <param name="cancelToken">A token to monitor for cancellation requests.</param>
        /// <returns></returns>
        /// <exception cref="FolderMissingException">Thrown when the container is not found</exception>
        public virtual async IAsyncEnumerable<IFileEntry> ListContainerEntriesAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            // Only list blobs directly under the prefix (if any) using a '/' delimiter so
            // nested blobs in subfolders are excluded, and strip the prefix from the
            // returned names so callers see names relative to the bound URL path.
            await using var blobEnumerator = _container.GetBlobsByHierarchyAsync(
                BlobTraits.None,
                BlobStates.None,
                "/",
                string.IsNullOrEmpty(_prefix) ? null : _prefix,
                cancelToken).GetAsyncEnumerator(cancelToken);

            while (true)
            {
                bool hasNext;

                try
                {
                    hasNext = await Utility.Utility.WithTimeout(_timeouts.ListTimeout, cancelToken, async ct
                        => await blobEnumerator.MoveNextAsync().ConfigureAwait(false)
                    ).ConfigureAwait(false);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                {
                    throw new FolderMissingException(ex);
                }

                if (!hasNext) break;

                cancelToken.ThrowIfCancellationRequested();

                if (blobEnumerator.Current is { IsBlob: true, Blob: { } blob })
                {
                    // Match and strip the prefix on the raw name, which is the
                    // representation the server-side prefix filter operates on.
                    // Decoding before comparing could drop blobs when the prefix
                    // contains characters affected by the unescape step below.
                    var rawName = blob.Name;
                    if (!string.IsNullOrEmpty(_prefix))
                    {
                        if (!rawName.StartsWith(_prefix, StringComparison.Ordinal))
                            continue;
                        rawName = rawName.Substring(_prefix.Length);
                    }
                    if (string.IsNullOrEmpty(rawName) || rawName.IndexOf('/') >= 0)
                        continue;
                    var blobName = Uri.UnescapeDataString(rawName.Replace("+", "%2B"));
                    var lastModified = blob.Properties.LastModified?.UtcDateTime ?? DateTime.UtcNow;
                    var isArchive = blob.Properties.AccessTier.HasValue && _archiveClasses.Contains(blob.Properties.AccessTier.Value);

                    yield return new FileEntry(
                        blobName,
                        blob.Properties.ContentLength ?? 0,
                        lastModified,
                        lastModified
                    )
                    {
                        IsArchived = isArchive,
                        IsFolder = false,
                    };
                }
            }
        }

        public async Task<DateTime?> GetObjectLockUntilAsync(string keyName, CancellationToken cancellationToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);

            try
            {
                var properties = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, ct
                    => blobClient.GetPropertiesAsync(cancellationToken: ct)
                ).ConfigureAwait(false);

                return properties.Value.ImmutabilityPolicy?.ExpiresOn?.UtcDateTime;
            }
            catch (RequestFailedException e) when (e.Status == 404
                                                    || e.ErrorCode == BlobErrorCode.BlobNotFound
                                                    || e.ErrorCode == BlobErrorCode.ResourceNotFound)
            {
                throw new FileMissingException(e.Message, e);
            }
            catch (RequestFailedException e) when (e.ErrorCode == BlobErrorCode.ContainerNotFound
                                                    || e.ErrorCode == BlobErrorCode.ContainerBeingDeleted
                                                    || e.ErrorCode == BlobErrorCode.ContainerDisabled)
            {
                throw new FolderMissingException(e.Message, e);
            }
        }

        /// <summary>
        /// Gets whether a blob can be read now, or has to be rehydrated from the archive tier first
        /// </summary>
        /// <param name="keyName">The name of the blob</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The state of the blob</returns>
        public async Task<ArchiveRestoreState> GetArchiveRestoreStateAsync(string keyName, CancellationToken cancellationToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);

            try
            {
                var properties = (await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, ct
                    => blobClient.GetPropertiesAsync(cancellationToken: ct)
                ).ConfigureAwait(false)).Value;

                // While a blob is rehydrated it stays in the archive tier, with a status that says where it goes
                if (!string.IsNullOrWhiteSpace(properties.ArchiveStatus) && properties.ArchiveStatus.StartsWith("rehydrate-pending", StringComparison.OrdinalIgnoreCase))
                    return ArchiveRestoreState.RestoreInProgress;

                // Only the archive tier is offline; cool and cold blobs are read directly
                if (string.Equals(properties.AccessTier, AccessTier.Archive.ToString(), StringComparison.OrdinalIgnoreCase))
                    return ArchiveRestoreState.Archived;

                return ArchiveRestoreState.Available;
            }
            catch (RequestFailedException e) when (e.Status == 404
                                                    || e.ErrorCode == BlobErrorCode.BlobNotFound
                                                    || e.ErrorCode == BlobErrorCode.ResourceNotFound)
            {
                throw new FileMissingException(e.Message, e);
            }
        }

        /// <summary>
        /// Asks for a blob in the archive tier to be rehydrated to an online tier
        /// </summary>
        /// <param name="keyName">The name of the blob</param>
        /// <param name="targetTier">The tier to rehydrate to</param>
        /// <param name="priority">The rehydration priority</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        public async Task RequestArchiveRestoreAsync(string keyName, AccessTier targetTier, RehydratePriority priority, CancellationToken cancellationToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);

            try
            {
                await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, ct
                    => blobClient.SetAccessTierAsync(targetTier, rehydratePriority: priority, cancellationToken: ct)
                ).ConfigureAwait(false);
            }
            catch (RequestFailedException e) when (e.Status == 409 && e.ErrorCode == BlobErrorCode.BlobBeingRehydrated)
            {
                // Asked for already, which is the outcome wanted
            }
            catch (RequestFailedException e) when (e.Status == 404
                                                    || e.ErrorCode == BlobErrorCode.BlobNotFound
                                                    || e.ErrorCode == BlobErrorCode.ResourceNotFound)
            {
                throw new FileMissingException(e.Message, e);
            }
        }

        public async Task SetObjectLockUntilAsync(string keyName, DateTime lockUntilUtc, BlobImmutabilityPolicyMode policyMode, CancellationToken cancellationToken)
        {
            var blobClient = _container.GetBlobClient(_prefix + keyName);
            var policy = new BlobImmutabilityPolicy
            {
                ExpiresOn = new DateTimeOffset(lockUntilUtc.ToUniversalTime(), TimeSpan.Zero),
                PolicyMode = policyMode
            };

            try
            {
                var result = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, async ct
                    => await blobClient.SetImmutabilityPolicyAsync(policy, cancellationToken: ct).ConfigureAwait(false)
                ).ConfigureAwait(false);

                if (result.Value.ExpiresOn == null)
                    throw new Exception("Failed to set object lock, call succeeded but no immutability policy returned");
            }
            catch (RequestFailedException e) when (e.Status == 404
                                                    || e.ErrorCode == BlobErrorCode.BlobNotFound
                                                    || e.ErrorCode == BlobErrorCode.ResourceNotFound)
            {
                throw new FileMissingException(e.Message, e);
            }
            catch (RequestFailedException e) when (e.ErrorCode == BlobErrorCode.ContainerNotFound
                                                    || e.ErrorCode == BlobErrorCode.ContainerBeingDeleted
                                                    || e.ErrorCode == BlobErrorCode.ContainerDisabled)
            {
                throw new FolderMissingException(e.Message, e);
            }
            catch (RequestFailedException e)
            {
                // Azure has no dedicated error code for a container without version-level immutability,
                // so ask the container whether the feature is enabled before reporting the failure
                if (await IsImmutableStorageDisabledAsync(cancellationToken).ConfigureAwait(false))
                    throw new ObjectLockNotSupportedException($"Version-level immutability is not enabled for container {_container.Name}: {e.Message}", e);
                throw;
            }
        }

        /// <summary>
        /// Checks if the container reports that version-level immutable storage is disabled
        /// </summary>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns><c>true</c> if the container reports the feature as disabled, <c>false</c> if it is enabled or the state cannot be determined</returns>
        private async Task<bool> IsImmutableStorageDisabledAsync(CancellationToken cancellationToken)
        {
            try
            {
                var properties = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, ct
                    => _container.GetPropertiesAsync(cancellationToken: ct)
                ).ConfigureAwait(false);

                return properties.Value.HasImmutableStorageWithVersioning == false;
            }
            catch
            {
                // Unable to determine the state, report the original error
                return false;
            }
        }
    }
}
