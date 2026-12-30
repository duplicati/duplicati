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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;

/// <summary>
/// Represents a partition that is an LVM physical volume. The space that belongs to no logical volume is
/// not read, nor is the free space of the ext2, ext3 and ext4 filesystems and the content of the swap areas
/// in the logical volumes. The type is reported as unknown, so the paths in the backup are the same as when
/// all of the partition is read.
/// </summary>
internal class LvmFilesystem : UsedBlocksFilesystem
{
    /// <summary>
    /// The log tag for this class.
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType<LvmFilesystem>();

    private LvmFilesystem(IPartition partition, int blockSize, bool[] used)
        : base(partition, blockSize, FileSystemType.Unknown, used)
    {
    }

    /// <summary>
    /// Creates the filesystem for a partition, if it is a physical volume with a supported layout.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="blockSize">The block size for reading (default is 1MB).</param>
    /// <returns>The filesystem, or null if all of the partition must be read.</returns>
    public static async Task<LvmFilesystem?> TryCreateAsync(IPartition partition, CancellationToken cancellationToken, int blockSize = 1024 * 1024)
    {
        if (partition.PartitionTable.RawDisk is not IRawDisk disk || partition.Size < SwapFilesystem.ProbeSize)
            return null;

        try
        {
            // The type of the partition is not used, as some installers use the general type for Linux
            var read = CreateReader(disk, partition.StartOffset);
            var start = await read(0, SwapFilesystem.ProbeSize, cancellationToken).ConfigureAwait(false);
            if (!LvmPhysicalVolume.HasLabel(start))
                return null;
            if (SwapFilesystem.HasOtherSignature(start)
                || await HasRaidMetadataAtEndAsync(read, partition.Size, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("it also has the signature of another system");

            var volume = await LvmPhysicalVolume.ReadAsync(read, partition.Size, cancellationToken).ConfigureAwait(false);
            var used = new bool[(partition.Size + blockSize - 1) / blockSize];
            var markUsed = CreateMarker(used, blockSize);

            // The metadata, and the space at the end that is too small for an extent or has more metadata
            markUsed(0, volume.DataStart);
            markUsed(volume.DataEnd, partition.Size);
            foreach (var logicalVolume in volume.Volumes)
                await MarkVolumeAsync(read, partition, logicalVolume, markUsed, cancellationToken).ConfigureAwait(false);

            return new LvmFilesystem(partition, blockSize, used);
        }
        catch (InvalidDataException ex)
        {
            Log.WriteInformationMessage(LOGTAG, "LvmFreeSpaceNotSkipped", "All of the LVM physical volume on partition {0} is read, because {1}", partition.PartitionNumber, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.WriteVerboseMessage(LOGTAG, "LvmReadFailed", ex, "Failed to read the LVM metadata of partition {0}", partition.PartitionNumber);
        }
        return null;
    }

    /// <summary>
    /// Checks for MD RAID superblocks at the end of a physical or logical volume.
    /// A RAID1 member can still have a recognizable LVM or filesystem header at the start.
    /// </summary>
    private static async Task<bool> HasRaidMetadataAtEndAsync(VolumeReader read, long size, CancellationToken cancellationToken)
    {
        // MD 0.90 uses the last full 64 KiB; MD 1.0 starts 8 KiB from the end, rounded down to 4 KiB.
        foreach (var offset in new[] { size / 65536 * 65536 - 65536, (size - 8192) / 4096 * 4096 })
        {
            if (offset < 0 || offset > size - 4096)
                continue;
            var data = await read(offset, 4096, cancellationToken).ConfigureAwait(false);
            // MD 0.90 is written in the byte order of the system that created the array.
            if (BinaryPrimitives.ReadUInt32LittleEndian(data) == 0xA92B4EFCu || BinaryPrimitives.ReadUInt32BigEndian(data) == 0xA92B4EFCu)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Marks the parts of a logical volume that must be read.
    /// </summary>
    private static async Task MarkVolumeAsync(VolumeReader read, IPartition partition, LvmLogicalVolume volume, UsedRangeMarker markUsed, CancellationToken cancellationToken)
    {
        void MarkVolumeRange(long start, long end)
        {
            foreach (var range in volume.Map(start, end))
                markUsed(range.Start, range.Start + range.Length);
        }

        async Task<byte[]> ReadVolumeAsync(long offset, int length, CancellationToken token)
        {
            var result = new byte[length];
            var position = 0;
            foreach (var range in volume.Map(offset, offset + length))
            {
                (await read(range.Start, (int)range.Length, token).ConfigureAwait(false)).CopyTo(result, position);
                position += (int)range.Length;
            }
            return position == length ? result : throw new EndOfStreamException();
        }

        if (volume.IsPlain && volume.Size >= SwapFilesystem.ProbeSize
            && !SwapFilesystem.HasOtherSignature(await ReadVolumeAsync(0, SwapFilesystem.ProbeSize, cancellationToken).ConfigureAwait(false))
            && !await HasRaidMetadataAtEndAsync(ReadVolumeAsync, volume.Size, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var superblock = await ExtFilesystem.ReadSuperblockAsync(ReadVolumeAsync, volume.Size, cancellationToken).ConfigureAwait(false);
                if (superblock != null)
                {
                    var reason = ExtFilesystem.GetUnusableReason(superblock, volume.Size);
                    if (reason == null)
                    {
                        await ExtFilesystem.FindUsedSpaceAsync(ReadVolumeAsync, volume.Size, superblock, partition.PartitionNumber, MarkVolumeRange, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    Log.WriteInformationMessage(LOGTAG, "LvmExtFreeSpaceNotSkipped", "The free space of the {0} filesystem in the logical volume {1} on partition {2} is also read, because {3}", superblock.Type, volume.Name, partition.PartitionNumber, reason);
                }
                else
                {
                    var swapSize = await SwapFilesystem.GetSwapSizeAsync(ReadVolumeAsync, volume.Size, cancellationToken).ConfigureAwait(false);
                    if (swapSize > 0)
                    {
                        SwapFilesystem.MarkUsed(swapSize, volume.Size, MarkVolumeRange);
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.WriteVerboseMessage(LOGTAG, "LvmVolumeFailed", ex, "Failed to find the free space of the logical volume {0} on partition {1}", volume.Name, partition.PartitionNumber);
            }
        }

        MarkVolumeRange(0, volume.Size);
    }
}
