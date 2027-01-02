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
using Duplicati.Library.Utility;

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
    public const int MAX_DESTINATIONS = RaidDestinations.MAX_DESTINATIONS;

    /// <summary>
    /// The option of the file backend with the name of a file that must be in the destination
    /// </summary>
    private const string DESTINATION_MARKER_OPTION = "alternate-destination-marker";

    /// <summary>
    /// The start of the help ids of this backend
    /// </summary>
    private const string HELP_ID_PREFIX = "Raid0";

    /// <summary>
    /// The destinations, in the order of their numbers
    /// </summary>
    private readonly IBackend[] m_destinations;

    /// <summary>
    /// The name of the file that shows that a destination is there, for each destination that has one
    /// </summary>
    private readonly string?[] m_markers;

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
        m_markers = [];
    }

    /// <summary>
    /// Creates the backend and its destinations
    /// </summary>
    /// <param name="url">The url, which names the backend; a path in it is a folder inside each destination</param>
    /// <param name="options">The options, which hold the destination urls</param>
    public Raid0Backend(string url, Dictionary<string, string?> options)
    {
        // The engine points a backend without folders at a sub-folder by adding it to the url
        var folder = new RelaxedUri(url).HostAndPath;
        var urls = GetDestinationUrls(options).Select(x => RaidDestinations.AppendPath(x, folder)).ToList();
        m_destinations = RaidDestinations.Create(urls, options, DESTINATION_OPTION_PREFIX, HELP_ID_PREFIX);
        // A destination that does not have the option ignores it, and a file with that name is an ordinary file there
        m_markers = m_destinations.Select((x, i) => x.SupportedCommands.Any(o => o.Name == DESTINATION_MARKER_OPTION)
            ? new RelaxedUri(urls[i]).QueryParameters[DESTINATION_MARKER_OPTION] ?? options.GetValueOrDefault(DESTINATION_MARKER_OPTION)
            : null).ToArray();
    }

    /// <summary>
    /// Creates the backend on destinations the caller made
    /// </summary>
    /// <param name="destinations">The destinations; the backend disposes them</param>
    internal Raid0Backend(IEnumerable<IBackend> destinations)
    {
        m_destinations = destinations.ToArray();
        m_markers = new string?[m_destinations.Length];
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
        var urls = RaidDestinations.GetUrls(options, DESTINATION_OPTION_PREFIX, HELP_ID_PREFIX);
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
    public IList<ICommandLineArgument> SupportedCommands
        => RaidDestinations.GetOptions(DESTINATION_OPTION_PREFIX).ToList();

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

        // The same marker on several destinations is expected, but not a marker with the name of a file on another one
        foreach (var (name, found) in locations.Where(x => x.Value.Count > 1 && !x.Value.All(i => Utility.Utility.ClientFilenameStringComparer.Equals(m_markers[i], x.Key))))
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
            ?? throw new FileMissingException(Strings.RaidDestinations.FileNotFound(remotename));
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
    public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken)
        => RaidDestinations.GetDNSNamesAsync(m_destinations, cancelToken);

    /// <inheritdoc/>
    public async Task TestAsync(bool alsoWrite, CancellationToken cancellationToken)
    {
        foreach (var destination in m_destinations)
            await destination.TestAsync(alsoWrite, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Creates the folder on each destination that does not have it</remarks>
    public Task CreateFolderAsync(CancellationToken cancellationToken)
        => RaidDestinations.CreateFoldersAsync(m_destinations, cancellationToken);

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var destination in m_destinations)
            destination.Dispose();
    }
}
