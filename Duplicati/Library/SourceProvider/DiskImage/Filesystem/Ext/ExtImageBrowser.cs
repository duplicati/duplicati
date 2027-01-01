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
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;

/// <summary>
/// Lists and reads single files from an ext2, ext3 or ext4 partition in a full disk backup,
/// without restoring the partition. A folder is read when it is listed, as a server can have
/// too many files to read all of them first. An entry is identified by its inode number.
/// Only files and folders are listed, not symbolic links, devices and sockets.
/// The journal is not replayed, so for a filesystem that was mounted during the backup,
/// the latest changes can be missing.
/// </summary>
public sealed class ExtImageBrowser : IImageBrowser
{
    private static readonly string LOGTAG = Duplicati.Library.Logging.Log.LogTagFromType<ExtImageBrowser>();

    /// <summary>
    /// The inode number of the root folder.
    /// </summary>
    public const long RootInode = 2;

    /// <summary>The size of the part of an inode that every filesystem has.</summary>
    private const int BaseInodeSize = 128;
    /// <summary>The size of the part of an inode that holds the block map, or the start of inline data.</summary>
    private const int BlockMapSize = 60;
    private const int DirectBlocks = 12;

    private const ushort ModeTypeMask = 0xF000;
    private const ushort ModeDirectory = 0x4000;
    private const ushort ModeFile = 0x8000;

    private const uint FlagEncrypted = 0x800;
    private const uint FlagExtents = 0x80000;
    private const uint FlagInlineData = 0x10000000;

    private const ushort ExtentMagic = 0xF30A;
    private const int ExtentEntrySize = 12;
    private const int MaxExtentDepth = 5;
    /// <summary>A longer extent is one that is allocated but not written, and reads as zeros.</summary>
    private const int MaxWrittenExtentLength = 32768;

    private const uint AttributeMagic = 0xEA020000;
    private const byte AttributeIndexSystem = 7;

    /// <summary>The largest folder that is read. A larger size is a sign of damage.</summary>
    private const long MaxFolderSize = 1024L * 1024 * 1024;

    /// <summary>The number of backup blocks that are written to the target in one step.</summary>
    private const int ChunkBlocks = 4;

    /// <summary>The number of bytes of the backup blocks with inodes and folders that are kept in memory.</summary>
    private const long MetadataCacheSize = 64L * 1024 * 1024;

    /// <summary>The number of entries of listed folders that are kept in memory.</summary>
    private const int MaxListedEntries = 200_000;

    /// <summary>
    /// A range of blocks of a file.
    /// </summary>
    /// <param name="FileBlock">The first block in the file.</param>
    /// <param name="Block">The first block in the filesystem.</param>
    /// <param name="Count">The number of blocks.</param>
    private readonly record struct Extent(long FileBlock, long Block, long Count);

    /// <summary>Reads the inodes, the folders and the block lists. Used with <see cref="m_metadataLock"/> held.</summary>
    private readonly PartitionBlockReader m_reader;
    /// <summary>Reads the content of files. It is separate, so folders can be listed while a file is read.</summary>
    private readonly PartitionBlockReader m_contentReader;
    private readonly SemaphoreSlim m_metadataLock = new(1, 1);
    /// <summary>The folders that were listed. Also the lock for itself and <see cref="m_listedEntries"/>.</summary>
    private readonly Dictionary<long, IReadOnlyList<ImageBrowseEntry>> m_folders = new();
    /// <summary>The number of entries in the folders that were listed.</summary>
    private int m_listedEntries;
    private ExtSuperblock? m_superblock;
    /// <summary>The first block of the inode table of each group.</summary>
    private long[] m_inodeTables = [];

    /// <summary>
    /// Creates a browser for one partition.
    /// </summary>
    /// <param name="metadata">Reads blocks of the partition from the backup, for the folders.</param>
    /// <param name="content">Reads blocks of the partition from the backup, for the content of files. It is used at the same time as the other one.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    public ExtImageBrowser(IImageBlockSource metadata, IImageBlockSource content, int blockSize)
    {
        // Each folder that is opened needs inodes, which are often in the same blocks of the backup
        m_reader = new PartitionBlockReader(new CachedBlockSource(metadata, MetadataCacheSize), blockSize);
        m_contentReader = new PartitionBlockReader(content, blockSize);
    }

    /// <inheritdoc />
    public long RootRecord => RootInode;

    /// <inheritdoc />
    public bool WasInUse => m_superblock?.WasInUse ?? false;

    private ExtSuperblock Superblock => m_superblock ?? throw new InvalidOperationException("The partition is not loaded; call LoadAsync first.");

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var superblock = ExtSuperblock.TryParse(await m_reader.ReadAsync(ExtSuperblock.Offset, ExtSuperblock.Size, cancellationToken).ConfigureAwait(false))
                ?? throw new InvalidDataException("The partition has no valid ext2, ext3 or ext4 superblock.");
            if (!superblock.HasValidInodeLayout)
                throw new InvalidDataException("The inode layout in the superblock is not valid.");
            if (superblock.HasUnknownLayout)
                throw new NotSupportedException("The filesystem uses features that are not supported.");
            if (superblock.WasInUse)
                Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "ExtBrowseMounted", null, "The {0} filesystem was in use during the backup, so the latest changes to its files can be missing, and a file that was changed can have the wrong content", superblock.Type);

            // Fetch all the group descriptors in one read of the backup
            var addresses = new SortedSet<long>();
            for (var i = 0L; i < superblock.DescriptorBlocks; i++)
                m_reader.AddBlocks(addresses, superblock.GetDescriptorBlock(i) * superblock.BlockSize, superblock.BlockSize);
            await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var tables = new long[superblock.GroupCount];
            for (var i = 0L; i < superblock.DescriptorBlocks; i++)
            {
                var data = await m_reader.ReadAsync(superblock.GetDescriptorBlock(i) * superblock.BlockSize, superblock.BlockSize, cancellationToken).ConfigureAwait(false);
                for (var j = 0; j < superblock.DescriptorsPerBlock && i * superblock.DescriptorsPerBlock + j < tables.Length; j++)
                    tables[i * superblock.DescriptorsPerBlock + j] =
                        new ExtFilesystem.GroupDescriptor(data.AsSpan(j * superblock.DescriptorSize, superblock.DescriptorSize)).InodeTable;
            }

            m_inodeTables = tables;
            lock (m_folders)
            {
                m_folders.Clear();
                m_listedEntries = 0;
            }
            m_superblock = superblock;
        }
        finally
        {
            m_reader.Release();
            m_metadataLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageBrowseEntry>> ListFolderAsync(long folderRecord, CancellationToken cancellationToken)
    {
        _ = Superblock;
        if (TryGetListed(folderRecord, out var listed))
            return listed;

        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request can have listed the folder while this one waited
            if (TryGetListed(folderRecord, out listed))
                return listed;

            var folder = (await ReadInodesAsync([folderRecord], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(folderRecord);
            if (folder is not { IsDirectory: true })
                return [];
            if (folder.IsEncrypted)
                throw new NotSupportedException("The folder is encrypted, so the names of its files cannot be read.");

            var names = await ReadFolderNamesAsync(folder, cancellationToken).ConfigureAwait(false);
            var inodes = await ReadInodesAsync(names.Select(x => x.Inode), cancellationToken).ConfigureAwait(false);

            var entries = new List<ImageBrowseEntry>();
            foreach (var (number, name) in names)
                if (inodes.TryGetValue(number, out var inode) && (inode.IsDirectory || inode.IsFile))
                    entries.Add(new ImageBrowseEntry(number, folderRecord, name, inode.IsDirectory, inode.IsDirectory ? 0 : inode.Size, inode.LastModified));

            var result = entries
                .OrderByDescending(x => x.IsDirectory)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .ToArray();

            // Start again when the folders that were listed take too much memory
            lock (m_folders)
            {
                if (m_listedEntries + result.Length > MaxListedEntries)
                {
                    m_folders.Clear();
                    m_listedEntries = 0;
                }
                m_folders[folderRecord] = result;
                m_listedEntries += result.Length;
            }
            return result;
        }
        finally
        {
            m_reader.Release();
            m_metadataLock.Release();
        }
    }

    private bool TryGetListed(long folderRecord, [NotNullWhen(true)] out IReadOnlyList<ImageBrowseEntry>? entries)
    {
        lock (m_folders)
            return m_folders.TryGetValue(folderRecord, out entries);
    }

    /// <inheritdoc />
    public async Task CopyFileAsync(long recordNumber, Stream target, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var (inode, extents) = await ReadFileLayoutAsync(recordNumber, cancellationToken).ConfigureAwait(false);
        if (inode.Size == 0)
            return;

        if (inode.HasInlineData)
        {
            var content = inode.ReadInlineData();
            if (content.Length < inode.Size)
                throw new InvalidDataException("The content of the file is shorter than its size.");
            await target.WriteAsync(content.AsMemory(0, (int)inode.Size), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            // Fetch all the blocks of the file in one read of the backup
            var addresses = new SortedSet<long>();
            foreach (var extent in extents)
                m_contentReader.AddBlocks(addresses, extent.Block * superblock.BlockSize, extent.Count * superblock.BlockSize);
            await m_contentReader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var position = 0L;
            var chunkSize = (long)m_contentReader.BlockSize * ChunkBlocks;
            foreach (var extent in extents)
            {
                await WriteZerosAsync(target, extent.FileBlock * superblock.BlockSize - position, cancellationToken).ConfigureAwait(false);
                position = extent.FileBlock * superblock.BlockSize;

                var length = Math.Min(extent.Count * superblock.BlockSize, inode.Size - position);
                for (var done = 0L; done < length; done += chunkSize)
                {
                    var data = await m_contentReader.ReadAsync(extent.Block * superblock.BlockSize + done, (int)Math.Min(chunkSize, length - done), cancellationToken).ConfigureAwait(false);
                    await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                }
                position += length;
            }

            await WriteZerosAsync(target, inode.Size - position, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            m_contentReader.Release();
        }
    }

    /// <summary>
    /// Reads the inode of a file and the list of its blocks, which is empty if the content is in the inode.
    /// </summary>
    private async Task<(Inode Inode, IReadOnlyList<Extent> Extents)> ReadFileLayoutAsync(long recordNumber, CancellationToken cancellationToken)
    {
        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var inode = (await ReadInodesAsync([recordNumber], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(recordNumber)
                ?? throw new FileNotFoundException($"There is no file with inode {recordNumber}.");
            if (inode.IsDirectory)
                throw new InvalidOperationException("The entry is a folder.");
            if (!inode.IsFile)
                throw new NotSupportedException("The entry is not a regular file.");
            if (inode.IsEncrypted)
                throw new NotSupportedException("The file is encrypted and cannot be read from the backup.");

            return (inode, inode.Size == 0 || inode.HasInlineData ? [] : await ReadExtentsAsync(inode, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            m_reader.Release();
            m_metadataLock.Release();
        }
    }

    /// <summary>
    /// Writes the parts of a file that are not stored.
    /// </summary>
    private static async Task WriteZerosAsync(Stream target, long count, CancellationToken cancellationToken)
    {
        if (count <= 0)
            return;
        var zeros = new byte[Math.Min(count, 1024 * 1024)];
        for (; count > 0; count -= zeros.Length)
            await target.WriteAsync(zeros.AsMemory(0, (int)Math.Min(count, zeros.Length)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads inodes, in one read of the backup. An inode that is not valid or not in use is left out.
    /// </summary>
    private async Task<Dictionary<long, Inode>> ReadInodesAsync(IEnumerable<long> numbers, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var offsets = new Dictionary<long, long>();
        var addresses = new SortedSet<long>();
        foreach (var number in numbers)
        {
            if (number < 1 || number > superblock.InodeCount || offsets.ContainsKey(number))
                continue;
            var group = (number - 1) / superblock.InodesPerGroup;
            if (group >= m_inodeTables.Length)
                continue;
            var offset = m_inodeTables[group] * superblock.BlockSize + (number - 1) % superblock.InodesPerGroup * superblock.InodeSize;
            if (m_inodeTables[group] <= 0 || offset + superblock.InodeSize > superblock.TotalSize)
                continue;
            offsets[number] = offset;
            m_reader.AddBlocks(addresses, offset, superblock.InodeSize);
        }
        await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<long, Inode>();
        // Reading in the order of the disk reads each block of the backup once
        foreach (var (number, offset) in offsets.OrderBy(x => x.Value))
        {
            var inode = new Inode(await m_reader.ReadAsync(offset, superblock.InodeSize, cancellationToken).ConfigureAwait(false));
            if (inode.IsInUse)
                result[number] = inode;
        }
        return result;
    }

    /// <summary>
    /// Reads the names in a folder, with the inode numbers they point to.
    /// </summary>
    private async Task<List<(long Inode, string Name)>> ReadFolderNamesAsync(Inode folder, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var names = new List<(long Inode, string Name)>();
        if (folder.HasInlineData)
        {
            // The first part starts with the inode of the parent folder, and the parts are separate lists
            var content = folder.ReadInlineData();
            ParseFolderBlock(content.AsSpan(4, Math.Min(content.Length, BlockMapSize) - 4), names);
            if (content.Length > BlockMapSize)
                ParseFolderBlock(content.AsSpan(BlockMapSize), names);
            return names;
        }

        if (folder.Size > MaxFolderSize)
            throw new InvalidDataException("The size of the folder is not valid.");

        var extents = await ReadExtentsAsync(folder, cancellationToken).ConfigureAwait(false);
        var addresses = new SortedSet<long>();
        foreach (var extent in extents)
            m_reader.AddBlocks(addresses, extent.Block * superblock.BlockSize, extent.Count * superblock.BlockSize);
        await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        foreach (var extent in extents)
            for (var i = 0L; i < extent.Count; i++)
                ParseFolderBlock(await m_reader.ReadAsync((extent.Block + i) * superblock.BlockSize, superblock.BlockSize, cancellationToken).ConfigureAwait(false), names);

        return names;
    }

    /// <summary>
    /// Reads the entries in one block of a folder. The index blocks of a large folder look like
    /// blocks without entries, so they need no special handling.
    /// </summary>
    private static void ParseFolderBlock(ReadOnlySpan<byte> data, List<(long Inode, string Name)> names)
    {
        var position = 0;
        while (position + 8 <= data.Length)
        {
            var inode = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 4)..]);
            // An entry can be as large as a block of 64 KiB, which does not fit in the field
            if (length is 0xFFFF or 0)
                length = data.Length - position;
            var nameLength = data[position + 6];
            if (length < 8 || length % 4 != 0 || position + length > data.Length || (inode != 0 && 8 + nameLength > length))
            {
                Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "ExtBrowseDamagedFolder", null, "A folder has a damaged block, so some of its files can be missing");
                return;
            }

            if (inode != 0 && nameLength > 0)
            {
                var name = Encoding.UTF8.GetString(data.Slice(position + 8, nameLength));
                if (name is not ("." or "..") && !name.Contains('/') && !name.Contains('\0'))
                    names.Add((inode, name));
            }
            position += length;
        }
    }

    /// <summary>
    /// Finds the blocks of a file or folder, in the order of the file. Blocks past the size, and
    /// blocks that read as zeros, are left out.
    /// </summary>
    private async Task<List<Extent>> ReadExtentsAsync(Inode inode, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var blockCount = (inode.Size + superblock.BlockSize - 1) / superblock.BlockSize;
        var found = (inode.Flags & FlagExtents) != 0
            ? await ReadExtentTreeAsync(inode, cancellationToken).ConfigureAwait(false)
            : await ReadBlockMapAsync(inode, blockCount, cancellationToken).ConfigureAwait(false);

        var result = new List<Extent>();
        var next = 0L;
        foreach (var extent in found.OrderBy(x => x.FileBlock))
        {
            if (extent.FileBlock >= blockCount)
                break;
            if (extent.FileBlock < next || extent.Block <= 0 || extent.Block + extent.Count > superblock.BlockCount)
                throw new InvalidDataException("The block list of the file is damaged.");
            var count = Math.Min(extent.Count, blockCount - extent.FileBlock);
            next = extent.FileBlock + count;

            if (result.Count > 0 && result[^1].FileBlock + result[^1].Count == extent.FileBlock && result[^1].Block + result[^1].Count == extent.Block)
                result[^1] = result[^1] with { Count = result[^1].Count + count };
            else
                result.Add(extent with { Count = count });
        }
        return result;
    }

    /// <summary>
    /// Reads blocks with block numbers, in one read of the backup.
    /// </summary>
    private async Task<List<byte[]>> ReadIndexBlocksAsync(IReadOnlyList<long> blocks, HashSet<long> seen, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var addresses = new SortedSet<long>();
        foreach (var block in blocks)
        {
            // Each block is used once, so this also stops at a loop
            if (block <= 0 || block >= superblock.BlockCount || !seen.Add(block))
                throw new InvalidDataException("The block list of the file is damaged.");
            m_reader.AddBlocks(addresses, block * superblock.BlockSize, superblock.BlockSize);
        }
        await m_reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        var result = new List<byte[]>();
        foreach (var block in blocks)
            result.Add(await m_reader.ReadAsync(block * superblock.BlockSize, superblock.BlockSize, cancellationToken).ConfigureAwait(false));
        return result;
    }

    /// <summary>
    /// Reads the extent tree of an ext4 file, one level at a time.
    /// </summary>
    private async Task<List<Extent>> ReadExtentTreeAsync(Inode inode, CancellationToken cancellationToken)
    {
        var result = new List<Extent>();
        var seen = new HashSet<long>();
        var nodes = new List<byte[]> { inode.BlockMap.ToArray() };
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(nodes[0].AsSpan(6));
        if (depth > MaxExtentDepth)
            throw new InvalidDataException("The block list of the file is damaged.");

        for (; ; depth--)
        {
            var children = new List<long>();
            foreach (var node in nodes)
            {
                int entries = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
                if (BinaryPrimitives.ReadUInt16LittleEndian(node) != ExtentMagic
                    || BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(6)) != depth
                    || (entries + 1) * ExtentEntrySize > node.Length)
                    throw new InvalidDataException("The block list of the file is damaged.");

                for (var i = 1; i <= entries; i++)
                {
                    var entry = node.AsSpan(i * ExtentEntrySize, ExtentEntrySize);
                    if (depth > 0)
                    {
                        children.Add(BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) | (long)BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]) << 32);
                        continue;
                    }

                    int count = BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]);
                    if (count > 0 && count <= MaxWrittenExtentLength)
                        result.Add(new Extent(BinaryPrimitives.ReadUInt32LittleEndian(entry),
                            BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) | (long)BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]) << 32, count));
                }
            }

            if (depth == 0)
                return result;
            nodes = await ReadIndexBlocksAsync(children, seen, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the block map of an ext2 or ext3 file: the numbers of the first blocks, and
    /// then of blocks that hold more numbers, in up to three levels.
    /// </summary>
    private async Task<List<Extent>> ReadBlockMapAsync(Inode inode, long blockCount, CancellationToken cancellationToken)
    {
        var numbersPerBlock = Superblock.BlockSize / 4;
        var result = new List<Extent>();
        var seen = new HashSet<long>();
        var map = inode.BlockMap.ToArray();

        void Add(long fileBlock, long block)
        {
            if (block == 0 || fileBlock >= blockCount)
                return;
            if (result.Count > 0 && result[^1].FileBlock + result[^1].Count == fileBlock && result[^1].Block + result[^1].Count == block)
                result[^1] = result[^1] with { Count = result[^1].Count + 1 };
            else
                result.Add(new Extent(fileBlock, block, 1));
        }

        for (var i = 0; i < DirectBlocks; i++)
            Add(i, BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan(i * 4)));

        var start = (long)DirectBlocks;
        var covered = 1L;
        for (var levels = 1; levels <= 3; levels++)
        {
            covered *= numbersPerBlock;
            var root = (long)BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan((DirectBlocks + levels - 1) * 4));
            var current = new List<(long FileBlock, long Block)>();
            if (root != 0 && start < blockCount)
                current.Add((start, root));

            for (var step = covered / numbersPerBlock; current.Count > 0; step /= numbersPerBlock)
            {
                var data = await ReadIndexBlocksAsync(current.Select(x => x.Block).ToArray(), seen, cancellationToken).ConfigureAwait(false);
                var next = new List<(long FileBlock, long Block)>();
                for (var i = 0; i < data.Count; i++)
                    for (var j = 0; j < numbersPerBlock; j++)
                    {
                        var fileBlock = current[i].FileBlock + j * step;
                        var block = (long)BinaryPrimitives.ReadUInt32LittleEndian(data[i].AsSpan(j * 4));
                        if (step == 1)
                            Add(fileBlock, block);
                        else if (block != 0 && fileBlock < blockCount)
                            next.Add((fileBlock, block));
                    }
                current = next;
                if (step == 1)
                    break;
            }
            start += covered;
        }

        return result;
    }

    /// <summary>
    /// The parts of an inode that are needed to list and read files.
    /// </summary>
    private sealed class Inode(byte[] data)
    {
        private ushort Mode => BinaryPrimitives.ReadUInt16LittleEndian(data);
        public uint Flags => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x20));
        public ReadOnlySpan<byte> BlockMap => data.AsSpan(0x28, BlockMapSize);

        /// <summary>True if the inode has a type and a name. The inode of a deleted file has no name.</summary>
        public bool IsInUse => Mode != 0 && BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x1A)) != 0;
        public bool IsDirectory => (Mode & ModeTypeMask) == ModeDirectory;
        public bool IsFile => (Mode & ModeTypeMask) == ModeFile;
        public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
        public bool HasInlineData => (Flags & FlagInlineData) != 0;

        /// <summary>The size in bytes. The high part has another meaning for the folders of old filesystems.</summary>
        public long Size => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x04))
            | (IsFile ? (long)(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x6C)) & int.MaxValue) << 32 : 0);

        /// <summary>The size of the part after the base inode that is in use.</summary>
        private int ExtraSize => data.Length >= BaseInodeSize + 4
            ? Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(BaseInodeSize)), data.Length - BaseInodeSize)
            : 0;

        public DateTime LastModified
        {
            get
            {
                long seconds = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x10));
                var extra = ExtraSize >= 0x0C ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x88)) : 0;
                // The low bits extend the seconds past 2038, and the others hold the nanoseconds
                return DateTime.UnixEpoch.AddSeconds(seconds + ((long)(extra & 3) << 32)).AddTicks(Math.Min(extra >> 2, 999_999_999) / 100);
            }
        }

        /// <summary>
        /// Reads content that is stored in the inode: the first bytes in the place of the
        /// block map, and the others in the extended attribute "system.data".
        /// </summary>
        public byte[] ReadInlineData()
        {
            var start = BaseInodeSize + ExtraSize;
            if (Size <= BlockMapSize || start + 4 > data.Length || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start)) != AttributeMagic)
                return BlockMap.ToArray();

            var attributes = data.AsSpan(start + 4);
            var position = 0;
            // The list ends with four zero bytes
            while (position + 16 <= attributes.Length && BinaryPrimitives.ReadUInt32LittleEndian(attributes[position..]) != 0)
            {
                int nameLength = attributes[position];
                if (position + 16 + nameLength > attributes.Length)
                    break;
                if (attributes[position + 1] == AttributeIndexSystem && attributes.Slice(position + 16, nameLength).SequenceEqual("data"u8))
                {
                    int offset = BinaryPrimitives.ReadUInt16LittleEndian(attributes[(position + 2)..]);
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(attributes[(position + 8)..]);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(attributes[(position + 4)..]) != 0 || offset + (long)length > attributes.Length)
                        throw new InvalidDataException("The content that is stored in the inode is damaged.");
                    return [.. BlockMap, .. attributes.Slice(offset, (int)length)];
                }
                position += (16 + nameLength + 3) & ~3;
            }
            return BlockMap.ToArray();
        }
    }
}
