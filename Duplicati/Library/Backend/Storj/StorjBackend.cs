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
using System.Globalization;
using System.Runtime.CompilerServices;
using uplink.NET.Interfaces;
using uplink.NET.Models;
using uplink.NET.Services;
using Duplicati.StreamUtil;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend.Storj
{
    public class Storj : IStreamingBackend, IRenameEnabledBackend
    {
        private const string STORJ_AUTH_METHOD = "storj-auth-method";
        private const string STORJ_SATELLITE = "storj-satellite";
        private const string STORJ_API_KEY = "storj-api-key";
        private const string STORJ_SECRET = "storj-secret";
        private const string STORJ_SHARED_ACCESS = "storj-shared-access";
        private const string STORJ_BUCKET = "storj-bucket";
        private const string STORJ_FOLDER = "storj-folder";

        private const string PROTOCOL_KEY = "storj";
        private const string STORJ_PARTNER_ID = "duplicati";

        private const string STORJ_AUTH_METHOD_API_KEY = "API key";
        private const string STORJ_AUTH_METHOD_ACCESS_GRANT = "Access grant";

        private const string STORJ_DEFAULT_BUCKET = "duplicati";
        private const string STORJ_DEFAULT_SATELLITE = "us1.storj.io:7777";
        private const string STORJ_DEFAULT_AUTH_METHOD = STORJ_AUTH_METHOD_API_KEY;

        private readonly string? _satellite;
        private readonly string? _api_key;
        private readonly string? _secret;
        private readonly string _bucket;
        private readonly string? _folder;
        private readonly Access _access;
        private readonly IBucketService _bucketService;
        private readonly IObjectService _objectService;
        private readonly TimeoutOptionsHelper.Timeouts _timeouts;

        public static readonly Dictionary<string, string?> KNOWN_STORJ_SATELLITES = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase){
            { "US Central", "us1.storj.io:7777" },
            { "Asia East", "ap1.storj.io:7777" },
            { "Europe", "eu1.storj.io:7777" },
        };

        /// <summary>
        /// The node IDs of the known satellites. The bundled uplink library can only look up the
        /// node ID of the old tardigrade.io names, and an API key cannot be used without it.
        /// </summary>
        private static readonly Dictionary<string, string> KNOWN_SATELLITE_NODE_IDS = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase){
            { "us1.storj.io", "12EayRS2V1kEsWESU9QMRseFhdxYxKicsiFmxrsLZHeLUtdps3S" },
            { "ap1.storj.io", "121RTSDpyNZVcEU84Ticf2L1ntiuUimbWgfATz21tuvgk3vzoA6" },
            { "eu1.storj.io", "12L9ZFwhzVpuEKMUNUqkaTLGzwY9G24tbiigLiXpmZWKwmcNDDs" },
        };

        /// <summary>
        /// Adds the node ID to the address of a known satellite that has none
        /// </summary>
        /// <param name="satellite">The satellite address, as host:port or nodeid@host:port</param>
        /// <returns>The address with the node ID, or the address as it was given</returns>
        internal static string ResolveSatelliteAddress(string satellite)
        {
            if (satellite.Contains('@'))
                return satellite;

            var separator = satellite.LastIndexOf(':');
            var host = separator < 0 ? satellite : satellite.Substring(0, separator);
            return KNOWN_SATELLITE_NODE_IDS.TryGetValue(host.Trim(), out var nodeId)
                ? nodeId + "@" + satellite.Trim()
                : satellite;
        }

        public static readonly Dictionary<string, string?> KNOWN_AUTHENTICATION_METHODS = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase){
            { "API key", "API key" },
            { "Access grant", "Access grant" },
        };

        private static bool _libraryLoaded = false;
        private static void InitStorjLibrary()
        {
            if (_libraryLoaded)
                return;

            Access.SetTempDirectory(Utility.TempFolder.SystemTempPath);
            _libraryLoaded = true;
        }

        // ReSharper disable once UnusedMember.Global
        // This constructor is needed by the BackendLoader.
        public Storj()
        {
            _bucket = null!;
            _access = null!;
            _bucketService = null!;
            _objectService = null!;
            _timeouts = null!;
        }

        // ReSharper disable once UnusedMember.Global
        // This constructor is needed by the BackendLoader.
        public Storj(string url, Dictionary<string, string?> options)
        {
            InitStorjLibrary();

            var auth_method = options.GetValueOrDefault(STORJ_AUTH_METHOD, STORJ_DEFAULT_AUTH_METHOD);
            if (string.Equals(auth_method, STORJ_AUTH_METHOD_ACCESS_GRANT, StringComparison.OrdinalIgnoreCase))
            {
                //Create an access from the access grant
                var shared_access = options[STORJ_SHARED_ACCESS];
                _access = new Access(shared_access, new Config() { UserAgent = STORJ_PARTNER_ID });
            }
            else
            {
                //Create an access for a satellite, API key and encryption passphrase
                _satellite = options.GetValueOrDefault(STORJ_SATELLITE, STORJ_DEFAULT_SATELLITE);
                if (string.IsNullOrWhiteSpace(_satellite))
                    _satellite = STORJ_DEFAULT_SATELLITE;

                _api_key = options.GetValueOrDefault(STORJ_API_KEY);
                _secret = options.GetValueOrDefault(STORJ_SECRET);

                _access = new Access(ResolveSatelliteAddress(_satellite), _api_key, _secret, new Config() { UserAgent = STORJ_PARTNER_ID });
            }

            _bucketService = new BucketService(_access);
            _objectService = new ObjectService(_access);

            //If no bucket was provided use the default "duplicati"-bucket
            var bucket = options.GetValueOrDefault(STORJ_BUCKET);
            _bucket = string.IsNullOrWhiteSpace(bucket)
                ? STORJ_DEFAULT_BUCKET
                : bucket;

            _folder = options.GetValueOrDefault(STORJ_FOLDER);
            _timeouts = TimeoutOptionsHelper.Parse(options);
        }

        /// <summary>
        /// Creates a backend on the given services, without loading the native library; for tests
        /// </summary>
        internal Storj(IBucketService bucketService, IObjectService objectService, TimeoutOptionsHelper.Timeouts timeouts)
            : this(bucketService, objectService, timeouts, null)
        {
        }

        /// <summary>
        /// Creates a backend on the given services and folder, without loading the native library; for tests
        /// </summary>
        internal Storj(IBucketService bucketService, IObjectService objectService, TimeoutOptionsHelper.Timeouts timeouts, string? folder)
        {
            _folder = folder;
            _bucket = STORJ_DEFAULT_BUCKET;
            _access = null!;
            _bucketService = bucketService;
            _objectService = objectService;
            _timeouts = timeouts;
        }

        /// <inheritdoc/>
        public string DisplayName => Strings.Storj.DisplayName;

        /// <inheritdoc/>
        public string ProtocolKey => PROTOCOL_KEY;

        /// <inheritdoc/>
        public IList<ICommandLineArgument> SupportedCommands => [
            new CommandLineArgument(STORJ_AUTH_METHOD, CommandLineArgument.ArgumentType.String, Strings.Storj.StorjAuthMethodDescriptionShort, Strings.Storj.StorjAuthMethodDescriptionLong, STORJ_DEFAULT_AUTH_METHOD, null, [STORJ_AUTH_METHOD_API_KEY, STORJ_AUTH_METHOD_ACCESS_GRANT]),
            new CommandLineArgument(STORJ_SATELLITE, CommandLineArgument.ArgumentType.String, Strings.Storj.StorjSatelliteDescriptionShort, Strings.Storj.StorjSatelliteDescriptionLong, STORJ_DEFAULT_SATELLITE),
            new CommandLineArgument(STORJ_API_KEY, CommandLineArgument.ArgumentType.Password, Strings.Storj.StorjAPIKeyDescriptionShort, Strings.Storj.StorjAPIKeyDescriptionLong),
            new CommandLineArgument(STORJ_SECRET, CommandLineArgument.ArgumentType.Password, Strings.Storj.StorjSecretDescriptionShort, Strings.Storj.StorjSecretDescriptionLong),
            new CommandLineArgument(STORJ_SHARED_ACCESS, CommandLineArgument.ArgumentType.Password, Strings.Storj.StorjSharedAccessDescriptionShort, Strings.Storj.StorjSharedAccessDescriptionLong),
            new CommandLineArgument(STORJ_BUCKET, CommandLineArgument.ArgumentType.String, Strings.Storj.StorjBucketDescriptionShort, Strings.Storj.StorjBucketDescriptionLong, STORJ_DEFAULT_BUCKET),
            new CommandLineArgument(STORJ_FOLDER, CommandLineArgument.ArgumentType.String, Strings.Storj.StorjFolderDescriptionShort, Strings.Storj.StorjFolderDescriptionLong),
            .. TimeoutOptionsHelper.GetOptions(),
        ];

        /// <inheritdoc/>
        public string Description => Strings.Storj.Description;

        /// <inheritdoc/>
        public bool SupportsStreaming => true;

        /// <inheritdoc/>
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
            => Task.FromResult<string[]>(string.IsNullOrWhiteSpace(_satellite)
                ? []
                : [_satellite.Split(':').First()]);

        /// <inheritdoc/>
        public Task CreateFolderAsync(CancellationToken cancelToken)
        {
            //Storj DCS has no folders
            return Task.CompletedTask;
        }

        /// <summary>
        /// Creates the options for an upload. uplink.NET sends options without an expiry time as the
        /// latest possible time (9999-12-31), which a bucket with default retention settings (Object
        /// Lock) refuses, while a time of zero is sent as no expiry.
        /// </summary>
        /// <returns>The upload options</returns>
        internal static UploadOptions CreateUploadOptions()
            => new UploadOptions { Expires = DateTime.UnixEpoch };

        private Task<Bucket> GetBucketAsync(CancellationToken cancelToken)
            => Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, _ => _bucketService.EnsureBucketAsync(_bucket));

        public async Task DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            try
            {
                var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
                await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, _ => _objectService.DeleteObjectAsync(bucket, GetBasePath() + remotename)).ConfigureAwait(false);
            }
            catch (Exception root)
            {
                throw new FileMissingException(root);
            }
        }

        public void Dispose()
        {
            _access?.Dispose();
        }

        public async Task GetAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
            var download = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, _ => _objectService.DownloadObjectAsync(bucket, GetBasePath() + remotename, new DownloadOptions(), false)).ConfigureAwait(false);
            await WaitForTransferAsync(download.StartDownloadAsync(), () => download.BytesReceived, download.Cancel, _timeouts.ReadWriteTimeout, cancelToken).ConfigureAwait(false);
            if (!download.Completed)
                throw new Exception(download.ErrorMessage);

            using (var file = new FileStream(filename, FileMode.Create))
            {
                await file.WriteAsync(download.DownloadedBytes, 0, (int)download.BytesReceived, cancelToken).ConfigureAwait(false);
                await file.FlushAsync(cancelToken).ConfigureAwait(false);
            }
        }

        public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            var index = 0;
            var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
            var download = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, _ => _objectService.DownloadObjectAsync(bucket, GetBasePath() + remotename, new DownloadOptions(), false)).ConfigureAwait(false);
            using var ts = stream.ObserveWriteTimeout(_timeouts.ReadWriteTimeout, false, TimeoutMode.Gap);
            download.DownloadOperationProgressChanged += (op) =>
            {
                cancelToken.ThrowIfCancellationRequested();
                var newPartLength = (int)op.BytesReceived - index;
                // TODO: Copy here should not be needed?
                // ts.Write(op.DownloadedBytes, index, newPartLength);
                var newPart = new byte[newPartLength];
                Array.Copy(op.DownloadedBytes, index, newPart, 0, newPartLength);
                ts.Write(newPart, 0, newPartLength);
                index = index + newPartLength;
            };
            await WaitForTransferAsync(download.StartDownloadAsync(), () => download.BytesReceived, download.Cancel, _timeouts.ReadWriteTimeout, cancelToken).ConfigureAwait(false);
            if (!download.Completed)
                throw new Exception(download.ErrorMessage);
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
            var prefix = GetBasePath();
            var objects = await Utility.Utility.WithTimeout(_timeouts.ListTimeout, cancelToken, _ => _objectService.ListObjectsAsync(bucket, new ListObjectsOptions { Recursive = false, System = true, Custom = true, Prefix = prefix })).ConfigureAwait(false);

            foreach (var obj in objects.Items)
            {
                // A subfolder is not a file of this folder, and a nested key is not either,
                // even when the service returns it anyway
                if (obj.IsPrefix || string.IsNullOrEmpty(obj.Key))
                    continue;

                var file = new StorjFile(obj);
                if (prefix.Length > 0)
                {
                    if (!file.Name.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    file.Name = file.Name.Substring(prefix.Length);
                }

                if (file.Name.Length == 0 || file.Name.IndexOf('/') >= 0)
                    continue;

                yield return file;
            }
        }

        public async Task PutAsync(string remotename, string filename, CancellationToken cancelToken)
        {
            using (FileStream fs = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
                await PutAsync(remotename, fs, cancelToken).ConfigureAwait(false);
        }

        public async Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
            var custom = new CustomMetadata();
            custom.Entries.Add(new CustomMetadataEntry { Key = StorjFile.STORJ_LAST_ACCESS, Value = DateTime.Now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) });
            custom.Entries.Add(new CustomMetadataEntry { Key = StorjFile.STORJ_LAST_MODIFICATION, Value = DateTime.Now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) });
            using var ts = stream.ObserveReadTimeout(_timeouts.ReadWriteTimeout, false, TimeoutMode.Gap);
            var upload = await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, _ => _objectService.UploadObjectAsync(bucket, GetBasePath() + remotename, CreateUploadOptions(), ts, custom, false)).ConfigureAwait(false);
            await WaitForTransferAsync(upload.StartUploadAsync(), () => upload.BytesSent, upload.Cancel, _timeouts.ReadWriteTimeout, cancelToken).ConfigureAwait(false);
            if (upload.Failed)
                throw new Exception(upload.ErrorMessage);
        }

        /// <summary>
        /// Waits for a transfer until it ends, or until it has not moved for the timeout. uplink.NET
        /// runs the transfer on its own thread and takes no token; only the source and target streams
        /// are watched otherwise, not the network. A slow transfer is not cut off as long as it moves.
        /// A transfer that times out or is cancelled is told to stop, which it does after its current
        /// call into the native library returns, and is not waited for.
        /// </summary>
        /// <param name="transfer">The running transfer, or null if it ended before it started</param>
        /// <param name="progress">Gets the number of bytes moved so far</param>
        /// <param name="cancel">Tells the transfer to stop</param>
        /// <param name="idleTimeout">The time the transfer may go without moving</param>
        /// <param name="cancelToken">The cancellation token</param>
        internal static async Task WaitForTransferAsync(Task? transfer, Func<long> progress, Action cancel, TimeSpan idleTimeout, CancellationToken cancelToken)
        {
            if (transfer == null)
                return;

            var hasTimeout = idleTimeout > TimeSpan.Zero && idleTimeout != Timeout.InfiniteTimeSpan;
            var pollInterval = hasTimeout
                ? TimeSpan.FromMilliseconds(Math.Min(1000, idleTimeout.TotalMilliseconds / 4))
                : Timeout.InfiniteTimeSpan;
            var lastProgress = progress();
            var lastActivity = Environment.TickCount64;

            try
            {
                while (await Task.WhenAny(transfer, Task.Delay(pollInterval, cancelToken)).ConfigureAwait(false) != transfer)
                {
                    cancelToken.ThrowIfCancellationRequested();

                    var current = progress();
                    if (current != lastProgress)
                    {
                        lastProgress = current;
                        lastActivity = Environment.TickCount64;
                    }
                    else if (hasTimeout && Environment.TickCount64 - lastActivity >= idleTimeout.TotalMilliseconds)
                        throw new TimeoutException();
                }
            }
            catch
            {
                cancel();
                throw;
            }

            await transfer.ConfigureAwait(false);
        }

        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken)
            => Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancelToken, ct => TestImplAsync(alsoWrite, ct));

        /// <summary>
        /// Test the connection by:
        /// - creating the bucket (if it not already exists)
        /// - uploading 256 random bytes to a test-file
        /// - downloading the file back and expecting 256 bytes
        /// </summary>
        /// <param name="alsoWrite">If true, the test will also write a file to the backend</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>true, if the test was successfull or and exception</returns>
        private async Task<bool> TestImplAsync(bool alsoWrite, CancellationToken cancelToken)
        {
            var testFileName = GetBasePath() + "duplicati_test.dat";

            var bucket = await GetBucketAsync(cancelToken).ConfigureAwait(false);
            if (alsoWrite)
            {
                var upload = await _objectService.UploadObjectAsync(bucket, testFileName, CreateUploadOptions(), GetRandomBytes(256), false).ConfigureAwait(false);
                await upload.StartUploadAsync().ConfigureAwait(false);

                var download = await _objectService.DownloadObjectAsync(bucket, testFileName, new DownloadOptions(), false).ConfigureAwait(false);
                await download.StartDownloadAsync().ConfigureAwait(false);

                await _objectService.DeleteObjectAsync(bucket, testFileName).ConfigureAwait(false);

                if (download.Failed || download.BytesReceived != 256)
                    throw new Exception(download.ErrorMessage);
            }
            else
            {
                await _objectService.ListObjectsAsync(bucket, new ListObjectsOptions { Prefix = GetBasePath() }).ConfigureAwait(false);
            }

            return true;
        }

        /// <summary>
        /// Gets the base path - depending on there is a folder set or not
        /// </summary>
        /// <returns>The base path within a bucket where the backup shall be placed</returns>
        private string GetBasePath()
            => string.IsNullOrWhiteSpace(_folder)
                ? ""
                : Util.AppendDirSeparator(_folder, "/");

        /// <summary>
        /// Creates some random bytes with the given length - just for testing the connection
        /// </summary>
        /// <param name="length">The length of the bytes to create</param>
        /// <returns>A byte-array with the given length</returns>
        private static byte[] GetRandomBytes(long length)
        {
            var bytes = new byte[length];
            Random.Shared.NextBytes(bytes);
            return bytes;
        }

        public async Task RenameAsync(string oldname, string newname, CancellationToken cancellationToken)
        {
            var bucket = await GetBucketAsync(cancellationToken).ConfigureAwait(false);
            var oldKey = GetBasePath() + oldname;
            var newKey = GetBasePath() + newname;

            await Utility.Utility.WithTimeout(_timeouts.ShortTimeout, cancellationToken, _ => _objectService.CopyObjectAsync(bucket, oldKey, bucket, newKey)).ConfigureAwait(false);
            await DeleteAsync(oldname, cancellationToken).ConfigureAwait(false);
        }
    }
}
