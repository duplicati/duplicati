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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Export;

/// <summary>
/// A block of a disk image backup (an item such as
/// <c>part_GPT_2/fs_NTFS/0000000000100000</c>), and where it goes on the disk.
/// </summary>
/// <param name="Path">The path of the item in the backup.</param>
/// <param name="DiskOffset">The offset of the block on the disk, in bytes.</param>
/// <param name="Size">The size of the block in bytes.</param>
/// <param name="Group">The folder holding the item; the items of one folder have distinct file names.</param>
public sealed record BackupDiskChunk(string Path, long DiskOffset, long Size, string Group);

/// <summary>
/// Restores items of the backup version being exported as plain files into a folder.
/// </summary>
/// <param name="paths">The paths of the items in the backup.</param>
/// <param name="folder">The empty folder to restore them into.</param>
/// <param name="cancellationToken">The cancellation token.</param>
public delegate Task BackupItemRestorer(IReadOnlyList<string> paths, string folder, CancellationToken cancellationToken);

/// <summary>
/// A disk rebuilt from a disk image backup on demand, so it can be used before
/// it is fully restored. The disk is a sparse image file that starts with the
/// partition table synthesized from <c>geometry.json</c>. A read or write of a
/// region whose blocks are not restored yet restores those blocks first, and
/// <see cref="RestoreRemainingAsync"/> restores the rest in the background;
/// once that completes, the image file is a complete restore that includes
/// the writes made through the device.
/// </summary>
public sealed class BackupDiskDevice : IExportDevice, IAsyncDisposable
{
    private static readonly string LOGTAG = Log.LogTagFromType<BackupDiskDevice>();

    private readonly ImageFile m_image;
    private readonly BackupDiskChunk[] m_chunks;
    private readonly long[] m_starts;
    private readonly Task?[] m_fetches;
    private readonly bool[] m_done;
    private readonly BackupItemRestorer m_restore;
    private readonly string m_tempFolder;
    private readonly Lock m_lock = new();
    private readonly RestoreGate m_gate = new();
    private readonly RestoreGate.Ticket?[] m_tickets;
    /// <summary>Cancelled when the device is disposed, which stops the running restore</summary>
    private readonly CancellationTokenSource m_stopping = new();
    private long m_restoredChunks;
    private long m_restoreCalls;

    private BackupDiskDevice(ImageFile image, BackupDiskChunk[] chunks, BackupItemRestorer restore, string tempFolder, bool readOnly)
    {
        m_image = image;
        m_chunks = chunks;
        m_starts = chunks.Select(c => c.DiskOffset).ToArray();
        m_fetches = new Task?[chunks.Length];
        m_done = new bool[chunks.Length];
        m_tickets = new RestoreGate.Ticket?[chunks.Length];
        m_restore = restore;
        m_tempFolder = tempFolder;
        ReadOnly = readOnly;
    }

    /// <inheritdoc />
    public long Size => m_image.Size;

    /// <inheritdoc />
    public bool ReadOnly { get; }

    /// <summary>
    /// The path of the image file holding the disk.
    /// </summary>
    public string ImagePath => m_image.FilePath;

    /// <summary>
    /// The number of blocks of the disk in the backup.
    /// </summary>
    public long ChunkCount => m_chunks.Length;

    /// <summary>
    /// The number of blocks restored so far.
    /// </summary>
    public long RestoredChunks => Interlocked.Read(ref m_restoredChunks);

    /// <summary>
    /// The number of times items were restored from the backup.
    /// </summary>
    public long RestoreCalls => Interlocked.Read(ref m_restoreCalls);

    /// <summary>
    /// Maps the items of a disk in a backup version to the blocks of the disk.
    /// Items that are not blocks of a partition (such as <c>geometry.json</c>)
    /// are left out.
    /// </summary>
    /// <param name="diskRoot">The path of the disk in the backup, ending with a directory separator.</param>
    /// <param name="items">The paths and sizes of the items in the backup version.</param>
    /// <param name="geometry">The geometry of the disk.</param>
    /// <returns>The blocks, ordered by their offset on the disk.</returns>
    /// <exception cref="UserInformationException">Thrown if blocks overlap or lie outside the disk.</exception>
    public static IReadOnlyList<BackupDiskChunk> MapChunks(string diskRoot, IEnumerable<(string Path, long Size)> items, GeometryMetadata geometry)
    {
        var diskSize = geometry.Disk?.Size ?? 0;
        var partitions = geometry.Partitions ?? [];
        var chunks = new List<BackupDiskChunk>();

        foreach (var (path, size) in items)
        {
            if (!path.StartsWith(diskRoot, StringComparison.Ordinal) || size <= 0)
                continue;

            var segments = path[diskRoot.Length..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 3
                || !PartitionSegment.TryParse(segments[0], out var tableType, out var number)
                || !segments[1].StartsWith("fs_", StringComparison.Ordinal)
                || segments[2].Length != 16
                || !long.TryParse(segments[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var address))
                continue;

            var partition = partitions.FirstOrDefault(p => p.Number == number && p.TableType == tableType)
                ?? partitions.FirstOrDefault(p => p.Number == number);
            if (partition == null)
            {
                Log.WriteWarningMessage(LOGTAG, "ExportPartitionMissing", null, "The backup has blocks of partition {0}, which the disk geometry does not describe; they are left out.", segments[0]);
                continue;
            }

            var offset = partition.StartOffset + address;
            if (address < 0 || address + size > partition.Size || offset + size > diskSize)
                throw new UserInformationException($"The block {path} lies outside its partition or the disk.", "DiskImageExportBlockOutsideDisk");

            chunks.Add(new BackupDiskChunk(path, offset, size, path[..(path.Length - segments[2].Length)]));
        }

        chunks.Sort((a, b) => a.DiskOffset.CompareTo(b.DiskOffset));
        for (var i = 1; i < chunks.Count; i++)
            if (chunks[i - 1].DiskOffset + chunks[i - 1].Size > chunks[i].DiskOffset)
                throw new UserInformationException($"The blocks {chunks[i - 1].Path} and {chunks[i].Path} overlap.", "DiskImageExportBlocksOverlap");

        return chunks;
    }

    /// <summary>
    /// Creates the image file for a disk in a backup version and writes its partition table.
    /// </summary>
    /// <param name="imagePath">The path of the new image file; the format is chosen by the extension, as for an image file restore.</param>
    /// <param name="geometry">The geometry of the disk, from <c>geometry.json</c>.</param>
    /// <param name="chunks">The blocks of the disk, from <see cref="MapChunks"/>.</param>
    /// <param name="restore">Restores items of the backup version.</param>
    /// <param name="tempFolder">A folder for restored items, which are removed once they are written to the image.</param>
    /// <param name="readOnly">Whether clients may only read the disk.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The device.</returns>
    public static async Task<BackupDiskDevice> CreateAsync(string imagePath, GeometryMetadata geometry, IReadOnlyList<BackupDiskChunk> chunks,
        BackupItemRestorer restore, string tempFolder, bool readOnly, CancellationToken cancellationToken)
    {
        if (geometry.Disk == null || geometry.Disk.Size <= 0)
            throw new UserInformationException("The geometry of the disk does not give its size.", "DiskImageExportNoGeometry");
        if (File.Exists(imagePath))
            throw new UserInformationException($"The image file {imagePath} already exists.", "DiskImageExportImageExists");

        var image = new ImageFile(imagePath, imagePath, createNew: true, sparse: true, RestoreProvider.GetImageFormatFromExtension(imagePath));
        try
        {
            var error = await image.InitializeAsync(true, cancellationToken).ConfigureAwait(false);
            if (error != null)
                throw new UserInformationException(error, "DiskImageExportImageFailed");

            image.ApplyGeometry(geometry.Disk.Size, geometry.Disk.SectorSize > 0 ? geometry.Disk.SectorSize : 512);

            if (geometry.PartitionTable != null)
            {
                var table = PartitionTableSynthesizer.SynthesizePartitionTable(geometry);
                if (table != null)
                {
                    await image.WriteBytesAsync(0, table, cancellationToken).ConfigureAwait(false);
                    if (geometry.PartitionTable.Type == PartitionTableType.GPT)
                        await PartitionTableSynthesizer.WriteSecondaryGPTAsync(image, geometry, table, cancellationToken).ConfigureAwait(false);
                }
            }

            image.Commit();
            Directory.CreateDirectory(tempFolder);
            return new BackupDiskDevice(image, [.. chunks.OrderBy(c => c.DiskOffset)], restore, tempFolder, readOnly);
        }
        catch
        {
            image.Dispose();
            try { File.Delete(imagePath); }
            catch (IOException) { }
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        await EnsureRestoredAsync(offset, destination.Length, cancellationToken).ConfigureAwait(false);
        var read = await m_image.ReadBytesAsync(offset, destination, cancellationToken).ConfigureAwait(false);
        if (read != destination.Length)
            throw new IOException($"Read {read} of {destination.Length} bytes at offset {offset}.");
    }

    /// <inheritdoc />
    public async Task WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (ReadOnly)
            throw new InvalidOperationException("The disk is read-only.");

        // The blocks are restored first, so restoring them later cannot overwrite the new data
        await EnsureRestoredAsync(offset, data.Length, cancellationToken).ConfigureAwait(false);
        await m_image.WriteBytesAsync(offset, data, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task FlushAsync(CancellationToken cancellationToken)
    {
        m_image.Commit();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The number of restores waiting for the one that runs.
    /// </summary>
    internal int WaitingRestores => m_gate.Waiting;

    /// <summary>
    /// Restores the blocks that overlap a region of the disk, if they are not restored yet.
    /// </summary>
    /// <param name="offset">The start of the region.</param>
    /// <param name="length">The length of the region.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task EnsureRestoredAsync(long offset, long length, CancellationToken cancellationToken)
    {
        if (length <= 0 || m_chunks.Length == 0)
            return;

        List<Task> pending = [];
        lock (m_lock)
        {
            var first = Array.BinarySearch(m_starts, offset);
            if (first < 0)
                first = Math.Max(0, ~first - 1);

            List<int> missing = [];
            for (var i = first; i < m_chunks.Length && m_starts[i] < offset + length; i++)
            {
                if (m_done[i] || m_starts[i] + m_chunks[i].Size <= offset)
                    continue;

                if (m_fetches[i] is { } running)
                {
                    // A queued restore of the background pass is moved forward, as a client now waits for it
                    m_tickets[i]?.Promote();
                    pending.Add(running);
                }
                else
                {
                    missing.Add(i);
                }
            }

            pending.AddRange(StartFetches(missing, urgent: true));
        }

        await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts restoring blocks, one restore per folder of items. The restores run
    /// one at a time, and the ones a client waits for go first. Called with the lock held.
    /// </summary>
    /// <param name="indices">The blocks to restore, none of which is being restored.</param>
    /// <param name="urgent"><c>true</c> if a client waits for the blocks, <c>false</c> for the background pass.</param>
    /// <returns>The restore tasks.</returns>
    private List<Task> StartFetches(IEnumerable<int> indices, bool urgent)
    {
        List<Task> tasks = [];
        foreach (var group in indices.GroupBy(i => m_chunks[i].Group))
        {
            var batch = group.ToArray();
            var ticket = m_gate.Enter(urgent);
            // The restore runs outside the lock; it is not cancelled when one
            // waiting request is, as other requests may wait for it as well.
            // It is cancelled when the device is disposed
            var task = Task.Run(() => FetchAsync(batch, ticket));
            foreach (var i in batch)
            {
                m_fetches[i] = task;
                m_tickets[i] = ticket;
            }
            tasks.Add(task);
        }

        return tasks;
    }

    /// <summary>
    /// Restores blocks of one folder and writes them to the image.
    /// </summary>
    /// <param name="indices">The blocks.</param>
    /// <param name="ticket">The place of the restore in the queue.</param>
    private async Task FetchAsync(int[] indices, RestoreGate.Ticket ticket)
    {
        var folder = Path.Combine(m_tempFolder, Guid.NewGuid().ToString("N"));
        var stopping = m_stopping.Token;
        try
        {
            await ticket.WaitAsync().ConfigureAwait(false);
            lock (m_lock)
                foreach (var i in indices)
                    m_tickets[i] = null;

            try
            {
                // Restores that were queued when the device stopped do not start
                stopping.ThrowIfCancellationRequested();
                Directory.CreateDirectory(folder);
                Interlocked.Increment(ref m_restoreCalls);
                await m_restore(indices.Select(i => m_chunks[i].Path).ToArray(), folder, stopping).ConfigureAwait(false);
            }
            finally
            {
                ticket.Release();
            }

            var restored = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var i in indices)
            {
                var chunk = m_chunks[i];
                if (!restored.TryGetValue(Path.GetFileName(chunk.Path), out var file))
                    throw new InvalidDataException($"The block {chunk.Path} could not be restored from the backup.");

                var data = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                if (data.Length != chunk.Size)
                    throw new InvalidDataException($"The block {chunk.Path} was restored with {data.Length} bytes instead of {chunk.Size}.");

                // A block is written in full or not at all
                stopping.ThrowIfCancellationRequested();
                await m_image.WriteBytesAsync(chunk.DiskOffset, data, CancellationToken.None).ConfigureAwait(false);
            }

            lock (m_lock)
            {
                foreach (var i in indices)
                {
                    m_done[i] = true;
                    m_fetches[i] = null;
                }
            }
            Interlocked.Add(ref m_restoredChunks, indices.Length);
        }
        catch (Exception ex)
        {
            // The blocks can be requested again
            lock (m_lock)
                foreach (var i in indices)
                    m_fetches[i] = null;

            if (stopping.IsCancellationRequested)
                Log.WriteVerboseMessage(LOGTAG, "ExportRestoreStopped", "Restoring {0} blocks from the backup was stopped", indices.Length);
            else
                Log.WriteWarningMessage(LOGTAG, "ExportRestoreFailed", ex, "Restoring {0} blocks from the backup failed: {1}", indices.Length, ex.Message);
            throw;
        }
        finally
        {
            try { Directory.Delete(folder, true); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Restores all blocks that are not restored yet, in the order they are on
    /// the disk, while the disk is in use.
    /// A batch that fails to restore is skipped, so one bad block does not stop
    /// the rest; the skipped blocks are tried again after a pass over the disk,
    /// up to <paramref name="attempts"/> passes. Blocks that still fail can be
    /// requested again by a client, which gets a read error for them until then.
    /// </summary>
    /// <param name="batchSize">The number of blocks restored at a time.</param>
    /// <param name="progress">Receives the number of restored blocks after each batch.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="attempts">The number of passes over the blocks that fail to restore.</param>
    /// <param name="retryDelay">The time to wait before another pass.</param>
    /// <returns>The number of blocks that could not be restored; 0 when the disk is complete.</returns>
    public async Task<long> RestoreRemainingAsync(int batchSize, IProgress<long>? progress, CancellationToken cancellationToken, int attempts, TimeSpan retryDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);

        for (var attempt = 1; ; attempt++)
        {
            var failed = new HashSet<int>();
            var next = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<Task> pending = [];
                List<int> considered = [];
                lock (m_lock)
                {
                    while (next < m_chunks.Length && (m_done[next] || failed.Contains(next)))
                        next++;
                    if (next >= m_chunks.Length)
                        break;

                    // The next blocks of the same folder that are not restored yet
                    List<int> batch = [];
                    var group = m_chunks[next].Group;
                    for (var i = next; i < m_chunks.Length && batch.Count < batchSize && m_chunks[i].Group == group; i++)
                    {
                        if (m_done[i] || failed.Contains(i))
                            continue;
                        considered.Add(i);
                        if (m_fetches[i] is { } running)
                            pending.Add(running);
                        else
                            batch.Add(i);
                    }

                    pending.AddRange(StartFetches(batch, urgent: false));
                }

                try
                {
                    await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Logged by the restore that failed; go on with the next blocks
                    lock (m_lock)
                        foreach (var i in considered)
                            if (!m_done[i])
                                failed.Add(i);
                }

                progress?.Report(RestoredChunks);
            }

            await FlushAsync(cancellationToken).ConfigureAwait(false);

            if (failed.Count == 0)
                return 0;

            lock (m_lock)
                failed.RemoveWhere(i => m_done[i]);
            if (failed.Count == 0)
                return 0;
            if (attempt >= attempts)
            {
                Log.WriteErrorMessage(LOGTAG, "ExportRestoreIncomplete", null, "{0} blocks could not be restored after {1} attempts; they are restored when a client requests them", failed.Count, attempts);
                return failed.Count;
            }

            Log.WriteWarningMessage(LOGTAG, "ExportRestoreRetry", null, "{0} blocks could not be restored; trying again", failed.Count);
            await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the running restore, writes the image metadata and closes the image
    /// file. Queued restores do not start, and the blocks written so far stay in
    /// the image. The restored items in the temporary folder are removed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await m_stopping.CancelAsync().ConfigureAwait(false);

        Task[] running;
        lock (m_lock)
            running = m_fetches.OfType<Task>().Distinct().ToArray();

        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already logged by the restore that failed
        }

        m_image.Commit();
        m_image.Dispose();
        try { Directory.Delete(m_tempFolder, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
