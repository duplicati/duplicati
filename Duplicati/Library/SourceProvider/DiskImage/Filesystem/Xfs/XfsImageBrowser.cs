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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;

/// <summary>
/// Lists and reads single files from an XFS partition in a full disk backup, without restoring the partition.
/// The log is not replayed, so for a filesystem that was mounted during the backup, the latest changes can be missing.
/// </summary>
public sealed class XfsImageBrowser : InodeImageBrowser
{
    private static readonly string LOGTAG = Log.LogTagFromType<XfsImageBrowser>();

    private const ushort InodeMagic = 0x494E; // "IN"
    private const int InodeCoreSize = 100;
    private const int InodeCoreSizeVersion3 = 176;

    private const ushort ModeTypeMask = 0xF000;
    private const ushort ModeDirectory = 0x4000;
    private const ushort ModeFile = 0x8000;

    private const byte FormatLocal = 1;
    private const byte FormatExtents = 2;
    private const byte FormatTree = 3;

    private const ushort FlagRealtime = 0x1;
    private const ulong Flag2BigTime = 0x8;
    private const ulong Flag2LargeExtentCounts = 0x10;
    /// <summary>The inode holds metadata of the filesystem, and is not a file of the user.</summary>
    private const ulong Flag2Metadata = 0x20;

    private const int ExtentSize = 16;
    private const uint TreeMagic = 0x424D4150; // "BMAP"
    private const uint TreeMagicVersion5 = 0x424D4133; // "BMA3"
    private const int TreeHeaderSize = 24;
    private const int TreeHeaderSizeVersion5 = 72;
    private const int MaxTreeLevels = 16;

    private const uint FolderBlockMagic = 0x58443242; // "XD2B", a folder with one block
    private const uint FolderBlockMagicVersion5 = 0x58444233; // "XDB3"
    private const uint FolderDataMagic = 0x58443244; // "XD2D", a block of a larger folder
    private const uint FolderDataMagicVersion5 = 0x58444433; // "XDD3"
    private const int FolderHeaderSize = 16;
    private const int FolderHeaderSizeVersion5 = 64;
    private const ushort FolderFreeTag = 0xFFFF;

    private XfsSuperblock? m_superblock;
    private bool m_wasInUse;

    /// <summary>
    /// Creates a browser for one partition.
    /// </summary>
    /// <param name="metadata">Reads blocks of the partition from the backup, for the folders.</param>
    /// <param name="content">Reads blocks of the partition from the backup, for the content of files. It is used at the same time as the other one.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    public XfsImageBrowser(IImageBlockSource metadata, IImageBlockSource content, int blockSize)
        : base(metadata, content, blockSize)
    {
    }

    private XfsSuperblock Superblock => m_superblock ?? throw new InvalidOperationException("The partition is not loaded; call LoadAsync first.");

    /// <inheritdoc />
    public override long RootRecord => Superblock.RootInode;

    /// <inheritdoc />
    public override bool WasInUse => m_wasInUse;

    /// <inheritdoc />
    private protected override int FilesystemBlockSize => Superblock.BlockSize;

    /// <inheritdoc />
    private protected override long FilesystemBlockCount => Superblock.BlockCount;

    /// <inheritdoc />
    private protected override async Task LoadFilesystemAsync(CancellationToken cancellationToken)
    {
        var superblock = XfsSuperblock.TryParse(await MetadataReader.ReadAsync(0, XfsSuperblock.Size, cancellationToken).ConfigureAwait(false))
            ?? throw new InvalidDataException("The partition has no valid XFS superblock.");
        if (superblock.UnsupportedReason is { } reason)
            throw new NotSupportedException(reason);

        m_wasInUse = !await XfsLog.WasUnmountedAsync(MetadataReader, superblock, cancellationToken).ConfigureAwait(false);
        if (m_wasInUse)
            Log.WriteWarningMessage(LOGTAG, "XfsBrowseMounted", null, "The XFS filesystem was in use during the backup, so the latest changes to its files can be missing, and a file that was changed can have the wrong content");
        m_superblock = superblock;
    }

    /// <inheritdoc />
    private protected override async Task<Dictionary<long, ImageInode>> ReadInodesAsync(IEnumerable<long> numbers, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var offsets = new Dictionary<long, long>();
        var addresses = new SortedSet<long>();
        foreach (var number in numbers)
        {
            var offset = superblock.GetInodePosition(number);
            if (offset >= 0 && offsets.TryAdd(number, offset))
                MetadataReader.AddBlocks(addresses, offset, superblock.InodeSize);
        }
        await MetadataReader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<long, ImageInode>();
        // Reading in the order of the disk reads each block of the backup once
        foreach (var (number, offset) in offsets.OrderBy(x => x.Value))
        {
            var inode = new Inode(await MetadataReader.ReadAsync(offset, superblock.InodeSize, cancellationToken).ConfigureAwait(false));
            if (inode.IsInUse(number))
                result[number] = inode;
        }
        return result;
    }

    /// <inheritdoc />
    private protected override async Task<List<(long Inode, string Name)>> ReadFolderNamesAsync(ImageInode inode, CancellationToken cancellationToken)
    {
        var superblock = Superblock;
        var folder = (Inode)inode;
        var names = new List<(long Inode, string Name)>();
        if (folder.HasInlineData)
        {
            ParseShortFolder(folder.ReadInlineData(), superblock.HasFileTypes, names);
            return names;
        }

        // The index of a large folder is far after its size, so only the blocks with names are read
        var extents = await ReadExtentsAsync(folder, cancellationToken).ConfigureAwait(false);
        var addresses = new SortedSet<long>();
        foreach (var extent in extents)
            MetadataReader.AddBlocks(addresses, extent.Block * superblock.BlockSize, extent.Count * superblock.BlockSize);
        await MetadataReader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        // The parts of a folder block can be in different places
        var blocksPerFolderBlock = superblock.FolderBlockSize / superblock.BlockSize;
        var buffer = new byte[superblock.FolderBlockSize];
        var current = -1L;
        foreach (var extent in extents)
            for (var i = 0L; i < extent.Count; i++)
            {
                var number = (extent.FileBlock + i) / blocksPerFolderBlock;
                if (number != current)
                {
                    if (current >= 0)
                        ParseFolderBlock(buffer, superblock.HasFileTypes, names);
                    Array.Clear(buffer);
                    current = number;
                }
                var data = await MetadataReader.ReadAsync((extent.Block + i) * superblock.BlockSize, superblock.BlockSize, cancellationToken).ConfigureAwait(false);
                data.CopyTo(buffer, (int)((extent.FileBlock + i) % blocksPerFolderBlock) * superblock.BlockSize);
            }
        if (current >= 0)
            ParseFolderBlock(buffer, superblock.HasFileTypes, names);

        return names;
    }

    /// <summary>
    /// Reads the entries of a small folder, which are in its inode.
    /// </summary>
    private static void ParseShortFolder(ReadOnlySpan<byte> data, bool hasFileTypes, List<(long Inode, string Name)> names)
    {
        if (data.Length < 6)
            throw new InvalidDataException("The folder is damaged.");
        int count = data[0];
        // The numbers have 8 bytes if one of them needs this. The first number is the parent folder.
        var numberSize = data[1] > 0 ? 8 : 4;
        var position = 2 + numberSize;
        for (var i = 0; i < count; i++)
        {
            if (position >= data.Length)
                throw new InvalidDataException("The folder is damaged.");
            int nameLength = data[position];
            var number = position + 3 + nameLength + (hasFileTypes ? 1 : 0);
            if (number + numberSize > data.Length)
                throw new InvalidDataException("The folder is damaged.");
            AddName(names, numberSize == 8 ? BinaryPrimitives.ReadInt64BigEndian(data[number..]) : BinaryPrimitives.ReadUInt32BigEndian(data[number..]), data.Slice(position + 3, nameLength));
            position = number + numberSize;
        }
    }

    /// <summary>
    /// Reads the entries in one block of a folder.
    /// </summary>
    private static void ParseFolderBlock(ReadOnlySpan<byte> data, bool hasFileTypes, List<(long Inode, string Name)> names)
    {
        var magic = BinaryPrimitives.ReadUInt32BigEndian(data);
        var position = magic is FolderBlockMagicVersion5 or FolderDataMagicVersion5 ? FolderHeaderSizeVersion5 : FolderHeaderSize;
        var end = (long)data.Length;
        if (magic is FolderBlockMagic or FolderBlockMagicVersion5)
            // The index is at the end, with its number of entries in the tail
            end -= 8 + BinaryPrimitives.ReadUInt32BigEndian(data[^8..]) * 8L;
        else if (magic is not (FolderDataMagic or FolderDataMagicVersion5))
            end = -1;

        while (position < end)
        {
            var isFree = BinaryPrimitives.ReadUInt16BigEndian(data[position..]) == FolderFreeTag;
            // Free space can have 8 bytes, but an entry has at least 16
            int nameLength = isFree || position + 16 > end ? 0 : data[position + 8];
            // The number, the length of the name, the name, the type and the position, rounded up to 8 bytes
            int length = isFree ? BinaryPrimitives.ReadUInt16BigEndian(data[(position + 2)..]) : (8 + 1 + nameLength + (hasFileTypes ? 1 : 0) + 2 + 7) & ~7;
            if (length < 8 || length % 8 != 0 || position + length > end || (!isFree && nameLength == 0))
            {
                end = -1;
                break;
            }
            if (!isFree)
                AddName(names, BinaryPrimitives.ReadInt64BigEndian(data[position..]), data.Slice(position + 9, nameLength));
            position += length;
        }

        if (end < 0)
            Log.WriteWarningMessage(LOGTAG, "XfsBrowseDamagedFolder", null, "A folder has a damaged block, so some of its files can be missing");
    }

    /// <inheritdoc />
    private protected override async Task<List<Extent>> ReadExtentsAsync(ImageInode file, CancellationToken cancellationToken)
    {
        var inode = (Inode)file;
        var superblock = Superblock;
        var blockCount = inode.Size / superblock.BlockSize + (inode.Size % superblock.BlockSize > 0 ? 1 : 0);
        var found = new List<Extent>();
        switch (inode.Format)
        {
            case FormatExtents:
                if (inode.ExtentCount * ExtentSize > inode.DataFork.Length)
                    throw Damaged();
                AddExtents(inode.DataFork, (int)inode.ExtentCount, found);
                break;
            case FormatTree:
                await ReadExtentTreeAsync(inode, found, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw Damaged();
        }
        return NormalizeExtents(found, blockCount);
    }

    private static InvalidDataException Damaged() => new("The block list of the file is damaged.");

    /// <summary>
    /// Reads the extents of a file with many of them, one level of the tree at a time.
    /// </summary>
    private async Task ReadExtentTreeAsync(Inode inode, List<Extent> found, CancellationToken cancellationToken)
    {
        // The root in the inode has a short header: the level and the number of entries
        var root = inode.DataFork.ToArray();
        if (root.Length < 4)
            throw Damaged();
        int level = BinaryPrimitives.ReadUInt16BigEndian(root);
        if (level is 0 or > MaxTreeLevels)
            throw Damaged();

        var seen = new HashSet<long>();
        var children = new List<long>();
        AddChildren(root, 4, BinaryPrimitives.ReadUInt16BigEndian(root.AsSpan(2)), children);
        var headerSize = Superblock.IsVersion5 ? TreeHeaderSizeVersion5 : TreeHeaderSize;
        while (true)
        {
            level--;
            var nodes = await ReadIndexBlocksAsync(children, seen, cancellationToken).ConfigureAwait(false);
            children = [];
            foreach (var node in nodes)
            {
                int count = BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(6));
                if (BinaryPrimitives.ReadUInt32BigEndian(node) != (Superblock.IsVersion5 ? TreeMagicVersion5 : TreeMagic)
                    || BinaryPrimitives.ReadUInt16BigEndian(node.AsSpan(4)) != level)
                    throw Damaged();
                if (level > 0)
                    AddChildren(node, headerSize, count, children);
                else if (headerSize + count * ExtentSize <= node.Length)
                    AddExtents(node.AsSpan(headerSize), count, found);
                else
                    throw Damaged();
            }
            if (level == 0)
                return;
        }
    }

    /// <summary>
    /// Adds the blocks of the next level. The space after the header has all the keys, and then the numbers of the blocks.
    /// </summary>
    private void AddChildren(ReadOnlySpan<byte> node, int headerSize, int count, List<long> children)
    {
        var capacity = (node.Length - headerSize) / 16;
        if (count == 0 || count > capacity)
            throw Damaged();
        for (var i = 0; i < count; i++)
            children.Add(Superblock.GetBlockPosition(BinaryPrimitives.ReadInt64BigEndian(node[(headerSize + (capacity + i) * 8)..])));
    }

    /// <summary>
    /// Adds extents, except for those that are allocated but not written, which read as zeros.
    /// </summary>
    private void AddExtents(ReadOnlySpan<byte> data, int count, List<Extent> found)
    {
        for (var i = 0; i < count; i++)
        {
            // From the highest bit: 1 for not written, 54 for the block in the file, 52 for the number of the block, 21 for the length
            var high = BinaryPrimitives.ReadUInt64BigEndian(data[(i * ExtentSize)..]);
            var low = BinaryPrimitives.ReadUInt64BigEndian(data[(i * ExtentSize + 8)..]);
            var length = (long)(low & 0x1FFFFF);
            if (high >> 63 != 0 || length == 0)
                continue;
            found.Add(new Extent((long)(high >> 9), Superblock.GetBlockPosition((long)((high & 0x1FF) << 43 | low >> 21)), length));
        }
    }

    /// <summary>
    /// The parts of an inode that are needed to list and read files.
    /// </summary>
    private sealed class Inode(byte[] data) : ImageInode
    {
        private ushort Mode => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        private byte Version => data[4];
        private ulong Flags2 => Version >= 3 ? BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(120)) : 0;

        /// <summary>The way that the content is stored.</summary>
        public byte Format => data[5];

        /// <summary>True if this is the inode with a number, and it has a type and a name. The inode of a deleted file has no name.</summary>
        public bool IsInUse(long number)
            => BinaryPrimitives.ReadUInt16BigEndian(data) == InodeMagic && Mode != 0
                && (Version == 1 ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16))) != 0
                && (Version < 3 || BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(152)) == number)
                && (Flags2 & Flag2Metadata) == 0;

        public override bool IsDirectory => (Mode & ModeTypeMask) == ModeDirectory;
        public override bool IsFile => (Mode & ModeTypeMask) == ModeFile;
        public override long Size => BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(56));
        public override string? UnreadableReason
            => IsFile && (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(90)) & FlagRealtime) != 0 ? "its content is in the realtime section of the filesystem"
                : Size < 0 ? "its size is not valid"
                : null;

        public override DateTime LastModified
        {
            get
            {
                var time = data.AsSpan(40);
                if ((Flags2 & Flag2BigTime) != 0)
                    // Nanoseconds since the first time that the old format can hold
                    return DateTime.UnixEpoch.AddSeconds(int.MinValue).AddTicks((long)(BinaryPrimitives.ReadUInt64BigEndian(time) / 100));
                return DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadInt32BigEndian(time)).AddTicks(Math.Min(BinaryPrimitives.ReadUInt32BigEndian(time[4..]), 999_999_999) / 100);
            }
        }

        /// <summary>The number of extents of the content.</summary>
        public long ExtentCount => (Flags2 & Flag2LargeExtentCounts) != 0
            ? BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(24)) & long.MaxValue >> 8
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(76));

        /// <summary>The space for the content or the list of its blocks. The extended attributes can follow it.</summary>
        public ReadOnlySpan<byte> DataFork
        {
            get
            {
                var start = Version >= 3 ? InodeCoreSizeVersion3 : InodeCoreSize;
                var length = data[82] * 8;
                return length > 0 && start + length <= data.Length ? data.AsSpan(start, length) : data.AsSpan(start);
            }
        }

        public override bool HasInlineData => Format == FormatLocal;

        public override byte[] ReadInlineData()
            => Size <= DataFork.Length ? DataFork[..(int)Size].ToArray() : throw new InvalidDataException("The content that is stored in the inode is damaged.");
    }
}
