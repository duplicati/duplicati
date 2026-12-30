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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Represents a Linux swap partition. Only the header is needed to use the partition again after
/// a restore, so the swapped memory is not read. The type is reported as unknown, so the paths in
/// the backup are the same as when all of the partition is read.
/// </summary>
internal class SwapFilesystem : UsedBlocksFilesystem
{
    /// <summary>
    /// The log tag for this class.
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType<SwapFilesystem>();

    /// <summary>
    /// The page sizes that Linux can use. The signature is at the end of the first page.
    /// </summary>
    private static readonly int[] PageSizes = [4096, 8192, 16384, 32768, 65536];

    /// <summary>
    /// The signature of the metadata of a Linux RAID.
    /// </summary>
    internal static readonly byte[] LinuxRaidSignature = [0xFC, 0x4E, 0x2B, 0xA9];

    /// <summary>
    /// The signature of metadata version 0.90 from a big-endian system. That version has the byte
    /// order of the system that wrote it, and the later ones are always little-endian.
    /// </summary>
    internal static readonly byte[] LinuxRaidBigEndianSignature = [0xA9, 0x2B, 0x4E, 0xFC];

    /// <summary>
    /// The signatures of other systems that can be written without changing a swap header that was
    /// there before. A swapped page can also have them, and then the partition is read for nothing.
    /// </summary>
    private static readonly (int Position, byte[] Signature)[] OtherSignatures =
    [
        (0x0000, LinuxRaidSignature), // Linux RAID, metadata 1.1
        (0x1000, LinuxRaidSignature), // Linux RAID, metadata 1.2
        (0x1018, [0xC6, 0x85, 0x73, 0xF6]), // bcache and bcachefs
        (0x4000, [1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]), // ZFS
        (0x8000, "JFS1"u8.ToArray()),
        (0x10000, [0x01, 0x16, 0x19, 0x70]), // GFS2
        (0x10034, "ReIsEr"u8.ToArray()),
        (0x10040, "_BHRfS_M"u8.ToArray()) // Btrfs
    ];

    /// <summary>
    /// The size of the area before the header, which is left for boot code.
    /// </summary>
    private const int BootAreaSize = 1024;

    /// <summary>
    /// The space that is read to find the header and the data of other systems.
    /// </summary>
    internal const int ProbeSize = 65536 + 4096;

    private SwapFilesystem(IPartition partition, int blockSize, bool[] used)
        : base(partition, blockSize, FileSystemType.Unknown, used)
    {
    }

    /// <summary>
    /// Creates the filesystem for a partition, if it is a swap partition that does not need to be read.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="blockSize">The block size for reading (default is 1MB).</param>
    /// <returns>The filesystem, or null if all of the partition must be read.</returns>
    public static async Task<SwapFilesystem?> TryCreateAsync(IPartition partition, CancellationToken cancellationToken, int blockSize = 1024 * 1024)
    {
        // Other partitions can have the signature of a swap area that was there before
        if (partition.Type != PartitionType.LinuxSwap && (partition as BasePartition)?.MbrTypeByte != MbrPartitionTypes.LinuxSwap)
            return null;

        if (partition.PartitionTable.RawDisk is not IRawDisk disk)
            return null;

        long swapSize;
        try
        {
            swapSize = await GetSwapSizeAsync(disk, partition.StartOffset, partition.Size, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.WriteVerboseMessage(LOGTAG, "SwapHeaderFailed", ex, "Failed to read the swap header of partition {0}", partition.PartitionNumber);
            return null;
        }

        if (swapSize == 0)
        {
            Log.WriteInformationMessage(LOGTAG, "SwapNotSkipped", "All of the swap partition {0} is read, because it has no valid swap header or holds a hibernated system", partition.PartitionNumber);
            return null;
        }

        // The header fits in the first block. The space after the swap area is also
        // read, as the header tells nothing about it: some RAID formats use it.
        var used = new bool[(partition.Size + blockSize - 1) / blockSize];
        for (var i = 0L; i * blockSize < ProbeSize && i < used.Length; i++)
            used[i] = true;
        if (partition.Size > swapSize)
            for (var i = swapSize / blockSize; i < used.Length; i++)
                used[i] = true;

        Log.WriteVerboseMessage(LOGTAG, "SwapSkipped", "The content of the swap partition {0} is not read", partition.PartitionNumber);
        return new SwapFilesystem(partition, blockSize, used);
    }

    /// <summary>
    /// Finds the size of a swap area that holds nothing that is needed after a restart.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk where the swap area starts.</param>
    /// <param name="size">The space for the swap area.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The size in bytes from the header, or zero if the space must be read.</returns>
    internal static async Task<long> GetSwapSizeAsync(IRawDisk disk, long offset, long size, CancellationToken cancellationToken)
    {
        if (size < ProbeSize)
            return 0;

        var data = new byte[ProbeSize];
        using (var stream = await disk.ReadBytesAsync(offset, data.Length, cancellationToken).ConfigureAwait(false))
            await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);

        return GetSwapSize(data, size);
    }

    /// <summary>
    /// Checks if a partition has the signature of a system that can have been written over an older header.
    /// </summary>
    /// <param name="data">The first <see cref="ProbeSize"/> bytes of the partition.</param>
    /// <returns>True if there is such a signature.</returns>
    internal static bool HasOtherSignature(ReadOnlySpan<byte> data)
    {
        foreach (var (position, signature) in OtherSignatures)
            if (data[position..].StartsWith(signature))
                return true;
        return false;
    }

    /// <summary>
    /// Finds the size of a swap area from its first bytes.
    /// </summary>
    private static long GetSwapSize(ReadOnlySpan<byte> data, long size)
    {
        // This area is empty after mkswap, but LVM and LUKS store their header in it
        if (data[..BootAreaSize].ContainsAnyExcept((byte)0))
            return 0;

        if (HasOtherSignature(data))
            return 0;

        foreach (var pageSize in PageSizes)
        {
            // A hibernated system has another signature here, and its memory must be kept
            if (!data[(pageSize - 10)..].StartsWith("SWAPSPACE2"u8))
                continue;

            var version = BinaryPrimitives.ReadUInt32LittleEndian(data[BootAreaSize..]);
            var lastPage = BinaryPrimitives.ReadUInt32LittleEndian(data[(BootAreaSize + 4)..]);
            var swapSize = (lastPage + 1L) * pageSize;
            return version == 1 && lastPage > 0 && swapSize <= size ? swapSize : 0;
        }

        return 0;
    }
}
