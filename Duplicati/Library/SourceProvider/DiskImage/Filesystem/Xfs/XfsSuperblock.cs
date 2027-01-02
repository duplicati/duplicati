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
using System.Numerics;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;

/// <summary>
/// The parts of the superblock of an XFS filesystem that are needed to find the files. All numbers of XFS are big-endian.
/// The filesystem is split into allocation groups. The number of a block or an inode has the number of the group in its
/// high bits, and the size of a group is often not a power of two, so the numbers are not positions.
/// </summary>
internal sealed class XfsSuperblock
{
    /// <summary>The size of the superblock.</summary>
    public const int Size = 512;

    private const int VersionMask = 0xF;
    /// <summary>The feature of version 4 for the folder format that is the only one of version 5.</summary>
    private const int VersionFolders2 = 0x2000;
    /// <summary>The feature of version 4 that the second field with features is in use.</summary>
    private const int VersionMoreFeatures = 0x8000;
    private const uint Features2FileType = 0x200;

    private const uint IncompatFileType = 0x1;
    /// <summary>The filesystem has to be repaired before it can be used.</summary>
    private const uint IncompatNeedsRepair = 0x10;
    /// <summary>
    /// The features that do not change how files are found, or that are handled: file types in folders, sparse inodes, a changed
    /// UUID, large timestamps, large extent counts, exchanged ranges, parent pointers, and a folder tree for metadata.
    /// </summary>
    private const uint KnownIncompat = 0x1FF;

    private readonly uint m_incompat;
    private readonly bool m_hasFolders2;

    private XfsSuperblock(ReadOnlySpan<byte> data)
    {
        BlockSize = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        BlockCount = BinaryPrimitives.ReadInt64BigEndian(data[8..]);
        LogStart = BinaryPrimitives.ReadInt64BigEndian(data[48..]);
        RootInode = BinaryPrimitives.ReadInt64BigEndian(data[56..]);
        GroupBlocks = BinaryPrimitives.ReadUInt32BigEndian(data[84..]);
        GroupCount = BinaryPrimitives.ReadUInt32BigEndian(data[88..]);
        LogBlocks = BinaryPrimitives.ReadUInt32BigEndian(data[96..]);
        var version = BinaryPrimitives.ReadUInt16BigEndian(data[100..]);
        InodeSize = BinaryPrimitives.ReadUInt16BigEndian(data[104..]);
        InodesPerBlock = BinaryPrimitives.ReadUInt16BigEndian(data[106..]);
        GroupBits = data[124];
        InodeBits = data[123];
        IsVersion5 = (version & VersionMask) == 5;
        FolderBlockBits = data[192];
        m_hasFolders2 = IsVersion5 || (version & VersionFolders2) != 0;
        m_incompat = IsVersion5 ? BinaryPrimitives.ReadUInt32BigEndian(data[216..]) : 0;
        HasFileTypes = IsVersion5
            ? (m_incompat & IncompatFileType) != 0
            : (version & VersionMoreFeatures) != 0 && (BinaryPrimitives.ReadUInt32BigEndian(data[200..]) & Features2FileType) != 0;
    }

    /// <summary>The size of a block in bytes.</summary>
    public int BlockSize { get; }
    /// <summary>The number of blocks.</summary>
    public long BlockCount { get; }
    /// <summary>The size of the filesystem in bytes.</summary>
    public long TotalSize => BlockCount * BlockSize;
    /// <summary>The number of blocks in a group. The last group can be smaller.</summary>
    public long GroupBlocks { get; }
    /// <summary>The number of groups.</summary>
    public long GroupCount { get; }
    /// <summary>The number of bits for a block in a group.</summary>
    private int GroupBits { get; }
    /// <summary>The number of bits for an inode in a block.</summary>
    private int InodeBits { get; }
    private int FolderBlockBits { get; }
    public int InodesPerBlock { get; }
    public int InodeSize { get; }
    public long RootInode { get; }
    /// <summary>The number of the first block of the log, or zero if it is on another device.</summary>
    public long LogStart { get; }
    /// <summary>The number of blocks of the log.</summary>
    public long LogBlocks { get; }
    /// <summary>True for the format with checksums, which has longer headers.</summary>
    public bool IsVersion5 { get; }
    /// <summary>True if the entries of folders have the type of the file.</summary>
    public bool HasFileTypes { get; }
    /// <summary>The size of a block of a folder in bytes, which can be several blocks.</summary>
    public int FolderBlockSize => BlockSize << FolderBlockBits;

    /// <summary>
    /// The reason that the files cannot be read, or null.
    /// </summary>
    public string? UnsupportedReason
        => (m_incompat & IncompatNeedsRepair) != 0 ? "The filesystem is marked as damaged and needs a repair."
            : (m_incompat & ~KnownIncompat) != 0 || !m_hasFolders2 ? "The filesystem uses features that are not supported."
            : null;

    /// <summary>
    /// Reads a superblock.
    /// </summary>
    /// <param name="data">The first <see cref="Size"/> bytes of the partition.</param>
    /// <returns>The superblock, or null if it is not a valid one.</returns>
    public static XfsSuperblock? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < Size || !data.StartsWith("XFSB"u8)
            || (BinaryPrimitives.ReadUInt16BigEndian(data[100..]) & VersionMask) is not (4 or 5)
            || BinaryPrimitives.ReadUInt32BigEndian(data[4..]) is < 512 or > 65536)
            return null;

        var result = new XfsSuperblock(data);
        return BitOperations.IsPow2(result.BlockSize)
            && data[120] == BitOperations.Log2((uint)result.BlockSize)
            && result.InodeSize is >= 256 and <= 2048 && BitOperations.IsPow2(result.InodeSize)
            && result.InodesPerBlock == result.BlockSize / result.InodeSize && result.InodesPerBlock > 0
            && result.InodeBits == BitOperations.Log2((uint)result.InodesPerBlock)
            && result.GroupBlocks > 0 && result.GroupBits <= 31 && result.GroupBlocks <= 1L << result.GroupBits
            && result.GroupCount > 0
            && result.BlockCount > (result.GroupCount - 1) * result.GroupBlocks && result.BlockCount <= result.GroupCount * result.GroupBlocks
            && result.BlockCount <= long.MaxValue / result.BlockSize
            && result.FolderBlockBits <= 7 && result.FolderBlockSize <= 65536
            && result.RootInode > 0
                ? result
                : null;
    }

    /// <summary>
    /// Finds the position of a block, counted in blocks from the start of the partition.
    /// </summary>
    /// <param name="number">The number of the block.</param>
    /// <returns>The position, or -1 if there is no such block.</returns>
    public long GetBlockPosition(long number)
    {
        var group = number >> GroupBits;
        var block = number & ((1L << GroupBits) - 1);
        if (number < 0 || group >= GroupCount || block >= GroupBlocks)
            return -1;
        var position = group * GroupBlocks + block;
        return position < BlockCount ? position : -1;
    }

    /// <summary>
    /// Finds the position of an inode in bytes from the start of the partition.
    /// </summary>
    /// <param name="number">The number of the inode.</param>
    /// <returns>The position, or -1 if there is no such inode.</returns>
    public long GetInodePosition(long number)
    {
        var block = number <= 0 ? -1 : GetBlockPosition(number >> InodeBits);
        return block < 0 ? -1 : block * BlockSize + (number & (InodesPerBlock - 1)) * InodeSize;
    }
}
