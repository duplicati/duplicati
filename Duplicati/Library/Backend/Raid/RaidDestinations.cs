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
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Backend;

/// <summary>
/// The parts the RAID backends share: reading the numbered destination options and
/// working on every destination
/// </summary>
internal static class RaidDestinations
{
    /// <summary>
    /// The number of destinations that can be given
    /// </summary>
    public const int MAX_DESTINATIONS = 10;

    /// <summary>
    /// The option that appends a suffix to the remote names. The backend loader applies it
    /// around the RAID backend, so the destinations must not apply it again.
    /// </summary>
    private const string REMOTE_FILENAME_SUFFIX_OPTION = "remote-filename-suffix";

    /// <summary>
    /// Reads the destination urls from the options, numbered from one without gaps
    /// </summary>
    /// <param name="options">The options</param>
    /// <param name="prefix">The prefix of the options, followed by the number</param>
    /// <param name="helpIdPrefix">The start of the help ids of the errors</param>
    /// <returns>The urls, in the order of their numbers</returns>
    public static List<string> GetUrls(IReadOnlyDictionary<string, string?> options, string prefix, string helpIdPrefix)
    {
        var urls = new List<string>();
        string? missing = null;
        for (var i = 1; i <= MAX_DESTINATIONS; i++)
        {
            var name = prefix + i;
            options.TryGetValue(name, out var value);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing ??= name;
                continue;
            }

            if (missing != null)
                throw new UserInformationException(Strings.RaidDestinations.DestinationGap(missing, name), helpIdPrefix + "DestinationGap");
            urls.Add(value);
        }

        return urls;
    }

    /// <summary>
    /// Adds a folder to the path of a destination url
    /// </summary>
    /// <param name="url">The url of the destination</param>
    /// <param name="folder">The folder inside the destination, or nothing for the destination itself</param>
    /// <returns>The url of the folder</returns>
    public static string AppendPath(string url, string? folder)
    {
        var sub = folder?.Trim('/', '\\');
        if (string.IsNullOrEmpty(sub))
            return url;

        var uri = new RelaxedUri(url);
        var path = uri.Path?.TrimEnd('/', '\\');
        return uri.SetPath(string.IsNullOrEmpty(path) ? sub : path + "/" + sub).ToString();
    }

    /// <summary>
    /// Creates the destinations. They get the other options, as a single destination would.
    /// </summary>
    /// <param name="urls">The urls of the destinations</param>
    /// <param name="options">The options of the RAID backend</param>
    /// <param name="ownOptionPrefix">The prefix of the options that are for the RAID backend only</param>
    /// <param name="helpIdPrefix">The start of the help ids of the errors</param>
    /// <param name="allowUnavailable">Whether a destination that cannot be created because it may be away is replaced with one that fails with the error, until it can be created</param>
    /// <returns>The destinations; the caller disposes them</returns>
    public static IBackend[] Create(IReadOnlyList<string> urls, Dictionary<string, string?> options, string ownOptionPrefix, string helpIdPrefix, bool allowUnavailable = false)
    {
        var shared = new Dictionary<string, string?>(options);
        foreach (var key in shared.Keys.Where(x => x.StartsWith(ownOptionPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            shared.Remove(key);
        shared.Remove(REMOTE_FILENAME_SUFFIX_OPTION);

        var destinations = new List<IBackend>();
        try
        {
            for (var i = 0; i < urls.Count; i++)
            {
                var number = i + 1;
                var url = urls[i];

                // Also checks a destination that is created later, in place of its stand-in
                IBackend Validate(IBackend? created)
                {
                    if (created == null)
                        throw new UserInformationException(Strings.RaidDestinations.UnsupportedDestination(number), helpIdPrefix + "UnsupportedDestination");
                    if (IsRaid(created) || created is IWrappingBackend wrapping && IsRaid(wrapping.WrappedBackend))
                    {
                        created.Dispose();
                        throw new UserInformationException(Strings.RaidDestinations.NestedDestination(number), helpIdPrefix + "NestedDestination");
                    }

                    return created;
                }

                IBackend? destination;
                try
                {
                    destination = BackendFactory.Create(url, new Dictionary<string, string?>(shared));
                }
                catch (Exception ex) when (allowUnavailable && IsAway(ex) && !IsRaidUrl(url))
                {
                    destination = new UnavailableDestination(() => Validate(BackendFactory.Create(url, new Dictionary<string, string?>(shared))), ex);
                }

                destinations.Add(Validate(destination));
            }
        }
        catch
        {
            foreach (var destination in destinations)
                destination.Dispose();
            throw;
        }

        return destinations.ToArray();
    }

    /// <summary>
    /// Checks if a failure to create a destination can come from a destination that is away,
    /// such as a drive that is not attached or a server that does not answer. Backends report
    /// a missing setting the same way, so that cannot be told apart. Other errors, such as an
    /// argument that cannot be parsed, are mistakes in the setup and are not worked around.
    /// </summary>
    /// <param name="ex">The error from creating the destination</param>
    /// <returns><c>true</c> if the destination may be away</returns>
    private static bool IsAway(Exception ex)
        => ExceptionExtensions.FlattenException(ex).Any(x => x
            is UserInformationException
            or IOException
            or UnauthorizedAccessException
            or TimeoutException
            or SocketException
            or HttpRequestException
            or WebException);

    /// <summary>
    /// Checks if a url is for one of the RAID backends. A RAID is not supported as a destination,
    /// also when it cannot be created, so it does not get a stand-in.
    /// </summary>
    /// <param name="url">The url of the destination</param>
    /// <returns><c>true</c> if it is</returns>
    private static bool IsRaidUrl(string url)
    {
        var scheme = new RelaxedUri(url).Scheme;
        return string.Equals(scheme, Raid0Backend.PROTOCOL_KEY, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, Raid5Backend.PROTOCOL_KEY, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks if a backend is one of the RAID backends
    /// </summary>
    /// <param name="backend">The backend</param>
    /// <returns><c>true</c> if it is</returns>
    private static bool IsRaid(IBackend backend)
        => backend is Raid0Backend or Raid5Backend;

    /// <summary>
    /// Gets the options that hold the destination urls. The urls hold the credentials of the
    /// destinations, so they are password options: the server encrypts them and leaves them
    /// out of an export without passwords.
    /// </summary>
    /// <param name="prefix">The prefix of the options</param>
    /// <returns>The options</returns>
    public static IEnumerable<ICommandLineArgument> GetOptions(string prefix)
        => Enumerable.Range(1, MAX_DESTINATIONS)
            .Select(i => new CommandLineArgument(prefix + i, CommandLineArgument.ArgumentType.Password, Strings.RaidDestinations.DestinationShort(i), Strings.RaidDestinations.DestinationLong(i)));

    /// <summary>
    /// Gets the DNS names of every destination
    /// </summary>
    /// <param name="destinations">The destinations</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The names, each once</returns>
    public static async Task<string[]> GetDNSNamesAsync(IEnumerable<IBackend> destinations, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var destination in destinations)
            names.AddRange(await destination.GetDNSNamesAsync(cancellationToken).ConfigureAwait(false) ?? []);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Creates the folder on each destination that does not have it
    /// </summary>
    /// <param name="destinations">The destinations</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public static async Task CreateFoldersAsync(IEnumerable<IBackend> destinations, CancellationToken cancellationToken)
    {
        foreach (var destination in destinations)
        {
            try
            {
                await using var entries = destination.ListAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                await entries.MoveNextAsync().ConfigureAwait(false);
            }
            catch (FolderMissingException)
            {
                await destination.CreateFolderAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stands in for a destination that could not be created, such as a folder without its
    /// marker file. The calls fail with the error, as for a destination that is away. A listing
    /// and a connection test try to create the destination again, so one that is back is used
    /// from the next listing on, which is also when the RAID finds the files on it.
    /// </summary>
    /// <param name="create">Creates the destination, or throws</param>
    /// <param name="error">Why the destination could not be created</param>
    private sealed class UnavailableDestination(Func<IBackend> create, Exception error) : IStreamingBackend
    {
        /// <summary>
        /// Guards the fields
        /// </summary>
        private readonly object m_lock = new();

        /// <summary>
        /// Why the destination could not be created the last time
        /// </summary>
        private ExceptionDispatchInfo m_error = ExceptionDispatchInfo.Capture(error);

        /// <summary>
        /// The destination, once it could be created
        /// </summary>
        private IBackend? m_destination;

        /// <summary>
        /// Whether this instance is disposed
        /// </summary>
        private bool m_disposed;

        /// <summary>
        /// Gets the destination, and tries to create it if that has failed so far
        /// </summary>
        /// <returns>The destination</returns>
        private IBackend Connect()
        {
            lock (m_lock)
            {
                ObjectDisposedException.ThrowIf(m_disposed, this);
                if (m_destination == null)
                {
                    try
                    {
                        m_destination = create();
                    }
                    catch (Exception ex)
                    {
                        m_error = ExceptionDispatchInfo.Capture(ex);
                        throw;
                    }
                }

                return m_destination;
            }
        }

        /// <summary>
        /// Gets the destination if it has been created, and fails with the last error if not.
        /// The files on a destination that came back are not known before the next listing,
        /// so only that looks for it again.
        /// </summary>
        /// <returns>The destination</returns>
        private IBackend Current()
        {
            lock (m_lock)
            {
                if (m_destination == null)
                    m_error.Throw();
                return m_destination;
            }
        }

        /// <inheritdoc/>
        public string DisplayName => "";

        /// <inheritdoc/>
        public string ProtocolKey => "";

        /// <inheritdoc/>
        public string Description => "";

        /// <inheritdoc/>
        public IList<ICommandLineArgument> SupportedCommands => [];

        /// <inheritdoc/>
        /// <remarks>The other destinations decide whether streams are used</remarks>
        public bool SupportsStreaming => true;

        /// <inheritdoc/>
        public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in Connect().ListAsync(cancellationToken).ConfigureAwait(false))
                yield return entry;
        }

        /// <inheritdoc/>
        public async Task PutAsync(string remotename, string filename, CancellationToken cancellationToken)
            => await Current().PutAsync(remotename, filename, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            var destination = Current();
            if (destination is IStreamingBackend { SupportsStreaming: true } streaming)
            {
                await streaming.PutAsync(remotename, stream, cancelToken).ConfigureAwait(false);
                return;
            }

            // Streams were promised before the destination was known
            using var file = new TempFile();
            await using (var target = File.Create(file.Name))
                await stream.CopyToAsync(target, cancelToken).ConfigureAwait(false);
            await destination.PutAsync(remotename, file.Name, cancelToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task GetAsync(string remotename, string filename, CancellationToken cancellationToken)
            => await Current().GetAsync(remotename, filename, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            var destination = Current();
            if (destination is IStreamingBackend { SupportsStreaming: true } streaming)
            {
                await streaming.GetAsync(remotename, stream, cancelToken).ConfigureAwait(false);
                return;
            }

            // Streams were promised before the destination was known
            using var file = new TempFile();
            await destination.GetAsync(remotename, file.Name, cancelToken).ConfigureAwait(false);
            await using var source = File.OpenRead(file.Name);
            await source.CopyToAsync(stream, cancelToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task DeleteAsync(string remotename, CancellationToken cancellationToken)
            => await Current().DeleteAsync(remotename, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task TestAsync(bool alsoWrite, CancellationToken cancellationToken)
            => await Connect().TestAsync(alsoWrite, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task CreateFolderAsync(CancellationToken cancellationToken)
            => await Current().CreateFolderAsync(cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
        {
            IBackend? destination;
            lock (m_lock)
                destination = m_destination;
            return destination == null ? [] : await destination.GetDNSNamesAsync(cancelToken).ConfigureAwait(false) ?? [];
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (m_lock)
            {
                m_disposed = true;
                m_destination?.Dispose();
                m_destination = null;
            }
        }
    }
}
