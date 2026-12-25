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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Partition;

/// <summary>
/// A logical partition in the extended partition of an MBR disk.
/// </summary>
/// <param name="Number">The number of the partition; the first logical partition is 5, as in Linux.</param>
/// <param name="Offset">The byte offset of the partition in the extended partition.</param>
/// <param name="Size">The size of the partition in bytes.</param>
/// <param name="FilesystemType">The file system found in the boot sector, NTFS or FAT32, or Unknown.</param>
public sealed record LogicalPartition(int Number, long Offset, long Size, FileSystemType FilesystemType);

/// <summary>
/// Finds the logical partitions in a backed up extended partition, which is backed up as one block of raw data.
/// </summary>
public static class LogicalPartitionReader
{
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(LogicalPartitionReader));

    /// <summary>
    /// The number of the first logical partition; 1 to 4 are the entries of the MBR.
    /// </summary>
    public const int FirstNumber = 5;

    /// <summary>
    /// The number of boot records that are read at most, against a damaged chain.
    /// </summary>
    private const int MaximumBootRecords = 256;

    /// <summary>
    /// The sector size the addresses are counted in. The backup of a partition does not store it; an MBR disk
    /// with another sector size is rare, and its chain is not followed, as no boot record is found where it should be.
    /// </summary>
    private const int SectorSize = 512;

    private const int EntryOffset = 446;

    /// <summary>
    /// Returns true if an MBR partition type is an extended partition.
    /// </summary>
    /// <param name="typeByte">The partition type byte.</param>
    public static bool IsExtended(byte typeByte)
        => typeByte is MbrPartitionTypes.ExtendedChs or MbrPartitionTypes.ExtendedLba or MbrPartitionTypes.LinuxExtended;

    /// <summary>
    /// Follows the chain of extended boot records. Each describes one logical partition, relative to
    /// the record itself, and the next record, relative to the start of the extended partition.
    /// A damaged chain ends the list, so the partitions before the damage are still found.
    /// </summary>
    /// <param name="source">Reads blocks of the extended partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    /// <param name="size">The size of the extended partition in bytes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The logical partitions, in the order of the chain.</returns>
    public static async Task<IReadOnlyList<LogicalPartition>> ReadAsync(IImageBlockSource source, int blockSize, long size, CancellationToken cancellationToken)
    {
        var reader = new PartitionBlockReader(source, blockSize);
        try
        {
            var found = new List<(int Number, long Offset, long Size)>();
            var visited = new HashSet<long>();
            var record = 0L;
            while (visited.Add(record))
            {
                if (visited.Count > MaximumBootRecords)
                {
                    Damaged(record, "the chain is too long");
                    break;
                }

                var data = await reader.ReadAsync(record, SectorSize, cancellationToken).ConfigureAwait(false);
                if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(510)) != PartitionConstants.MbrBootSignature)
                {
                    Damaged(record, "it has no boot signature");
                    break;
                }

                var (type, start, length) = ReadEntry(data, 0);
                if (type != 0 && length > 0 && !IsExtended(type))
                {
                    var offset = record + start;
                    if (start == 0 || offset + length > size)
                        Damaged(record, "the partition it describes is not in the extended partition");
                    else
                        found.Add((FirstNumber + found.Count, offset, length));
                }

                var (nextType, next, nextLength) = ReadEntry(data, 1);
                if (!IsExtended(nextType) || nextLength == 0)
                    break;
                if (next + SectorSize > size)
                {
                    Damaged(record, "the next record is not in the extended partition");
                    break;
                }
                if (visited.Contains(next))
                    Damaged(record, "the chain is a loop");
                record = next;
            }

            // The boot sectors are fetched together, as every read of the backup is slow
            var addresses = new SortedSet<long>();
            foreach (var partition in found)
                reader.AddBlocks(addresses, partition.Offset, SectorSize);
            await reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var result = new List<LogicalPartition>();
            foreach (var partition in found)
                result.Add(new LogicalPartition(partition.Number, partition.Offset, partition.Size,
                    DetectFilesystem(await reader.ReadAsync(partition.Offset, SectorSize, cancellationToken).ConfigureAwait(false))));
            return result;
        }
        finally
        {
            reader.Release();
        }
    }

    private static void Damaged(long record, string reason)
        => Log.WriteWarningMessage(LOGTAG, "DamagedExtendedPartition", null, "The extended boot record at offset {0} of the extended partition is damaged: {1}", record, reason);

    /// <summary>
    /// Reads the type, and the start and length in bytes, of an entry of an extended boot record.
    /// </summary>
    private static (byte Type, long Start, long Length) ReadEntry(byte[] record, int index)
    {
        var entry = record.AsSpan(EntryOffset + index * PartitionConstants.MbrPartitionEntrySize, PartitionConstants.MbrPartitionEntrySize);
        return (entry[4],
            BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) * (long)SectorSize,
            BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]) * (long)SectorSize);
    }

    /// <summary>
    /// Finds the file system by its boot sector. The type byte is not used, as NTFS shares it with exFAT.
    /// </summary>
    private static FileSystemType DetectFilesystem(byte[] bootSector)
    {
        if (BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(510)) != PartitionConstants.MbrBootSignature)
            return FileSystemType.Unknown;
        if (bootSector.AsSpan(3, 8).SequenceEqual("NTFS    "u8))
            return FileSystemType.NTFS;
        if (bootSector.AsSpan(82, 8).SequenceEqual("FAT32   "u8))
            return FileSystemType.FAT32;
        return FileSystemType.Unknown;
    }
}
