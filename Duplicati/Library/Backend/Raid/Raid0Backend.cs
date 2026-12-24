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
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Duplicati.Library.Interface;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.Backend;

/// <summary>
/// A backend that spreads the remote files over two or more destinations (RAID 0, striping),
/// so their space adds up. Each file is stored on exactly one destination: a file that is
/// already on a destination stays there, and a new file goes to the destination its name
/// hashes to. The listing is the union of the destinations, and the backend remembers
/// where each file is. There is no redundancy, so every destination must be reachable.
/// </summary>
public sealed class Raid0Backend : IStreamingBackend
{
    /// <summary>
    /// The log tag for this backend
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<Raid0Backend>();

    /// <summary>
    /// The protocol key of this backend
    /// </summary>
    public const string PROTOCOL_KEY = "raid0";

    /// <summary>
    /// The prefix of the options that hold the destination urls, followed by the number of the destination
    /// </summary>
    public const string DESTINATION_OPTION_PREFIX = "raid0-destination-";

    /// <summary>
    /// The number of destinations that can be given
    /// </summary>
    public const int MAX_DESTINATIONS = 10;

    /// <summary>
    /// The option that appends a suffix to the remote names. The backend loader applies it
    /// around this backend, so the destinations must not apply it again.
    /// </summary>
    private const string REMOTE_FILENAME_SUFFIX_OPTION = "remote-filename-suffix";

    /// <summary>
    /// The destinations, in the order of their numbers
    /// </summary>
    private readonly IBackend[] m_destinations;

    /// <summary>
    /// Guards <see cref="m_locations"/>
    /// </summary>
    private readonly object m_lock = new();

    /// <summary>
    /// The destinations each remote file is on, by name, or <c>null</c> before the first listing
    /// </summary>
    private Dictionary<string, List<int>>? m_locations;

    /// <summary>
    /// Creates an instance that only describes the backend
    /// </summary>
    public Raid0Backend()
    {
        m_destinations = [];
    }

    /// <summary>
    /// Creates the backend and its destinations
    /// </summary>
    /// <param name="url">The url, which only names the backend</param>
    /// <param name="options">The options, which hold the destination urls</param>
    public Raid0Backend(string url, Dictionary<string, string?> options)
    {
        var urls = GetDestinationUrls(options);

        // The destinations get the other options, as a single destination would
        var shared = new Dictionary<string, string?>(options);
        foreach (var key in shared.Keys.Where(x => x.StartsWith(DESTINATION_OPTION_PREFIX, StringComparison.OrdinalIgnoreCase)).ToList())
            shared.Remove(key);
        shared.Remove(REMOTE_FILENAME_SUFFIX_OPTION);

        var destinations = new List<IBackend>();
        try
        {
            for (var i = 0; i < urls.Count; i++)
            {
                var destination = BackendFactory.Create(urls[i], new Dictionary<string, string?>(shared))
                    ?? throw new UserInformationException(Strings.Raid0Backend.UnsupportedDestination(i + 1), "Raid0UnsupportedDestination");
                destinations.Add(destination);
                if (destination is Raid0Backend || destination is IWrappingBackend { WrappedBackend: Raid0Backend })
                    throw new UserInformationException(Strings.Raid0Backend.NestedDestination(i + 1), "Raid0NestedDestination");
            }
        }
        catch
        {
            foreach (var destination in destinations)
                destination.Dispose();
            throw;
        }

        m_destinations = destinations.ToArray();
    }

    /// <summary>
    /// Creates the backend on destinations the caller made
    /// </summary>
    /// <param name="destinations">The destinations; the backend disposes them</param>
    internal Raid0Backend(IEnumerable<IBackend> destinations)
    {
        m_destinations = destinations.ToArray();
        if (m_destinations.Length < 2)
            throw new UserInformationException(Strings.Raid0Backend.TooFewDestinations(DESTINATION_OPTION_PREFIX + 1), "Raid0TooFewDestinations");
    }

    /// <summary>
    /// Reads the destination urls from the options, numbered from one without gaps
    /// </summary>
    /// <param name="options">The options</param>
    /// <returns>The urls, in the order of their numbers</returns>
    internal static List<string> GetDestinationUrls(IReadOnlyDictionary<string, string?> options)
    {
        var urls = new List<string>();
        string? missing = null;
        for (var i = 1; i <= MAX_DESTINATIONS; i++)
        {
            var name = DESTINATION_OPTION_PREFIX + i;
            options.TryGetValue(name, out var value);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing ??= name;
                continue;
            }

            if (missing != null)
                throw new UserInformationException(Strings.Raid0Backend.DestinationGap(missing, name), "Raid0DestinationGap");
            urls.Add(value);
        }

        if (urls.Count < 2)
            throw new UserInformationException(Strings.Raid0Backend.TooFewDestinations(DESTINATION_OPTION_PREFIX + 1), "Raid0TooFewDestinations");
        return urls;
    }

    /// <summary>
    /// Gets the destination a new file goes to: the name is hashed, so the files spread evenly
    /// and the same name always goes to the same destination
    /// </summary>
    /// <param name="name">The remote name</param>
    /// <param name="count">The number of destinations</param>
    /// <returns>The index of the destination</returns>
    internal static int GetPlacement(string name, int count)
        => (int)(BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name))) % (uint)count);

    /// <inheritdoc/>
    public string DisplayName => Strings.Raid0Backend.DisplayName;

    /// <inheritdoc/>
    public string ProtocolKey => PROTOCOL_KEY;

    /// <inheritdoc/>
    public string Description => Strings.Raid0Backend.Description(DESTINATION_OPTION_PREFIX + 1, MAX_DESTINATIONS);

    /// <inheritdoc/>
    /// <remarks>
    /// The urls hold the credentials of the destinations, so they are password options:
    /// the server encrypts them and leaves them out of an export without passwords.
    /// </remarks>
    public IList<ICommandLineArgument> SupportedCommands
        => Enumerable.Range(1, MAX_DESTINATIONS)
            .Select(i => (ICommandLineArgument)new CommandLineArgument(DESTINATION_OPTION_PREFIX + i, CommandLineArgument.ArgumentType.Password, Strings.Raid0Backend.DestinationShort(i), Strings.Raid0Backend.DestinationLong(i)))
            .ToList();

    /// <inheritdoc/>
    public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var entry in await ListAllAsync(cancellationToken).ConfigureAwait(false))
            yield return entry;
    }

    /// <summary>
    /// Lists every destination and records where each file is. A destination that cannot be
    /// listed fails the listing, as the files on it would otherwise look deleted.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The entries, with each name once</returns>
    private async Task<List<IFileEntry>> ListAllAsync(CancellationToken cancellationToken)
    {
        var locations = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var entries = new List<IFileEntry>();
        var folders = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < m_destinations.Length; i++)
        {
            await foreach (var entry in m_destinations[i].ListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (entry.IsFolder)
                {
                    if (folders.Add(entry.Name))
                        entries.Add(entry);
                    continue;
                }

                if (locations.TryGetValue(entry.Name, out var found))
                {
                    found.Add(i);
                    continue;
                }

                locations[entry.Name] = [i];
                entries.Add(entry);
            }
        }

        foreach (var (name, found) in locations.Where(x => x.Value.Count > 1))
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid0FileOnSeveralDestinations", null, Strings.Raid0Backend.FileOnSeveralDestinations(name, string.Join(", ", found.Select(x => x + 1))));

        lock (m_lock)
            m_locations = locations;
        return entries;
    }

    /// <summary>
    /// Gets the destinations a file is on, as far as this instance knows
    /// </summary>
    /// <param name="remotename">The remote name</param>
    /// <returns>The destinations, or <c>null</c> if the file is not known</returns>
    private List<int>? GetKnownLocations(string remotename)
    {
        lock (m_lock)
            return m_locations != null && m_locations.TryGetValue(remotename, out var found) ? [.. found] : null;
    }

    /// <summary>
    /// Gets the destinations a file is on, listing the destinations if this instance does not
    /// know the file. Another instance may have uploaded it since the last listing.
    /// </summary>
    /// <param name="remotename">The remote name</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The destinations</returns>
    /// <exception cref="FileMissingException">The file is on no destination</exception>
    private async Task<List<int>> FindAsync(string remotename, CancellationToken cancellationToken)
    {
        var found = GetKnownLocations(remotename);
        if (found != null)
            return found;

        await ListAllAsync(cancellationToken).ConfigureAwait(false);
        return GetKnownLocations(remotename)
            ?? throw new FileMissingException(Strings.Raid0Backend.FileNotFound(remotename));
    }

    /// <inheritdoc/>
    /// <remarks>A file can go to any destination, so all of them must support it</remarks>
    public bool SupportsStreaming => m_destinations.All(x => x is IStreamingBackend { SupportsStreaming: true });

    /// <inheritdoc/>
    public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken)
        => PutAsync(remotename, destination => destination.PutAsync(remotename, filename, cancellationToken));

    /// <inheritdoc/>
    public Task PutAsync(string remotename, Stream stream, CancellationToken cancellationToken)
        => PutAsync(remotename, destination => ((IStreamingBackend)destination).PutAsync(remotename, stream, cancellationToken));

    /// <summary>
    /// Uploads a file to its destination and records it
    /// </summary>
    /// <param name="remotename">The remote name</param>
    /// <param name="upload">Uploads the file to a destination</param>
    private async Task PutAsync(string remotename, Func<IBackend, Task> upload)
    {
        // A file that is already on a destination is replaced there, so it is never on two
        var known = GetKnownLocations(remotename);
        var destination = known?.First() ?? GetPlacement(remotename, m_destinations.Length);
        await upload(m_destinations[destination]).ConfigureAwait(false);

        lock (m_lock)
            if (m_locations != null && !m_locations.ContainsKey(remotename))
                m_locations[remotename] = [destination];
    }

    /// <inheritdoc/>
    public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken)
        => GetAsync(remotename, destination => destination.GetAsync(remotename, filename, cancellationToken), cancellationToken);

    /// <inheritdoc/>
    public Task GetAsync(string remotename, Stream stream, CancellationToken cancellationToken)
        => GetAsync(remotename, destination => ((IStreamingBackend)destination).GetAsync(remotename, stream, cancellationToken), cancellationToken);

    /// <summary>
    /// Downloads a file from the destination it is on. Another destination is only tried when
    /// the first one does not have the file, so nothing was written before the second download.
    /// </summary>
    /// <param name="remotename">The remote name</param>
    /// <param name="download">Downloads the file from a destination</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task GetAsync(string remotename, Func<IBackend, Task> download, CancellationToken cancellationToken)
    {
        var known = GetKnownLocations(remotename);
        if (known != null)
        {
            await download(m_destinations[known.First()]).ConfigureAwait(false);
            return;
        }

        // A file this instance has not seen, such as one another instance just uploaded,
        // is most likely where its name places it
        var placed = GetPlacement(remotename, m_destinations.Length);
        try
        {
            await download(m_destinations[placed]).ConfigureAwait(false);
            return;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            var found = await FindAsync(remotename, cancellationToken).ConfigureAwait(false);
            if (found.Contains(placed))
                throw;
            await download(m_destinations[found.First()]).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string remotename, CancellationToken cancellationToken)
    {
        foreach (var destination in await FindAsync(remotename, cancellationToken).ConfigureAwait(false))
            await m_destinations[destination].DeleteAsync(remotename, cancellationToken).ConfigureAwait(false);

        lock (m_lock)
            m_locations?.Remove(remotename);
    }

    /// <inheritdoc/>
    public async Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
    {
        var names = new List<string>();
        foreach (var destination in m_destinations)
            names.AddRange(await destination.GetDNSNamesAsync(cancelToken).ConfigureAwait(false) ?? []);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <inheritdoc/>
    public async Task TestAsync(bool alsoWrite, CancellationToken cancellationToken)
    {
        foreach (var destination in m_destinations)
            await destination.TestAsync(alsoWrite, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Creates the folder on each destination that does not have it</remarks>
    public async Task CreateFolderAsync(CancellationToken cancellationToken)
    {
        foreach (var destination in m_destinations)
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

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var destination in m_destinations)
            destination.Dispose();
    }
}
