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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;

/// <summary>
/// Lists and reads single files from a FAT32 partition in a full disk backup,
/// without restoring the partition. Only the blocks that hold the boot sector,
/// the FAT, the folders and the requested file are fetched.
/// An entry is identified by the byte offset of its directory entry in the
/// partition, which does not change while the backup exists.
/// </summary>
public sealed class FatImageBrowser : IImageBrowser
{
    private static readonly string LOGTAG = Duplicati.Library.Logging.Log.LogTagFromType<FatImageBrowser>();

    /// <summary>
    /// The number of the root folder. Offset 0 holds the boot sector, so no directory entry has it.
    /// </summary>
    public const long RootDirectoryRecord = 0;

    private const int EntrySize = 32;
    private const byte AttributeVolumeId = 0x08;
    private const byte AttributeDirectory = 0x10;
    private const byte AttributeLongNameMask = 0x3F;
    private const byte AttributeLongName = 0x0F;
    private const byte EndOfDirectory = 0x00;
    private const byte DeletedEntry = 0xE5;
    /// <summary>A short name that starts with 0xE5 is stored with 0x05.</summary>
    private const byte EscapedE5 = 0x05;
    private const byte LowercaseBase = 0x08;
    private const byte LowercaseExtension = 0x10;
    private const byte LastLongNameEntry = 0x40;
    private const int LongNameCharsPerEntry = 13;
    /// <summary>FAT allows at most 65536 entries in a folder.</summary>
    private const long MaxDirectoryBytes = 65536L * EntrySize;
    private const int ChunkBlocks = 32;
    /// <summary>The number of blocks fetched at once while the folders are read, which bounds the temporary space.</summary>
    private const int MaxBlocksPerFetch = 256;

    private readonly PartitionBlockReader m_reader;
    private readonly Dictionary<long, List<ImageBrowseEntry>> m_children = new();
    private readonly Dictionary<long, (uint StartCluster, long Size)> m_files = new();
    private readonly HashSet<long> m_directories = new();
    private Fat32BootSector m_bootSector;
    private Fat32Table? m_fat;
    private bool m_loaded;

    /// <summary>
    /// Creates a browser for one backed up FAT32 partition.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    public FatImageBrowser(IImageBlockSource source, int blockSize)
    {
        m_reader = new PartitionBlockReader(source, blockSize);
    }

    /// <inheritdoc />
    public long RootRecord => RootDirectoryRecord;

    /// <inheritdoc />
    public bool ReadsFoldersOnDemand => false;

    /// <inheritdoc />
    public bool WasInUse => false;

    /// <summary>
    /// The number of files and folders found.
    /// </summary>
    public int EntryCount => m_children.Values.Sum(x => x.Count);

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (m_loaded)
            return;

        try
        {
            await LoadTreeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            m_reader.Release();
        }

        foreach (var list in m_children.Values)
            list.Sort((a, b) => a.IsDirectory != b.IsDirectory
                ? (a.IsDirectory ? -1 : 1)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        m_loaded = true;
    }

    private async Task LoadTreeAsync(CancellationToken cancellationToken)
    {
        var boot = await m_reader.ReadAsync(0, 512, cancellationToken).ConfigureAwait(false);
        try
        {
            m_bootSector = new Fat32BootSector(boot);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("The partition does not hold a FAT32 file system.", ex);
        }

        // Only the part of the FAT that describes clusters of the volume is read
        var fatBytes = Math.Min((long)m_bootSector.FatSize32 * m_bootSector.BytesPerSector, ((long)m_bootSector.TotalDataClusters + 2) * 4);
        if (fatBytes > int.MaxValue)
            throw new NotSupportedException("The FAT is too large to load.");
        var fat = await m_reader.ReadAsync(m_bootSector.FatStartOffset, (int)fatBytes, cancellationToken).ConfigureAwait(false);
        m_fat = new Fat32Table(m_bootSector, fat);
        m_reader.Release();

        // The folders are read one level at a time, so the blocks of a level are fetched together
        m_directories.Add(RootDirectoryRecord);
        var visited = new HashSet<uint>();
        var level = new List<(long Record, uint Cluster)> { (RootDirectoryRecord, m_bootSector.RootCluster) };
        while (level.Count > 0)
        {
            var next = new List<(long Record, uint Cluster)>();
            var batch = new List<(long Record, List<uint> Clusters)>();
            var addresses = new SortedSet<long>();
            foreach (var (record, cluster) in level)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chain = Chain(cluster, (int)(MaxDirectoryBytes / m_bootSector.ClusterSize), "folder").Where(visited.Add).ToList();
                batch.Add((record, chain));
                foreach (var c in chain)
                    m_reader.AddBlocks(addresses, m_bootSector.ClusterToByteOffset(c), m_bootSector.ClusterSize);
                if (addresses.Count >= MaxBlocksPerFetch)
                {
                    await ReadFoldersAsync(batch, addresses, next, cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                    addresses.Clear();
                }
            }
            await ReadFoldersAsync(batch, addresses, next, cancellationToken).ConfigureAwait(false);
            level = next;
        }
    }

    private async Task ReadFoldersAsync(List<(long Record, List<uint> Clusters)> folders, SortedSet<long> addresses, List<(long Record, uint Cluster)> subfolders, CancellationToken cancellationToken)
    {
        if (folders.Count == 0)
            return;
        try
        {
            await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);
            foreach (var (record, clusters) in folders)
            {
                if (!m_children.TryGetValue(record, out var entries))
                    m_children[record] = entries = new List<ImageBrowseEntry>();
                var longName = new LongNameBuilder();
                foreach (var cluster in clusters)
                {
                    var offset = m_bootSector.ClusterToByteOffset(cluster);
                    var data = await m_reader.ReadAsync(offset, m_bootSector.ClusterSize, cancellationToken).ConfigureAwait(false);
                    if (ParseEntries(record, offset, data, longName, entries, subfolders))
                        break;
                }
            }
        }
        finally
        {
            m_reader.Release();
        }
    }

    /// <summary>
    /// Reads the entries of one cluster of a folder.
    /// </summary>
    /// <returns>True if the end of the folder was reached.</returns>
    private bool ParseEntries(long parent, long clusterOffset, byte[] data, LongNameBuilder longName, List<ImageBrowseEntry> entries, List<(long Record, uint Cluster)> subfolders)
    {
        for (var i = 0; i + EntrySize <= data.Length; i += EntrySize)
        {
            var entry = data.AsSpan(i, EntrySize);
            if (entry[0] == EndOfDirectory)
                return true;
            if (entry[0] == DeletedEntry)
            {
                longName.Reset();
                continue;
            }

            var attributes = entry[0x0B];
            if ((attributes & AttributeLongNameMask) == AttributeLongName)
            {
                longName.Add(entry);
                continue;
            }
            if ((attributes & AttributeVolumeId) != 0)
            {
                longName.Reset();
                continue;
            }

            var shortName = ShortName(entry);
            var name = longName.Take(ShortNameChecksum(entry[..11])) ?? shortName;
            if (shortName is "." or ".." || name.Length == 0 || name.Any(c => c == '/' || c == '\\' || char.IsControl(c)))
                continue;

            var record = clusterOffset + i;
            var isDirectory = (attributes & AttributeDirectory) != 0;
            var startCluster = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(entry[0x14..]) << 16 | BinaryPrimitives.ReadUInt16LittleEndian(entry[0x1A..])) & Fat32Table.ENTRY_MASK;
            var size = isDirectory ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(entry[0x1C..]);
            var modified = Fat32DirectoryWalker.ParseDateTime(BinaryPrimitives.ReadUInt16LittleEndian(entry[0x18..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[0x16..]));
            entries.Add(new ImageBrowseEntry(record, parent, name, isDirectory, size, modified));

            if (isDirectory)
            {
                m_directories.Add(record);
                subfolders.Add((record, startCluster));
            }
            else
                m_files[record] = (startCluster, size);
        }

        return false;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ImageBrowseEntry>> ListFolderAsync(long folderRecord, CancellationToken cancellationToken)
        => Task.FromResult(ListFolder(folderRecord));

    /// <summary>
    /// Lists the content of a folder, folders first.
    /// </summary>
    /// <param name="folderRecord">The number of the folder.</param>
    /// <returns>The entries in the folder.</returns>
    public IReadOnlyList<ImageBrowseEntry> ListFolder(long folderRecord)
    {
        EnsureLoaded();
        return m_children.TryGetValue(folderRecord, out var entries)
            ? entries
            : Array.Empty<ImageBrowseEntry>();
    }

    /// <summary>
    /// Finds an entry by its path, such as "EFI/Boot/bootx64.efi".
    /// The match ignores case, as FAT does.
    /// </summary>
    /// <param name="path">The path, separated with "/" or "\".</param>
    /// <returns>The entry, or null if it is not found.</returns>
    public ImageBrowseEntry? Find(string path)
    {
        EnsureLoaded();
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return new ImageBrowseEntry(RootDirectoryRecord, RootDirectoryRecord, "", true, 0, DateTime.UnixEpoch);

        ImageBrowseEntry? current = null;
        var folder = RootDirectoryRecord;
        foreach (var part in parts)
        {
            current = ListFolder(folder).FirstOrDefault(x => string.Equals(x.Name, part, StringComparison.OrdinalIgnoreCase));
            if (current == null)
                return null;
            folder = current.RecordNumber;
        }

        return current;
    }

    /// <inheritdoc />
    public async Task CopyFileAsync(long recordNumber, Stream target, CancellationToken cancellationToken)
    {
        EnsureLoaded();
        if (!m_files.TryGetValue(recordNumber, out var file))
        {
            if (m_directories.Contains(recordNumber))
                throw new InvalidOperationException("The entry is a folder.");
            throw new FileNotFoundException($"There is no file with the directory entry at offset {recordNumber}.");
        }
        if (file.Size == 0)
            return;

        var clusterSize = (long)m_bootSector.ClusterSize;
        var clusterCount = (int)((file.Size + clusterSize - 1) / clusterSize);
        var chain = Chain(file.StartCluster, clusterCount, "file");
        if (chain.Count < clusterCount)
            throw new InvalidDataException("The clusters of the file are fewer than its size.");

        // Consecutive clusters are read together
        var runs = new List<(uint Start, int Count)>();
        foreach (var cluster in chain)
        {
            if (runs.Count > 0 && runs[^1].Start + (uint)runs[^1].Count == cluster)
                runs[^1] = (runs[^1].Start, runs[^1].Count + 1);
            else
                runs.Add((cluster, 1));
        }

        try
        {
            // Fetch all the blocks of the file in one read of the backup
            var addresses = new SortedSet<long>();
            var remaining = file.Size;
            foreach (var (start, count) in runs)
            {
                var bytes = Math.Min(count * clusterSize, remaining);
                m_reader.AddBlocks(addresses, m_bootSector.ClusterToByteOffset(start), bytes);
                remaining -= bytes;
            }
            await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            remaining = file.Size;
            var chunkSize = (long)m_reader.BlockSize * ChunkBlocks;
            foreach (var (start, count) in runs)
            {
                var runBytes = Math.Min(count * clusterSize, remaining);
                var runOffset = m_bootSector.ClusterToByteOffset(start);
                for (long pos = 0; pos < runBytes; pos += chunkSize)
                {
                    var data = await m_reader.ReadAsync(runOffset + pos, (int)Math.Min(chunkSize, runBytes - pos), cancellationToken).ConfigureAwait(false);
                    await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                }
                remaining -= runBytes;
            }
        }
        finally
        {
            m_reader.Release();
        }
    }

    /// <summary>
    /// Follows a cluster chain in the FAT, up to a number of clusters. A chain that
    /// points outside the volume, to a free or bad cluster, or back into itself ends there.
    /// </summary>
    private List<uint> Chain(uint start, int maxClusters, string owner)
    {
        var fat = m_fat ?? throw new InvalidOperationException("The FAT is not loaded.");
        var chain = new List<uint>();
        var seen = new HashSet<uint>();
        var cluster = start;
        while (chain.Count < maxClusters)
        {
            if (cluster < 2 || cluster >= fat.TotalClusters || !seen.Add(cluster))
            {
                Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "FatBrowseBrokenChain", null, "The cluster chain of a {0} that starts at cluster {1} is broken at cluster {2}", owner, start, cluster);
                break;
            }
            chain.Add(cluster);
            var next = fat.GetNextCluster(cluster);
            if (next >= Fat32Table.EOC_MIN)
                break;
            cluster = next;
        }
        return chain;
    }

    private void EnsureLoaded()
    {
        if (!m_loaded)
            throw new InvalidOperationException("The partition is not loaded; call LoadAsync first.");
    }

    /// <summary>
    /// Reads the 8.3 name of a directory entry, with the lowercase flags Windows sets
    /// for names such as "readme.txt" that need no long name.
    /// </summary>
    private static string ShortName(ReadOnlySpan<byte> entry)
    {
        Span<byte> raw = stackalloc byte[11];
        entry[..11].CopyTo(raw);
        if (raw[0] == EscapedE5)
            raw[0] = DeletedEntry;

        var name = Encoding.Latin1.GetString(raw[..8]).TrimEnd(' ');
        var extension = Encoding.Latin1.GetString(raw[8..]).TrimEnd(' ');
        if ((entry[0x0C] & LowercaseBase) != 0)
            name = name.ToLowerInvariant();
        if ((entry[0x0C] & LowercaseExtension) != 0)
            extension = extension.ToLowerInvariant();
        return extension.Length == 0 ? name : $"{name}.{extension}";
    }

    /// <summary>
    /// The checksum of the 8.3 name that the long name entries of a file carry.
    /// </summary>
    private static byte ShortNameChecksum(ReadOnlySpan<byte> shortName)
    {
        byte sum = 0;
        foreach (var b in shortName)
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
        return sum;
    }

    /// <summary>
    /// Collects the long name entries that come before a short entry, last part first.
    /// </summary>
    private sealed class LongNameBuilder
    {
        private char[]? m_chars;
        private int m_count;
        private int m_expected;
        private byte m_checksum;

        public void Reset() => m_chars = null;

        public void Add(ReadOnlySpan<byte> entry)
        {
            var sequence = entry[0] & 0x1F;
            if ((entry[0] & LastLongNameEntry) != 0)
            {
                // The first entry on disk holds the last part of the name and says how many parts there are
                m_count = sequence;
                m_expected = sequence;
                m_checksum = entry[0x0D];
                m_chars = sequence is >= 1 and <= 20 ? new char[sequence * LongNameCharsPerEntry] : null;
            }
            if (m_chars == null || sequence != m_expected || entry[0x0D] != m_checksum)
            {
                m_chars = null;
                return;
            }

            var position = (sequence - 1) * LongNameCharsPerEntry;
            foreach (var (from, chars) in new[] { (1, 5), (14, 6), (28, 2) })
                for (var c = 0; c < chars; c++)
                    m_chars[position++] = (char)BinaryPrimitives.ReadUInt16LittleEndian(entry[(from + c * 2)..]);
            m_expected--;
        }

        /// <summary>
        /// Returns the long name if it is complete and belongs to the short name, and starts over.
        /// </summary>
        public string? Take(byte checksum)
        {
            var chars = m_chars;
            m_chars = null;
            if (chars == null || m_expected != 0 || checksum != m_checksum || m_count == 0)
                return null;
            var end = Array.IndexOf(chars, '\0');
            var name = new string(chars, 0, end < 0 ? chars.Length : end);
            return name.Length == 0 ? null : name;
        }
    }
}
