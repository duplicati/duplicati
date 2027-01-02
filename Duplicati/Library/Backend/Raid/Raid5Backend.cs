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
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Backend;

/// <summary>
/// A backend that spreads each remote file over three or more destinations with parity
/// (RAID 5), so everything can be read when one destination is lost. A file is stored as one
/// part on each destination, see <see cref="Raid5Parts"/>, and the name of a part holds the
/// name and the size of the file, so a listing does not download anything.
/// Reading works with one destination missing; writing and deleting need all of them, as a
/// new file would otherwise have no redundancy.
/// </summary>
public sealed class Raid5Backend : IStreamWrappingBackend
{
    /// <summary>
    /// The log tag for this backend
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<Raid5Backend>();

    /// <summary>
    /// The protocol key of this backend
    /// </summary>
    public const string PROTOCOL_KEY = "raid5";

    /// <summary>
    /// The prefix of the options for this backend only
    /// </summary>
    private const string OPTION_PREFIX = "raid5-";

    /// <summary>
    /// The prefix of the options that hold the destination urls, followed by the number of the destination
    /// </summary>
    public const string DESTINATION_OPTION_PREFIX = OPTION_PREFIX + "destination-";

    /// <summary>
    /// The option that uploads the missing parts, and replaces the damaged ones that are read
    /// </summary>
    public const string REBUILD_OPTION = OPTION_PREFIX + "rebuild";

    /// <summary>
    /// The names of the option of an operation that must not change anything
    /// </summary>
    private static readonly string[] DRY_RUN_OPTIONS = ["dry-run", "dryrun"];

    /// <summary>
    /// How long the parts of a failed upload are removed for; the upload may have failed
    /// because the operation was cancelled, so this does not use its token
    /// </summary>
    private static readonly TimeSpan FAILED_UPLOAD_CLEANUP_TIMEOUT = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The number of destinations that can be given
    /// </summary>
    public const int MAX_DESTINATIONS = RaidDestinations.MAX_DESTINATIONS;

    /// <summary>
    /// The lowest number of destinations; with two, the parity would be a plain copy
    /// </summary>
    public const int MIN_DESTINATIONS = 3;

    /// <summary>
    /// The start of the help ids of this backend
    /// </summary>
    private const string HELP_ID_PREFIX = "Raid5";

    /// <summary>
    /// One part of a file, on a destination
    /// </summary>
    /// <param name="Destination">The index of the destination</param>
    /// <param name="RemoteName">The name on the destination</param>
    /// <param name="Name">The parsed name</param>
    /// <param name="HasRightLength">Whether the part was uploaded completely, as far as its length tells</param>
    /// <param name="LastModification">When the part was written</param>
    /// <param name="IsArchived">Whether the part must be brought back from an archive first</param>
    private sealed record Part(int Destination, string RemoteName, Raid5PartName Name, bool HasRightLength, DateTime LastModification, bool IsArchived);

    /// <summary>
    /// The parts of one upload of a file
    /// </summary>
    /// <param name="Name">The name of the file and what the parts have in common</param>
    /// <param name="Parts">The usable parts, by their index</param>
    private sealed record StoredFile(Raid5PartName Name, IReadOnlyDictionary<int, Part> Parts)
    {
        /// <summary>
        /// The length of the content of each part
        /// </summary>
        public long ContentLength => Raid5Parts.GetContentLength(Name.Size, Name.Count);

        /// <summary>
        /// Whether there are enough parts to read the file
        /// </summary>
        public bool IsReadable => Parts.Count >= Name.Count - 1;

        /// <summary>
        /// Whether every part is there
        /// </summary>
        public bool IsComplete => Parts.Count == Name.Count;
    }

    /// <summary>
    /// The last value given out by <see cref="GetNextGeneration"/>
    /// </summary>
    private static long _lastGeneration;

    /// <summary>
    /// The destinations, in the order of their numbers
    /// </summary>
    private readonly IBackend[] m_destinations;

    /// <summary>
    /// Whether a listing uploads the missing parts, and a read replaces a damaged one
    /// </summary>
    private readonly bool m_rebuild;

    /// <summary>
    /// Guards <see cref="m_files"/> and <see cref="m_unavailable"/>
    /// </summary>
    private readonly object m_lock = new();

    /// <summary>
    /// All parts of each remote file, by the name of the file, or <c>null</c> before the first
    /// listing. This includes parts of earlier uploads that were not removed.
    /// </summary>
    private Dictionary<string, List<Part>>? m_files;

    /// <summary>
    /// The destination that could not be listed, and why
    /// </summary>
    private (int Destination, Exception Error)? m_unavailable;

    /// <summary>
    /// Creates an instance that only describes the backend
    /// </summary>
    public Raid5Backend()
    {
        m_destinations = [];
    }

    /// <summary>
    /// Creates the backend and its destinations
    /// </summary>
    /// <param name="url">The url, which names the backend; a path in it is a folder inside each destination</param>
    /// <param name="options">The options, which hold the destination urls</param>
    public Raid5Backend(string url, Dictionary<string, string?> options)
    {
        m_rebuild = Utility.Utility.ParseBoolOption(options, REBUILD_OPTION) && !DRY_RUN_OPTIONS.Any(x => Utility.Utility.ParseBoolOption(options, x));

        // The engine points a backend without folders at a sub-folder by adding it to the url
        var folder = new RelaxedUri(url).HostAndPath;
        var urls = GetDestinationUrls(options).Select(x => RaidDestinations.AppendPath(x, folder)).ToList();
        // Some backends already fail here when the destination is away
        m_destinations = RaidDestinations.Create(urls, options, OPTION_PREFIX, HELP_ID_PREFIX, allowUnavailable: true);
    }

    /// <summary>
    /// Creates the backend on destinations the caller made
    /// </summary>
    /// <param name="destinations">The destinations; the backend disposes them</param>
    /// <param name="rebuild">Whether a listing uploads the missing parts</param>
    internal Raid5Backend(IEnumerable<IBackend> destinations, bool rebuild = false)
    {
        m_destinations = destinations.ToArray();
        m_rebuild = rebuild;
    }

    /// <summary>
    /// Reads the destination urls from the options, numbered from one without gaps
    /// </summary>
    /// <param name="options">The options</param>
    /// <returns>The urls, in the order of their numbers</returns>
    internal static List<string> GetDestinationUrls(IReadOnlyDictionary<string, string?> options)
    {
        var urls = RaidDestinations.GetUrls(options, DESTINATION_OPTION_PREFIX, HELP_ID_PREFIX);
        if (urls.Count < MIN_DESTINATIONS)
            throw new UserInformationException(Strings.Raid5Backend.TooFewDestinations(DESTINATION_OPTION_PREFIX + 1, MIN_DESTINATIONS), HELP_ID_PREFIX + "TooFewDestinations");
        return urls;
    }

    /// <summary>
    /// Gets the destination a part of a new file goes to. The parts are shifted by the hash of
    /// the name, so the parity, which is not read normally, is spread over the destinations.
    /// </summary>
    /// <param name="name">The remote name of the file</param>
    /// <param name="index">The index of the part</param>
    /// <param name="count">The number of destinations</param>
    /// <returns>The index of the destination</returns>
    internal static int GetPlacement(string name, int index, int count)
        => (int)((BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name))) % (uint)count + (uint)index) % (uint)count);

    /// <summary>
    /// Gets a number that is higher than any given out before by this process, and higher
    /// than the uploads of the same name that are known. The clock alone does not give that:
    /// it can be set back, and an earlier upload can come from another machine.
    /// </summary>
    /// <param name="highestKnown">The highest number of the known uploads of the name, or zero</param>
    /// <returns>The number</returns>
    private static long GetNextGeneration(long highestKnown)
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastGeneration);
            var next = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref _lastGeneration, next, last) == last)
                return Math.Max(next, highestKnown == long.MaxValue ? highestKnown : highestKnown + 1);
        }
    }

    /// <inheritdoc/>
    public string DisplayName => Strings.Raid5Backend.DisplayName;

    /// <inheritdoc/>
    public string ProtocolKey => PROTOCOL_KEY;

    /// <inheritdoc/>
    public string Description => Strings.Raid5Backend.Description(DESTINATION_OPTION_PREFIX + 1, MIN_DESTINATIONS, MAX_DESTINATIONS);

    /// <inheritdoc/>
    public IList<ICommandLineArgument> SupportedCommands
        => RaidDestinations.GetOptions(DESTINATION_OPTION_PREFIX)
            .Append(new CommandLineArgument(REBUILD_OPTION, CommandLineArgument.ArgumentType.Boolean, Strings.Raid5Backend.RebuildShort, Strings.Raid5Backend.RebuildLong, "false"))
            .ToList();

    /// <summary>
    /// Finds the upload to use among all parts of a file: the newest one that can be read, or
    /// the newest one if none can. The upload of a file replaces the parts of an earlier one,
    /// but an interrupted upload leaves both.
    /// </summary>
    /// <param name="parts">The parts, at least one</param>
    /// <returns>The upload</returns>
    private static StoredFile Select(IEnumerable<Part> parts)
        => parts
            .GroupBy(x => x.Name with { Index = 0 })
            .Select(x => new StoredFile(x.Key, x.Where(y => y.HasRightLength).GroupBy(y => y.Name.Index).ToDictionary(y => y.Key, y => y.First())))
            .OrderByDescending(x => x.IsReadable)
            .ThenByDescending(x => x.Name.Generation)
            .First();

    /// <summary>
    /// Lists the parts on one destination
    /// </summary>
    /// <param name="destination">The index of the destination</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The parts</returns>
    private async Task<List<Part>> ListDestinationAsync(int destination, CancellationToken cancellationToken)
    {
        var parts = new List<Part>();
        await foreach (var entry in m_destinations[destination].ListAsync(cancellationToken).ConfigureAwait(false))
            if (!entry.IsFolder && Raid5PartName.Parse(entry.Name) is Raid5PartName name)
                parts.Add(new Part(destination, entry.Name, name,
                    entry.IsArchived || entry.Size < 0 || entry.Size == Raid5Parts.GetContentLength(name.Size, name.Count) + Raid5Parts.HASH_LENGTH,
                    entry.LastModification, entry.IsArchived));
        return parts;
    }

    /// <summary>
    /// Lists every destination and records where the parts are. One destination may fail;
    /// with two, no file could be read and all of them would look damaged.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>All parts of each file, and the destination that failed</returns>
    private async Task<(Dictionary<string, List<Part>> Files, (int Destination, Exception Error)? Unavailable)> ListAllAsync(CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(m_destinations.Select(async (_, i) =>
        {
            try
            {
                return (Parts: await ListDestinationAsync(i, cancellationToken).ConfigureAwait(false), Error: (ExceptionDispatchInfo?)null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return (Parts: new List<Part>(), Error: ExceptionDispatchInfo.Capture(ex));
            }
        })).ConfigureAwait(false);

        // Without any file there is nothing to read, and the folder may just not be created yet
        var failed = Enumerable.Range(0, results.Length).Where(x => results[x].Error != null).ToList();
        // The caller creates the folders on a missing folder, which must not hide another error.
        if (failed.Count > 1 || failed.Count == 1 && results.All(x => x.Parts.Count == 0))
            results[failed.OrderBy(x => results[x].Error!.SourceException is FolderMissingException).First()].Error!.Throw();

        var files = results.SelectMany(x => x.Parts).GroupBy(x => x.Name.Name, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);
        (int, Exception)? unavailable = failed.Count == 0 ? null : (failed.First(), results[failed.First()].Error!.SourceException);
        lock (m_lock)
        {
            m_files = files;
            m_unavailable = unavailable;

            // The caller gets a copy, as the recorded one changes with each upload and delete
            return (files.ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.Ordinal), unavailable);
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<IFileEntry> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (parts, unavailable) = await ListAllAsync(cancellationToken).ConfigureAwait(false);
        if (m_rebuild && unavailable is { Error: FolderMissingException } missing)
        {
            // The destination was replaced with a new one, which has no folder yet
            await m_destinations[missing.Destination].CreateFolderAsync(cancellationToken).ConfigureAwait(false);
            (parts, unavailable) = await ListAllAsync(cancellationToken).ConfigureAwait(false);
        }

        var files = parts.Values.Select(Select).ToList();
        var incomplete = files.Where(x => !x.IsReadable).ToList();
        var degraded = files.Where(x => x.IsReadable && !x.IsComplete).ToList();

        if (unavailable is { } u)
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5DestinationUnavailable", u.Error, Strings.Raid5Backend.DestinationUnavailable(u.Destination + 1, u.Error.Message));
        else if (degraded.Count > 0 && m_rebuild)
            await RebuildAsync(degraded, cancellationToken).ConfigureAwait(false);
        else if (degraded.Count > 0)
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5PartsMissing", null, Strings.Raid5Backend.PartsMissing(degraded.Count, REBUILD_OPTION));

        if (incomplete.Count > 0)
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5FilesIncomplete", null, Strings.Raid5Backend.FilesIncomplete(incomplete.Count, incomplete[0].Name.Name));

        foreach (var file in files)
            yield return new FileEntry(
                file.Name.Name,
                GetListedSize(file),
                default,
                file.Parts.Values.Select(x => x.LastModification).DefaultIfEmpty().Max(),
                isArchived: file.Parts.Values.Any(x => x.IsArchived));
    }

    /// <summary>
    /// Gets the size to show for a file. A file that cannot be read is shown with the size of
    /// what is left of it, never the full size, as an interrupted upload that is listed with
    /// the full size is taken for a finished one.
    /// </summary>
    /// <param name="file">The file</param>
    /// <returns>The size</returns>
    private static long GetListedSize(StoredFile file)
        => file.IsReadable
            ? file.Name.Size
            : file.Name.Size == 0 ? 1 : Math.Min(file.Name.Size - 1, file.Parts.Count * file.ContentLength);

    /// <summary>
    /// Uploads the missing part of each file to a destination that has no part of it. A file
    /// that fails is reported and left as it is, since it can still be read.
    /// </summary>
    /// <param name="files">The files with one part missing</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task RebuildAsync(IReadOnlyCollection<StoredFile> files, CancellationToken cancellationToken)
    {
        var rebuilt = 0;
        foreach (var file in files)
        {
            var index = Enumerable.Range(0, file.Name.Count).First(x => !file.Parts.ContainsKey(x));
            var used = file.Parts.Values.Select(x => x.Destination).ToHashSet();
            var destination = Enumerable.Range(0, m_destinations.Length)
                .Select(x => GetPlacement(file.Name.Name, index + x, m_destinations.Length))
                .Where(x => !used.Contains(x))
                .Select(x => (int?)x)
                .FirstOrDefault();

            try
            {
                if (destination == null)
                    throw new UserInformationException(Strings.Raid5Backend.NoDestinationForPart(file.Name.Count), HELP_ID_PREFIX + "NoDestinationForPart");

                using var downloads = await DownloadPartsAsync(file, null, cancellationToken).ConfigureAwait(false);
                using var part = new TempFile();
                await Raid5Parts.RebuildAsync(downloads.Files.Values.Select(x => x.Name).ToList(), file.ContentLength, part.Name, cancellationToken).ConfigureAwait(false);
                await UploadPartAsync(destination.Value, file.Name with { Index = index }, part.Name, null, cancellationToken).ConfigureAwait(false);
                rebuilt++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "Raid5RebuildFailed", ex, Strings.Raid5Backend.RebuildFailed(file.Name.Name, ex.Message));
            }
        }

        Logging.Log.WriteInformationMessage(LOGTAG, "Raid5Rebuilt", Strings.Raid5Backend.Rebuilt(rebuilt, files.Count));
    }

    /// <summary>
    /// Uploads one part and records it
    /// </summary>
    /// <param name="destination">The index of the destination</param>
    /// <param name="name">The name of the part</param>
    /// <param name="path">The path of the part</param>
    /// <param name="wrapStream">Wraps the stream of the upload, or <c>null</c> to upload without a stream</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The part</returns>
    private async Task<Part> UploadPartAsync(int destination, Raid5PartName name, string path, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        var remotename = name.ToString();
        if (wrapStream == null)
            await m_destinations[destination].PutAsync(remotename, path, cancellationToken).ConfigureAwait(false);
        else
        {
            await using var file = File.OpenRead(path);
            await using var stream = wrapStream(file);
            await ((IStreamingBackend)m_destinations[destination]).PutAsync(remotename, stream, cancellationToken).ConfigureAwait(false);
        }

        var part = new Part(destination, remotename, name, true, DateTime.UtcNow, false);
        lock (m_lock)
            if (m_files != null)
            {
                if (!m_files.TryGetValue(name.Name, out var parts))
                    m_files[name.Name] = parts = [];
                parts.RemoveAll(x => x.Destination == destination && x.RemoteName == remotename);
                parts.Add(part);
            }

        return part;
    }

    /// <summary>
    /// Gets all parts of a file, as far as this instance knows
    /// </summary>
    /// <param name="remotename">The remote name of the file</param>
    /// <returns>The parts, or <c>null</c> if the file is not known</returns>
    private List<Part>? GetKnownParts(string remotename)
    {
        lock (m_lock)
            return m_files != null && m_files.TryGetValue(remotename, out var parts) ? [.. parts] : null;
    }

    /// <summary>
    /// Gets all parts of a file, listing the destinations if this instance does not know the
    /// file. Another instance may have uploaded it since the last listing.
    /// </summary>
    /// <param name="remotename">The remote name of the file</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The parts, at least one</returns>
    /// <exception cref="FileMissingException">There is no part of the file</exception>
    private async Task<List<Part>> FindAsync(string remotename, CancellationToken cancellationToken)
    {
        var known = GetKnownParts(remotename);
        if (known != null)
            return known;

        return (await ListAllAsync(cancellationToken).ConfigureAwait(false)).Files.GetValueOrDefault(remotename)
            ?? throw new FileMissingException(Strings.RaidDestinations.FileNotFound(remotename));
    }

    /// <summary>
    /// Runs one action for each item at the same time, and throws the first failure
    /// </summary>
    /// <param name="items">The items</param>
    /// <param name="action">The action</param>
    /// <param name="stopOnFailure">Whether the first failure stops the other actions</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private static async Task ForEachAsync<T>(IEnumerable<T> items, Func<T, CancellationToken, Task> action, bool stopOnFailure, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ExceptionDispatchInfo? first = null;
        await Task.WhenAll(items.Select(async item =>
        {
            try
            {
                await action(item, stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref first, ExceptionDispatchInfo.Capture(ex), null) == null && stopOnFailure)
                    stop.Cancel();
            }
        })).ConfigureAwait(false);
        first?.Throw();
    }

    /// <inheritdoc/>
    /// <remarks>A file has a part on every destination, so all of them must support streams</remarks>
    public bool SupportsStreamWrapping => m_destinations.All(x => x is IStreamingBackend { SupportsStreaming: true });

    /// <inheritdoc/>
    public Task PutAsync(string remotename, string filename, CancellationToken cancellationToken)
        => PutPartsAsync(remotename, filename, null, cancellationToken);

    /// <inheritdoc/>
    public Task PutAsync(string remotename, string filename, Func<Stream, Stream> wrapStream, CancellationToken cancellationToken)
        => PutPartsAsync(remotename, filename, wrapStream, cancellationToken);

    /// <summary>
    /// Uploads the parts of a file, and removes those of its earlier uploads
    /// </summary>
    /// <param name="remotename">The remote name of the file</param>
    /// <param name="filename">The path of the file</param>
    /// <param name="wrapStream">Wraps the stream of each upload, or <c>null</c> to upload without streams</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task PutPartsAsync(string remotename, string filename, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        // The earlier uploads of the name must be known: the new one has to count as newer, and
        // their parts are removed. An instance that has not listed knows none of them, and
        // one that listed without a destination does not know the parts on it.
        bool listed;
        lock (m_lock)
            listed = m_files != null && m_unavailable == null;
        if (!listed)
            await ListAllAsync(cancellationToken).ConfigureAwait(false);

        var count = m_destinations.Length;
        var earlier = GetKnownParts(remotename) ?? [];
        var parts = new List<TempFile>();
        try
        {
            for (var i = 0; i < count; i++)
                parts.Add(new TempFile());

            var size = await Raid5Parts.SplitAsync(filename, parts.Select(x => x.Name).ToList(), cancellationToken).ConfigureAwait(false);
            var name = new Raid5PartName(remotename, 0, count, size, GetNextGeneration(earlier.Select(x => x.Name.Generation).DefaultIfEmpty(0).Max()));
            var uploaded = new ConcurrentBag<Part>();
            try
            {
                await ForEachAsync(
                    Enumerable.Range(0, count),
                    async (i, token) => uploaded.Add(await UploadPartAsync(GetPlacement(remotename, i, count), name with { Index = i }, parts[i].Name, wrapStream, token).ConfigureAwait(false)),
                    true,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // With one part missing the file can be read, so the next listing would take
                // the upload for a finished one, and the file would stay without redundancy.
                // That is also so when the upload was cancelled.
                await RemoveFailedUploadAsync(name, uploaded).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            foreach (var part in parts)
                part.Dispose();
        }

        // The new upload is used from here on, so a leftover of the earlier one does no harm
        await TryDeletePartsAsync(earlier, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes every part of an upload that failed, also a part that was stored although its
    /// upload reported a failure. What cannot be removed is only reported.
    /// </summary>
    /// <param name="name">The name of the parts of the upload</param>
    /// <param name="uploaded">The parts that were uploaded</param>
    private async Task RemoveFailedUploadAsync(Raid5PartName name, IReadOnlyCollection<Part> uploaded)
    {
        using var timeout = new CancellationTokenSource(FAILED_UPLOAD_CLEANUP_TIMEOUT);
        try
        {
            await TryDeletePartsAsync(uploaded, timeout.Token).ConfigureAwait(false);

            var done = uploaded.Select(x => x.Name.Index).ToHashSet();
            foreach (var index in Enumerable.Range(0, name.Count).Where(x => !done.Contains(x)))
            {
                var part = name with { Index = index };
                try
                {
                    await m_destinations[GetPlacement(name.Name, index, name.Count)].DeleteAsync(part.ToString(), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!timeout.IsCancellationRequested)
                {
                    // The usual case: the part was not stored, so there is nothing to delete
                    Logging.Log.WriteVerboseMessage(LOGTAG, "Raid5FailedPartNotDeleted", ex, "The part {0} of the failed upload was not deleted: {1}", part, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5RemoveFailedUploadFailed", ex, Strings.Raid5Backend.RemoveFailedUploadFailed(name.Name, ex.Message));
        }
    }

    /// <summary>
    /// Deletes parts that are not needed. One that cannot be deleted is only reported.
    /// </summary>
    /// <param name="parts">The parts</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task TryDeletePartsAsync(IEnumerable<Part> parts, CancellationToken cancellationToken)
    {
        foreach (var part in parts)
        {
            try
            {
                await DeletePartAsync(part, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "Raid5DeletePartFailed", ex, Strings.Raid5Backend.DeletePartFailed(part.RemoteName, part.Destination + 1, ex.Message));
            }
        }
    }

    /// <summary>
    /// The downloaded parts of a file, which are removed when this is disposed
    /// </summary>
    private sealed class DownloadedParts : IDisposable
    {
        /// <summary>
        /// The good parts, by their index
        /// </summary>
        public SortedDictionary<int, TempFile> Files { get; } = [];

        /// <summary>
        /// A part that was downloaded and is damaged. The file cannot be read with two of them.
        /// </summary>
        public Part? Damaged { get; set; }

        /// <inheritdoc/>
        public void Dispose()
        {
            foreach (var file in Files.Values)
                file.Dispose();
        }
    }

    /// <summary>
    /// Downloads enough parts to calculate the whole file. The data parts are used if they are
    /// all there; a part that cannot be downloaded or is damaged is replaced by the parity.
    /// </summary>
    /// <param name="file">The file</param>
    /// <param name="wrapStream">Wraps the stream of each download, or <c>null</c> to download without streams</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>One part less than the file has</returns>
    private async Task<DownloadedParts> DownloadPartsAsync(StoredFile file, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        var result = new DownloadedParts();
        try
        {
            if (!file.IsReadable)
                throw new FileMissingException(Strings.Raid5Backend.TooFewParts(file.Name.Name, file.Parts.Count, file.Name.Count - 1));

            var waiting = new Queue<Part>(file.Parts.OrderBy(x => x.Key).Select(x => x.Value));
            Exception? error = null;
            while (result.Files.Count < file.Name.Count - 1)
            {
                var needed = file.Name.Count - 1 - result.Files.Count;
                if (waiting.Count < needed)
                    ExceptionDispatchInfo.Throw(error!);

                var batch = Enumerable.Range(0, needed).Select(_ => waiting.Dequeue()).ToList();
                var errors = await Task.WhenAll(batch.Select(x => DownloadPartAsync(file, x, result, wrapStream, cancellationToken))).ConfigureAwait(false);
                error = errors.FirstOrDefault(x => x != null) ?? error;
            }

            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Downloads one part and checks it
    /// </summary>
    /// <param name="file">The file</param>
    /// <param name="part">The part</param>
    /// <param name="target">Gets the part if it is good</param>
    /// <param name="wrapStream">Wraps the stream of the download, or <c>null</c> to download without a stream</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>Why the part cannot be used, or <c>null</c> if it can</returns>
    private async Task<Exception?> DownloadPartAsync(StoredFile file, Part part, DownloadedParts target, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        var download = new TempFile();
        try
        {
            if (wrapStream == null)
                await m_destinations[part.Destination].GetAsync(part.RemoteName, download.Name, cancellationToken).ConfigureAwait(false);
            else
            {
                await using var output = File.Create(download.Name);
                await using var stream = wrapStream(output);
                await ((IStreamingBackend)m_destinations[part.Destination]).GetAsync(part.RemoteName, stream, cancellationToken).ConfigureAwait(false);
            }

            if (!await Raid5Parts.IsGoodAsync(download.Name, file.ContentLength, cancellationToken).ConfigureAwait(false))
            {
                lock (target)
                    target.Damaged = part;
                throw new UserInformationException(Strings.Raid5Backend.PartDamaged(part.RemoteName, part.Destination + 1), HELP_ID_PREFIX + "PartDamaged");
            }

            lock (target)
                target.Files.Add(part.Name.Index, download);
            return null;
        }
        catch (Exception ex)
        {
            download.Dispose();
            if (cancellationToken.IsCancellationRequested)
                throw;
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5PartUnusable", ex, Strings.Raid5Backend.PartUnusable(part.Name.Index + 1, file.Name.Name, part.Destination + 1, ex.Message));
            return ex;
        }
    }

    /// <inheritdoc/>
    public Task GetAsync(string remotename, string filename, CancellationToken cancellationToken)
        => GetFileAsync(remotename, filename, null, cancellationToken);

    /// <inheritdoc/>
    public Task GetAsync(string remotename, string filename, Func<Stream, Stream> wrapStream, CancellationToken cancellationToken)
        => GetFileAsync(remotename, filename, wrapStream, cancellationToken);

    /// <summary>
    /// Downloads a file, with a new listing if the parts that are known cannot be read
    /// </summary>
    /// <param name="remotename">The remote name of the file</param>
    /// <param name="filename">The path to write the file to</param>
    /// <param name="wrapStream">Wraps the stream of each download, or <c>null</c> to download without streams</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task GetFileAsync(string remotename, string filename, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        // What this instance knows can be out of date: another instance may have finished or
        // replaced the upload, and a destination that could not be listed may be back. So a
        // read that fails with it is tried again with a new listing.
        var known = GetKnownParts(remotename);
        if (known != null && Select(known) is { IsReadable: true } file)
        {
            try
            {
                await GetUploadAsync(file, filename, wrapStream, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "Raid5ReadAgainAfterListing", "Failed to read {0} from the parts that were known, listing the destinations and trying again: {1}", remotename, ex.Message);
            }
        }

        var parts = (await ListAllAsync(cancellationToken).ConfigureAwait(false)).Files.GetValueOrDefault(remotename)
            ?? throw new FileMissingException(Strings.RaidDestinations.FileNotFound(remotename));
        await GetUploadAsync(Select(parts), filename, wrapStream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads one upload of a file
    /// </summary>
    /// <param name="file">The upload</param>
    /// <param name="filename">The path to write the file to</param>
    /// <param name="wrapStream">Wraps the stream of each download, or <c>null</c> to download without streams</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task GetUploadAsync(StoredFile file, string filename, Func<Stream, Stream>? wrapStream, CancellationToken cancellationToken)
    {
        using var downloads = await DownloadPartsAsync(file, wrapStream, cancellationToken).ConfigureAwait(false);

        // The parity stands in for the data part that is not there
        var dataParts = Enumerable.Range(0, file.Name.Count - 1);
        using var calculated = new TempFile();
        if (dataParts.Any(x => !downloads.Files.ContainsKey(x)))
            await Raid5Parts.RebuildAsync(downloads.Files.Values.Select(x => x.Name).ToList(), file.ContentLength, calculated.Name, cancellationToken).ConfigureAwait(false);

        await Raid5Parts.JoinAsync(dataParts.Select(x => (downloads.Files.GetValueOrDefault(x) ?? calculated).Name), file.Name.Size, filename, cancellationToken).ConfigureAwait(false);

        // The parity is only read in place of a data part, so the damaged part is the calculated one
        if (m_rebuild && downloads.Damaged is { } damaged)
            await ReplaceDamagedPartAsync(damaged, calculated.Name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a part again that is damaged on its destination. A failure is only reported,
    /// since the file was read.
    /// </summary>
    /// <param name="part">The damaged part</param>
    /// <param name="path">The path of the calculated part</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task ReplaceDamagedPartAsync(Part part, string path, CancellationToken cancellationToken)
    {
        try
        {
            await UploadPartAsync(part.Destination, part.Name, path, null, cancellationToken).ConfigureAwait(false);
            Logging.Log.WriteInformationMessage(LOGTAG, "Raid5DamagedPartReplaced", Strings.Raid5Backend.DamagedPartReplaced(part.RemoteName, part.Destination + 1));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "Raid5ReplaceDamagedPartFailed", ex, Strings.Raid5Backend.ReplaceDamagedPartFailed(part.RemoteName, part.Destination + 1, ex.Message));
        }
    }

    /// <summary>
    /// Deletes one part and forgets it. A part that is already gone is no error.
    /// </summary>
    /// <param name="part">The part</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task DeletePartAsync(Part part, CancellationToken cancellationToken)
    {
        try
        {
            await m_destinations[part.Destination].DeleteAsync(part.RemoteName, cancellationToken).ConfigureAwait(false);
        }
        catch (FileMissingException)
        {
        }

        lock (m_lock)
            if (m_files != null && m_files.TryGetValue(part.Name.Name, out var parts))
            {
                parts.RemoveAll(x => x.Destination == part.Destination && x.RemoteName == part.RemoteName);
                if (parts.Count == 0)
                    m_files.Remove(part.Name.Name);
            }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Needs every destination: a part that stays on one that is away would show up as a
    /// damaged file when that destination is back. A destination can also go away after the
    /// listing. The parts on the others are deleted then, so what is left is the same each
    /// time, and the delete fails, so the caller tries it again.
    /// </remarks>
    public async Task DeleteAsync(string remotename, CancellationToken cancellationToken)
    {
        var parts = await FindAsync(remotename, cancellationToken).ConfigureAwait(false);
        (int Destination, Exception Error)? unavailable;
        lock (m_lock)
            unavailable = m_unavailable;

        // What was missing in the last listing may be back, or rebuilt by another instance
        if (unavailable != null || !Select(parts).IsComplete)
        {
            (var files, unavailable) = await ListAllAsync(cancellationToken).ConfigureAwait(false);
            if (unavailable is { } u)
                throw new UserInformationException(Strings.Raid5Backend.DeleteNeedsAllDestinations(remotename, u.Destination + 1, u.Error.Message), HELP_ID_PREFIX + "DeleteNeedsAllDestinations", u.Error);
            parts = files.GetValueOrDefault(remotename)
                ?? throw new FileMissingException(Strings.RaidDestinations.FileNotFound(remotename));
        }

        await ForEachAsync(parts, DeletePartAsync, false, cancellationToken).ConfigureAwait(false);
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
