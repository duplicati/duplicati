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
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;

/// <summary>
/// The parts of an ext2, ext3 or ext4 superblock that are needed to find the free space and the files.
/// </summary>
internal sealed class ExtSuperblock
{
    /// <summary>
    /// The offset of the superblock in the partition.
    /// </summary>
    public const int Offset = 1024;

    /// <summary>
    /// The size of the superblock.
    /// </summary>
    public const int Size = 1024;

    private const ushort Magic = 0xEF53;

    private const ushort StateValid = 0x1;
    private const ushort StateError = 0x2;

    private const uint CompatHasJournal = 0x4;
    private const uint CompatSparseSuper2 = 0x200;

    private const uint IncompatRecover = 0x4;
    private const uint IncompatMetaBg = 0x10;
    private const uint IncompatExtents = 0x40;
    private const uint Incompat64Bit = 0x80;
    private const uint IncompatFlexBg = 0x200;

    private const uint RoCompatSparseSuper = 0x1;
    private const uint RoCompatHugeFile = 0x8;
    private const uint RoCompatGdtCsum = 0x10;
    private const uint RoCompatDirNlink = 0x20;
    private const uint RoCompatExtraIsize = 0x40;
    private const uint RoCompatBigAlloc = 0x200;
    private const uint RoCompatMetadataCsum = 0x400;

    /// <summary>
    /// The incompatible features that do not change how free space is recorded: filetype, meta_bg, extents, 64bit,
    /// mmp, flex_bg, ea_inode, dirdata, metadata_csum_seed, large_dir, inline_data, encrypt and casefold.
    /// </summary>
    private const uint KnownIncompat = 0x2 | IncompatRecover | IncompatMetaBg | IncompatExtents | Incompat64Bit
        | 0x100 | IncompatFlexBg | 0x400 | 0x1000 | 0x2000 | 0x4000 | 0x8000 | 0x10000 | 0x20000;

    /// <summary>
    /// The read-only compatible features that do not change how free space is recorded: sparse_super, large_file,
    /// btree_dir, huge_file, uninit_bg, dir_nlink, extra_isize, quota, bigalloc, metadata_csum, read-only, project,
    /// shared_blocks, verity and orphan_present.
    /// </summary>
    private const uint KnownRoCompat = RoCompatSparseSuper | 0x2 | 0x4 | RoCompatHugeFile | RoCompatGdtCsum | RoCompatDirNlink
        | RoCompatExtraIsize | 0x100 | RoCompatBigAlloc | RoCompatMetadataCsum | 0x1000 | 0x2000 | 0x4000 | 0x8000 | 0x10000;

    private readonly ushort m_state;
    private readonly uint m_compat;
    private readonly uint m_incompat;
    private readonly uint m_roCompat;
    private readonly uint m_firstMetaBg;
    private readonly uint m_backupGroup1;
    private readonly uint m_backupGroup2;

    /// <summary>Gets the size of a block, in bytes.</summary>
    public int BlockSize { get; }

    /// <summary>Gets the number of blocks that one bit of a block bitmap stands for. Only more than one with bigalloc.</summary>
    public int BlocksPerCluster { get; }

    /// <summary>Gets the number of blocks in the filesystem.</summary>
    public long BlockCount { get; }

    /// <summary>Gets the first block of the first group.</summary>
    public uint FirstDataBlock { get; }

    /// <summary>Gets the block that holds the superblock. With bigalloc, this is not always the first data block.</summary>
    public long SuperblockBlock => Offset / BlockSize;

    /// <summary>Gets the number of blocks in a group.</summary>
    public uint BlocksPerGroup { get; }

    /// <summary>Gets the number of blocks of the inode table of a group.</summary>
    public long InodeTableBlocks { get; }

    /// <summary>Gets the number of blocks kept free for growing the group descriptor table.</summary>
    public int ReservedGdtBlocks { get; }

    /// <summary>Gets the size of a group descriptor, in bytes.</summary>
    public int DescriptorSize { get; }

    /// <summary>Gets the number of block groups.</summary>
    public long GroupCount { get; }

    /// <summary>Gets the size of the filesystem, in bytes.</summary>
    public long TotalSize => BlockCount * BlockSize;

    /// <summary>Gets the number of group descriptors in a block.</summary>
    public int DescriptorsPerBlock => BlockSize / DescriptorSize;

    /// <summary>Gets the number of blocks with group descriptors.</summary>
    public long DescriptorBlocks => (GroupCount + DescriptorsPerBlock - 1) / DescriptorsPerBlock;

    /// <summary>Gets the number of descriptor blocks that are stored together after the superblock.</summary>
    public long LeadingDescriptorBlocks => HasMetaBg ? Math.Min(m_firstMetaBg, DescriptorBlocks) : DescriptorBlocks;

    /// <summary>Gets a value indicating whether groups can have a block bitmap that was never written.</summary>
    public bool HasUninitializedGroups => (m_roCompat & (RoCompatGdtCsum | RoCompatMetadataCsum)) != 0;

    private bool HasMetaBg => (m_incompat & IncompatMetaBg) != 0;

    /// <summary>Gets the number of inodes in the filesystem.</summary>
    public uint InodeCount { get; }

    /// <summary>Gets the number of inodes in a group.</summary>
    public uint InodesPerGroup { get; }

    /// <summary>Gets the size of an inode, in bytes.</summary>
    public int InodeSize { get; }

    /// <summary>Gets a value indicating whether the inodes can be found with the values in the superblock.</summary>
    public bool HasValidInodeLayout => InodesPerGroup > 0 && InodeSize >= 128 && InodeSize <= BlockSize && (InodeSize & (InodeSize - 1)) == 0;

    /// <summary>Gets a value indicating whether files can be stored in a way that is not known.</summary>
    public bool HasUnknownLayout => (m_incompat & ~KnownIncompat) != 0;

    /// <summary>
    /// Gets a value indicating whether the filesystem is mounted or was not unmounted cleanly. The journal can
    /// then hold changes that are not in their place on the disk. Without a journal, only the state tells it.
    /// </summary>
    public bool WasInUse => (m_incompat & IncompatRecover) != 0 || (m_state & StateValid) == 0;

    /// <summary>
    /// Gets the type of the filesystem.
    /// </summary>
    public FileSystemType Type
        => (m_incompat & (IncompatExtents | Incompat64Bit | IncompatFlexBg)) != 0
            || (m_roCompat & (RoCompatHugeFile | RoCompatGdtCsum | RoCompatDirNlink | RoCompatExtraIsize | RoCompatBigAlloc | RoCompatMetadataCsum)) != 0
            ? FileSystemType.Ext4
            : (m_compat & CompatHasJournal) != 0 ? FileSystemType.Ext3 : FileSystemType.Ext2;

    private ExtSuperblock(ReadOnlySpan<byte> data)
    {
        BlockSize = 1024 << (int)ReadUInt32(data, 0x18);
        m_state = ReadUInt16(data, 0x3A);

        // The first revision has no feature flags
        if (ReadUInt32(data, 0x4C) > 0)
        {
            m_compat = ReadUInt32(data, 0x5C);
            m_incompat = ReadUInt32(data, 0x60);
            m_roCompat = ReadUInt32(data, 0x64);
        }

        var is64Bit = (m_incompat & Incompat64Bit) != 0;
        BlockCount = ReadUInt32(data, 0x04) | (is64Bit ? (long)ReadUInt32(data, 0x150) << 32 : 0);
        FirstDataBlock = ReadUInt32(data, 0x14);
        BlocksPerGroup = ReadUInt32(data, 0x20);
        BlocksPerCluster = (m_roCompat & RoCompatBigAlloc) != 0 ? 1 << (int)(ReadUInt32(data, 0x1C) - ReadUInt32(data, 0x18)) : 1;
        ReservedGdtBlocks = ReadUInt16(data, 0xCE);
        DescriptorSize = is64Bit ? ReadUInt16(data, 0xFE) : 32;
        m_firstMetaBg = ReadUInt32(data, 0x104);
        m_backupGroup1 = ReadUInt32(data, 0x24C);
        m_backupGroup2 = ReadUInt32(data, 0x250);

        InodeCount = ReadUInt32(data, 0x00);
        InodesPerGroup = ReadUInt32(data, 0x28);
        InodeSize = ReadUInt32(data, 0x4C) > 0 ? ReadUInt16(data, 0x58) : 128;
        InodeTableBlocks = ((long)InodesPerGroup * InodeSize + BlockSize - 1) / BlockSize;
        GroupCount = (BlockCount - FirstDataBlock + BlocksPerGroup - 1) / BlocksPerGroup;
    }

    /// <summary>
    /// Parses a superblock.
    /// </summary>
    /// <param name="data">The bytes of the superblock.</param>
    /// <returns>The superblock, or null if the data is not a valid superblock.</returns>
    public static ExtSuperblock? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < Size || ReadUInt16(data, 0x38) != Magic)
            return null;

        // Check the values that the others are calculated from
        var logBlockSize = ReadUInt32(data, 0x18);
        var logClusterSize = ReadUInt32(data, 0x1C);
        if (logBlockSize > 6 || ReadUInt32(data, 0x20) == 0 || ReadUInt32(data, 0x14) > 1)
            return null;
        if (ReadUInt32(data, 0x4C) > 0 && (ReadUInt32(data, 0x64) & RoCompatBigAlloc) != 0 && (logClusterSize < logBlockSize || logClusterSize > 20))
            return null;

        var result = new ExtSuperblock(data);
        if (result.BlockCount <= result.FirstDataBlock
            || result.BlockCount > long.MaxValue / result.BlockSize
            || result.BlocksPerGroup % result.BlocksPerCluster != 0
            || result.BlocksPerGroup / result.BlocksPerCluster > 8 * result.BlockSize
            || result.DescriptorSize < 32 || result.DescriptorSize > result.BlockSize || result.BlockSize % result.DescriptorSize != 0
            || result.GroupCount * result.DescriptorSize > int.MaxValue)
            return null;

        return result;
    }

    /// <summary>
    /// Tells why the block bitmaps cannot be used to skip the free space.
    /// </summary>
    /// <returns>The reason, or null if the block bitmaps can be used.</returns>
    public string? GetUnusableReason()
    {
        // The journal can hold newer versions of the block bitmaps than the disk. Blocks that
        // look free may then belong to files that appear when the journal is replayed.
        if ((m_incompat & IncompatRecover) != 0)
            return "it is mounted or was not unmounted cleanly";
        // Without a journal, this is how a mounted filesystem is marked
        if ((m_state & StateValid) == 0)
            return "it is mounted or was not unmounted cleanly";
        if ((m_state & StateError) != 0)
            return "it has errors";
        if ((m_incompat & ~KnownIncompat) != 0 || (m_roCompat & ~KnownRoCompat) != 0)
            return "it uses features that are not supported";
        return null;
    }

    /// <summary>
    /// Gets the first block of a group.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <returns>The first block.</returns>
    public long GetGroupStart(long group) => FirstDataBlock + group * BlocksPerGroup;

    /// <summary>
    /// Gets the number of blocks in a group. The last group can be smaller than the others.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <returns>The number of blocks.</returns>
    public long GetGroupBlocks(long group) => Math.Min(BlocksPerGroup, BlockCount - GetGroupStart(group));

    /// <summary>
    /// Gets the position of a block with group descriptors.
    /// </summary>
    /// <param name="index">The index of the descriptor block.</param>
    /// <returns>The block number.</returns>
    public long GetDescriptorBlock(long index)
    {
        if (index < LeadingDescriptorBlocks)
            return SuperblockBlock + 1 + index;

        // With meta_bg, the descriptors are stored in the first of the groups they describe
        var group = index * DescriptorsPerBlock;
        var skip = HasSuperblock(group) ? 1 : 0;
        if (BlockSize == 1024 && index == 0 && FirstDataBlock == 0)
            skip++;
        return GetGroupStart(group) + skip;
    }

    /// <summary>
    /// Gets the number of blocks at the start of a group that hold the superblock and the group descriptors.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <returns>The number of blocks.</returns>
    public long GetLeadingMetadataBlocks(long group)
    {
        var count = 0L;
        if (HasSuperblock(group))
            count += 1;

        var metaGroup = group / DescriptorsPerBlock;
        if (!HasMetaBg || metaGroup < m_firstMetaBg)
        {
            if (count > 0)
                count += LeadingDescriptorBlocks + ReservedGdtBlocks;
        }
        else
        {
            // The descriptors are in the first group they describe, with copies in the second and the last
            var position = group % DescriptorsPerBlock;
            if (position == 0 || position == 1 || position == DescriptorsPerBlock - 1)
                count += 1;
        }

        return count;
    }

    /// <summary>
    /// Checks if a group has a copy of the superblock.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <returns>True if the group has a copy.</returns>
    private bool HasSuperblock(long group)
    {
        if (group == 0)
            return true;
        if ((m_compat & CompatSparseSuper2) != 0)
            return group == m_backupGroup1 || group == m_backupGroup2;
        if (group == 1 || (m_roCompat & RoCompatSparseSuper) == 0)
            return true;
        return IsPowerOf(group, 3) || IsPowerOf(group, 5) || IsPowerOf(group, 7);
    }

    private static bool IsPowerOf(long value, int factor)
    {
        while (value % factor == 0)
            value /= factor;
        return value == 1;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
