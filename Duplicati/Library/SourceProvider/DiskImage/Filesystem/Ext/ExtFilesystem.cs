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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;

/// <summary>
/// Metadata for ext2, ext3 and ext4 filesystems.
/// </summary>
public sealed record ExtFilesystemMetadata
{
    /// <summary>
    /// Gets the block size used for reading/writing data.
    /// </summary>
    public int BlockSize { get; init; }

    /// <summary>
    /// Gets the allocation unit of the filesystem, in bytes.
    /// </summary>
    public int ClusterSize { get; init; }

    /// <summary>
    /// Gets the size of the filesystem, in bytes.
    /// </summary>
    public long FilesystemSize { get; init; }

    /// <summary>
    /// Gets a value indicating whether the free space is skipped.
    /// </summary>
    public bool SkipsFreeSpace { get; init; }
}

/// <summary>
/// Represents an ext2, ext3 or ext4 filesystem.
/// Gives the same access to the raw blocks as <see cref="UnknownFilesystem"/>, but the free space is not read.
/// </summary>
internal class ExtFilesystem : UsedBlocksFilesystem
{
    /// <summary>
    /// The log tag for this class.
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType<ExtFilesystem>();

    /// <summary>
    /// The flag of a group whose block bitmap was never written.
    /// </summary>
    private const ushort GroupBlockUninitialized = 0x2;

    /// <summary>
    /// The superblock, or null if it could not be read.
    /// </summary>
    private readonly ExtSuperblock? m_superblock;

    /// <summary>
    /// The reason that all blocks must be read.
    /// </summary>
    private readonly string? m_unusableReason;

    private ExtFilesystem(IPartition partition, int blockSize, FileSystemType type, ExtSuperblock? superblock, bool[]? used, string? unusableReason)
        : base(partition, blockSize, type, used)
    {
        m_superblock = superblock;
        m_unusableReason = unusableReason;
    }

    /// <summary>
    /// Creates the filesystem and finds its free space.
    /// </summary>
    /// <param name="partition">The partition with the filesystem.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="blockSize">The block size for reading (default is 1MB).</param>
    /// <returns>The filesystem.</returns>
    public static async Task<ExtFilesystem> CreateAsync(IPartition partition, CancellationToken cancellationToken, int blockSize = 1024 * 1024)
    {
        var disk = partition.PartitionTable.RawDisk ?? throw new ArgumentException("The partition has no disk.", nameof(partition));
        var superblock = await ReadSuperblockAsync(disk, partition.StartOffset, partition.Size, cancellationToken).ConfigureAwait(false);

        var reason = superblock == null
            ? "its superblock is not valid"
            : superblock.TotalSize > partition.Size
                ? "it is larger than the partition"
                : superblock.GetUnusableReason();

        bool[]? used = null;
        if (reason == null)
        {
            try
            {
                // The superblock can be left from before the partition was used for something else
                if (partition.Size >= SwapFilesystem.ProbeSize
                    && (SwapFilesystem.HasOtherSignature(await ReadAsync(disk, partition.StartOffset, SwapFilesystem.ProbeSize, cancellationToken).ConfigureAwait(false))
                        || await HasRaidMetadataAtEndAsync(disk, partition, cancellationToken).ConfigureAwait(false)))
                    reason = "the partition has the signature of another system, such as Linux RAID";
                else
                    used = await FindUsedBlocksAsync(disk, partition, superblock!, blockSize, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteVerboseMessage(LOGTAG, "ExtFreeSpaceFailed", ex, "Failed to find the free space of partition {0}", partition.PartitionNumber);
                reason = "its free space could not be read";
            }
        }

        // The type stays the same when all blocks are read, so the paths in the backup do not change
        return new ExtFilesystem(partition, blockSize, partition.FilesystemType, superblock, used, reason);
    }

    /// <summary>
    /// Detects the type of an ext2, ext3 or ext4 filesystem.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk where the partition starts.</param>
    /// <param name="size">The size of the partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The type, or <see cref="FileSystemType.Unknown"/> if the partition has another filesystem.</returns>
    public static async Task<FileSystemType> DetectAsync(IRawDisk disk, long offset, long size, CancellationToken cancellationToken)
    {
        try
        {
            return (await ReadSuperblockAsync(disk, offset, size, cancellationToken).ConfigureAwait(false))?.Type ?? FileSystemType.Unknown;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unable to read the partition
            return FileSystemType.Unknown;
        }
    }

    /// <inheritdoc />
    public override Task<object?> GetFilesystemMetadataAsync(CancellationToken cancellationToken)
        => Task.FromResult<object?>(new ExtFilesystemMetadata
        {
            BlockSize = m_blockSize,
            ClusterSize = m_superblock == null ? 0 : m_superblock.BlockSize * m_superblock.BlocksPerCluster,
            FilesystemSize = m_superblock?.TotalSize ?? 0,
            SkipsFreeSpace = m_used != null
        });

    /// <inheritdoc />
    public override async IAsyncEnumerable<IFile> ListFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (m_used == null)
            Log.WriteInformationMessage(LOGTAG, "ExtFreeSpaceNotSkipped", "The free space of the {0} filesystem on partition {1} is also read, because {2}", Type, Partition.PartitionNumber, m_unusableReason);

        await foreach (var file in base.ListFilesAsync(cancellationToken).ConfigureAwait(false))
            yield return file;
    }

    /// <summary>
    /// Reads the superblock of a partition.
    /// </summary>
    private static async Task<ExtSuperblock?> ReadSuperblockAsync(IRawDisk disk, long offset, long size, CancellationToken cancellationToken)
    {
        if (size < ExtSuperblock.Offset + ExtSuperblock.Size)
            return null;

        return ExtSuperblock.TryParse(await ReadAsync(disk, offset + ExtSuperblock.Offset, ExtSuperblock.Size, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Checks if a partition has the metadata of a Linux RAID near its end, as versions 0.90 and 1.0 do.
    /// A filesystem on a RAID 1 of these versions starts where the partition starts, so it looks the
    /// same as one from before the RAID, and all of it is read too.
    /// </summary>
    private static async Task<bool> HasRaidMetadataAtEndAsync(IRawDisk disk, IPartition partition, CancellationToken cancellationToken)
    {
        // Version 0.90 is in the last full 64 KiB, and version 1.0 is 8 to 12 KiB from the end
        foreach (var offset in new[] { partition.Size / 65536 * 65536 - 65536, (partition.Size - 8192) / 4096 * 4096 })
        {
            var data = await ReadAsync(disk, partition.StartOffset + offset, 4096, cancellationToken).ConfigureAwait(false);
            if (data.AsSpan().StartsWith(SwapFilesystem.LinuxRaidSignature) || data.AsSpan().StartsWith(SwapFilesystem.LinuxRaidBigEndianSignature))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the blocks of the partition that hold data that is in use.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="partition">The partition with the filesystem.</param>
    /// <param name="superblock">The superblock.</param>
    /// <param name="blockSize">The size of the blocks that the partition is backed up in.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A value for each block that tells if it is in use.</returns>
    private static async Task<bool[]> FindUsedBlocksAsync(IRawDisk disk, IPartition partition, ExtSuperblock superblock, int blockSize, CancellationToken cancellationToken)
    {
        var used = new bool[(partition.Size + blockSize - 1) / blockSize];

        // Marks a range of filesystem blocks
        void MarkUsed(long firstBlock, long count)
        {
            if (count <= 0)
                return;
            var end = Math.Min((firstBlock + count) * superblock.BlockSize, partition.Size);
            for (var i = firstBlock * superblock.BlockSize / blockSize; i * blockSize < end; i++)
                used[i] = true;
        }

        // The boot code and the superblock with the group descriptors
        MarkUsed(0, superblock.SuperblockBlock + 1 + superblock.LeadingDescriptorBlocks);

        // The filesystem tells nothing about the space after it, so it is always read
        if (partition.Size > superblock.TotalSize)
            for (var i = superblock.TotalSize / blockSize; i < used.Length; i++)
                used[i] = true;

        byte[] descriptors = [];
        for (var group = 0L; group < superblock.GroupCount; group++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var descriptorIndex = (int)(group % superblock.DescriptorsPerBlock);
            if (descriptorIndex == 0)
            {
                var descriptorBlock = superblock.GetDescriptorBlock(group / superblock.DescriptorsPerBlock);
                MarkUsed(descriptorBlock, 1);
                descriptors = await ReadBlockAsync(disk, partition, superblock, descriptorBlock, cancellationToken).ConfigureAwait(false);
            }

            var descriptor = new GroupDescriptor(descriptors.AsSpan(descriptorIndex * superblock.DescriptorSize, superblock.DescriptorSize));
            var start = superblock.GetGroupStart(group);
            var blocks = superblock.GetGroupBlocks(group);
            var clusters = (int)((blocks + superblock.BlocksPerCluster - 1) / superblock.BlocksPerCluster);

            byte[] bitmap;
            if (superblock.HasUninitializedGroups && (descriptor.Flags & GroupBlockUninitialized) != 0)
                bitmap = CreateInitialBitmap(superblock, descriptor, group, clusters);
            else if (descriptor.BlockBitmap > 0 && descriptor.BlockBitmap < superblock.BlockCount)
                bitmap = await ReadBlockAsync(disk, partition, superblock, descriptor.BlockBitmap, cancellationToken).ConfigureAwait(false);
            else
                bitmap = [];

            // The number of free clusters is stored apart from the bitmap. If they do not
            // agree, one of them is damaged, and data could be lost by trusting the bitmap.
            if (bitmap.Length == 0 || clusters - CountUsed(bitmap, clusters) != descriptor.FreeClusters)
            {
                Log.WriteVerboseMessage(LOGTAG, "ExtGroupNotTrusted", "The block bitmap of group {0} on partition {1} does not match its number of free blocks, so all of the group is read", group, partition.PartitionNumber);
                MarkUsed(start, blocks);
                continue;
            }

            for (var cluster = 0; cluster < clusters; cluster++)
            {
                // Skip free ranges and take full ranges in one step
                if (cluster % 8 == 0 && bitmap[cluster / 8] is 0 or 0xFF && cluster + 8 <= clusters)
                {
                    if (bitmap[cluster / 8] == 0xFF)
                        MarkUsed(start + (long)cluster * superblock.BlocksPerCluster, 8L * superblock.BlocksPerCluster);
                    cluster += 7;
                }
                else if (IsSet(bitmap, cluster))
                    MarkUsed(start + (long)cluster * superblock.BlocksPerCluster, superblock.BlocksPerCluster);
            }
        }

        return used;
    }

    /// <summary>
    /// Creates the block bitmap of a group where it was never written. Such a group has no data, only its own metadata.
    /// </summary>
    private static byte[] CreateInitialBitmap(ExtSuperblock superblock, GroupDescriptor descriptor, long group, int clusters)
    {
        var bitmap = new byte[(clusters + 7) / 8];
        var start = superblock.GetGroupStart(group);
        var end = start + superblock.GetGroupBlocks(group);

        void Set(long firstBlock, long count)
        {
            // With flex_bg, the metadata is usually in another group
            for (var block = Math.Max(firstBlock, start); block < Math.Min(firstBlock + count, end); block++)
            {
                var cluster = (int)((block - start) / superblock.BlocksPerCluster);
                bitmap[cluster / 8] |= (byte)(1 << (cluster % 8));
            }
        }

        Set(start, superblock.GetLeadingMetadataBlocks(group));
        Set(descriptor.BlockBitmap, 1);
        Set(descriptor.InodeBitmap, 1);
        Set(descriptor.InodeTable, superblock.InodeTableBlocks);
        return bitmap;
    }

    private static bool IsSet(byte[] bitmap, int index) => (bitmap[index / 8] & (1 << (index % 8))) != 0;

    private static int CountUsed(byte[] bitmap, int clusters)
    {
        var count = 0;
        for (var i = 0; i < clusters / 8; i++)
            count += byte.PopCount(bitmap[i]);
        for (var i = clusters / 8 * 8; i < clusters; i++)
            if (IsSet(bitmap, i))
                count++;
        return count;
    }

    private static Task<byte[]> ReadBlockAsync(IRawDisk disk, IPartition partition, ExtSuperblock superblock, long block, CancellationToken cancellationToken)
        => ReadAsync(disk, partition.StartOffset + block * superblock.BlockSize, superblock.BlockSize, cancellationToken);

    private static async Task<byte[]> ReadAsync(IRawDisk disk, long offset, int length, CancellationToken cancellationToken)
    {
        var data = new byte[length];
        using var stream = await disk.ReadBytesAsync(offset, length, cancellationToken).ConfigureAwait(false);
        await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return data;
    }

    /// <summary>
    /// The parts of a group descriptor that are needed to find the free space.
    /// </summary>
    internal readonly struct GroupDescriptor
    {
        public readonly long BlockBitmap;
        public readonly long InodeBitmap;
        public readonly long InodeTable;
        public readonly int FreeClusters;
        public readonly ushort Flags;

        public GroupDescriptor(ReadOnlySpan<byte> data)
        {
            BlockBitmap = BinaryPrimitives.ReadUInt32LittleEndian(data);
            InodeBitmap = BinaryPrimitives.ReadUInt32LittleEndian(data[0x04..]);
            InodeTable = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
            FreeClusters = BinaryPrimitives.ReadUInt16LittleEndian(data[0x0C..]);
            Flags = BinaryPrimitives.ReadUInt16LittleEndian(data[0x12..]);

            if (data.Length >= 64)
            {
                BlockBitmap |= (long)BinaryPrimitives.ReadUInt32LittleEndian(data[0x20..]) << 32;
                InodeBitmap |= (long)BinaryPrimitives.ReadUInt32LittleEndian(data[0x24..]) << 32;
                InodeTable |= (long)BinaryPrimitives.ReadUInt32LittleEndian(data[0x28..]) << 32;
                FreeClusters |= BinaryPrimitives.ReadUInt16LittleEndian(data[0x2C..]) << 16;
            }
        }
    }
}
