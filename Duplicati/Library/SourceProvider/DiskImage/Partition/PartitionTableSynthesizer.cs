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
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Partition;

/// <summary>
/// Synthesizes MBR and GPT partition tables from geometry metadata.
/// This class handles the creation of raw byte arrays representing partition tables
/// for disk image restoration operations.
/// </summary>
internal static class PartitionTableSynthesizer
{
    // Constants from PartitionConstants
    private const int MbrSize = PartitionConstants.MbrSize;
    private const int GptHeaderSize = PartitionConstants.GptHeaderSize;
    private const ushort MbrBootSignature = PartitionConstants.MbrBootSignature;
    private const byte ProtectiveMbrType = PartitionConstants.ProtectiveMbrType;
    private const long GptSignature = PartitionConstants.GptSignature;
    private const uint GptRevision = PartitionConstants.GptRevision;
    private const int PartitionEntrySize = PartitionConstants.GptPartitionEntrySize;

    /// <summary>
    /// The size of the MBR area before the partition entries: boot code,
    /// disk signature (offset 440) and two reserved bytes.
    /// </summary>
    internal const int MbrBootCodeSize = 446;

    /// <summary>
    /// The size of the master boot record.
    /// </summary>
    internal const int MbrSectorSize = 512;

    /// <summary>
    /// The end of the area before the first partition that is kept for an MBR disk. Partitions
    /// normally start here or earlier, and boot loaders use much less.
    /// </summary>
    internal const int MbrBootAreaEnd = 1024 * 1024;

    /// <summary>
    /// The end of the area before the first partition that is checked for data that is not kept.
    /// </summary>
    internal const int MbrBootAreaScanEnd = 64 * 1024 * 1024;

    /// <summary>
    /// The status byte of an MBR partition entry that marks the partition active (bootable).
    /// </summary>
    private const byte MbrActiveStatus = 0x80;

    /// <summary>
    /// Gets the start offsets of the primary partitions that a master boot record marks active.
    /// </summary>
    /// <param name="mbr">The master boot record.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    /// <returns>The start offsets in bytes.</returns>
    internal static IReadOnlySet<long> GetActiveMbrStartOffsets(ReadOnlySpan<byte> mbr, int sectorSize)
    {
        var offsets = new HashSet<long>();
        for (var i = 0; i < 4; i++)
        {
            var entry = mbr.Slice(MbrBootCodeSize + i * 16, 16);
            if (entry[0] == MbrActiveStatus && entry[4] != 0)
                offsets.Add((long)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) * sectorSize);
        }

        return offsets;
    }

    /// <summary>
    /// Gets the partition type bytes of the primary partitions in a master boot record.
    /// </summary>
    /// <param name="mbr">The master boot record.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    /// <returns>The type byte of each used entry, by start offset in bytes.</returns>
    internal static IReadOnlyDictionary<long, byte> GetMbrTypeBytes(ReadOnlySpan<byte> mbr, int sectorSize)
    {
        var typeBytes = new Dictionary<long, byte>();
        for (var i = 0; i < 4; i++)
        {
            var entry = mbr.Slice(MbrBootCodeSize + i * 16, 16);
            if (entry[4] != 0)
                typeBytes[(long)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) * sectorSize] = entry[4];
        }

        return typeBytes;
    }

    /// <summary>
    /// Records the area between the master boot record and the first partition of an MBR disk.
    /// </summary>
    /// <param name="table">The partition table geometry to record the area in.</param>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="partitionOffsets">The start offsets of the partitions in bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static async Task RecordMbrBootAreaAsync(PartitionTableGeometry table, IRawDisk disk, IEnumerable<long> partitionOffsets, CancellationToken cancellationToken)
    {
        // Only full sectors can be read from a physical disk
        var end = partitionOffsets.Append(disk.Size).Append(MbrBootAreaEnd).Min() / disk.SectorSize * disk.SectorSize;
        if (end <= MbrSectorSize)
        {
            table.BootAreaSize = 0;
            return;
        }

        var data = new byte[end];
        using (var stream = await disk.ReadBytesAsync(0, data.Length, cancellationToken).ConfigureAwait(false))
            await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);

        var used = data.AsSpan(MbrSectorSize).LastIndexOfAnyExcept((byte)0) + 1;
        table.BootArea = used == 0 ? null : data.AsSpan(MbrSectorSize, used).ToArray();
        table.BootAreaSize = data.Length - MbrSectorSize;
    }

    /// <summary>
    /// Checks if an MBR disk has data before the first partition that is after the area that
    /// <see cref="RecordMbrBootAreaAsync"/> keeps. Some boot loaders, such as those of ARM
    /// boards, are placed there. The first <see cref="MbrBootAreaScanEnd"/> bytes are checked.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="partitionOffsets">The start offsets of the partitions in bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if there is data that is not kept; a disk without partitions has none.</returns>
    internal static async Task<bool> HasDataAfterMbrBootAreaAsync(IRawDisk disk, IEnumerable<long> partitionOffsets, CancellationToken cancellationToken)
    {
        var offsets = partitionOffsets.ToList();
        if (offsets.Count == 0)
            return false;

        // Only full sectors can be read from a physical disk
        var end = offsets.Append(disk.Size).Append(MbrBootAreaScanEnd).Min() / disk.SectorSize * disk.SectorSize;
        var data = new byte[MbrBootAreaEnd];
        for (var offset = (long)MbrBootAreaEnd; offset < end; offset += data.Length)
        {
            var length = (int)Math.Min(data.Length, end - offset);
            using (var stream = await disk.ReadBytesAsync(offset, length, cancellationToken).ConfigureAwait(false))
                await stream.ReadExactlyAsync(data.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

            if (data.AsSpan(0, length).IndexOfAnyExcept((byte)0) >= 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the geometry to build the partition table of a target disk from.
    /// A GPT keeps its secondary header in the last sector of the disk, and the
    /// primary header points to it and limits the usable space to the sectors before it.
    /// On a target disk larger than the backed up disk these must follow the target size,
    /// or the secondary header ends up in the middle of the disk and the extra space is
    /// not usable. The partitions are not changed.
    /// </summary>
    /// <param name="metadata">The geometry from the backup.</param>
    /// <param name="targetDiskSize">The size of the target disk in bytes.</param>
    /// <returns>The geometry from the backup, or a copy with the size of the target disk.</returns>
    public static GeometryMetadata ForTargetDisk(GeometryMetadata metadata, long targetDiskSize)
    {
        if (metadata.PartitionTable?.Type != PartitionTableType.GPT || metadata.Disk == null || metadata.Disk.SectorSize <= 0)
            return metadata;

        var sectorSize = metadata.Disk.SectorSize;
        var targetSize = targetDiskSize / sectorSize * sectorSize;
        if (targetSize <= metadata.Disk.Size)
            return metadata;

        var copy = GeometryMetadata.FromJson(metadata.ToJson())
            ?? throw new InvalidOperationException("Failed to copy the geometry metadata.");
        copy.Disk!.Size = targetSize;
        copy.Disk.Sectors = targetSize / sectorSize;
        return copy;
    }

    /// <summary>
    /// Synthesizes a partition table (MBR or GPT) from geometry metadata into a byte array.
    /// Auto-detects whether to create MBR or GPT based on the metadata.
    /// </summary>
    /// <param name="metadata">The geometry metadata containing partition table information.</param>
    /// <returns>A byte array containing the synthesized partition table data, or null if no partition table is specified.</returns>
    public static byte[]? SynthesizePartitionTable(GeometryMetadata metadata)
    {
        if (metadata.PartitionTable == null)
            return null;

        return metadata.PartitionTable.Type switch
        {
            PartitionTableType.MBR => SynthesizeMBR(metadata),
            PartitionTableType.GPT => SynthesizeGPT(metadata),
            _ => null
        };
    }

    /// <summary>
    /// Synthesizes an MBR partition table from geometry metadata.
    /// </summary>
    /// <param name="metadata">The geometry metadata containing partition information.</param>
    /// <returns>A byte array with the MBR partition table, and the area after it if the backup has it.</returns>
    public static byte[] SynthesizeMBR(GeometryMetadata metadata)
    {
        var sectorSize = metadata.Disk?.SectorSize ?? MbrSize;
        var bootArea = GetMbrBootArea(metadata);

        // Only full sectors can be written to a physical disk
        var mbrData = new byte[Math.Max(1, (MbrSectorSize + bootArea.Length + sectorSize - 1) / sectorSize) * sectorSize];

        WriteBootCode(mbrData, metadata);
        bootArea.CopyTo(mbrData, MbrSectorSize);

        // Partition entries start at offset 446
        int partitionEntryOffset = 446;
        int partitionEntrySize = 16;

        if (metadata.Partitions != null)
        {
            // MBR supports up to 4 primary partitions
            var mbrPartitions = metadata.Partitions
                .Where(p => p.TableType == PartitionTableType.MBR)
                .OrderBy(p => p.Number)
                .Take(4)
                .ToList();

            for (int i = 0; i < mbrPartitions.Count && i < 4; i++)
            {
                var part = mbrPartitions[i];
                int offset = partitionEntryOffset + (i * partitionEntrySize);

                WriteMBRPartitionEntry(mbrData, offset, part, sectorSize);
            }
        }

        // Boot signature at offset 510-511 (0xAA55)
        mbrData[510] = 0x55;
        mbrData[511] = 0xAA;

        return mbrData;
    }

    /// <summary>
    /// Gets the recorded data between the master boot record and the first partition.
    /// </summary>
    /// <param name="metadata">The geometry metadata.</param>
    /// <returns>The data with the zeros at the end, or an empty array if the area was not recorded or does not fit before the first partition.</returns>
    internal static byte[] GetMbrBootArea(GeometryMetadata metadata)
    {
        if (metadata.PartitionTable is not { Type: PartitionTableType.MBR, BootAreaSize: > 0 and var size } table)
            return [];

        var end = (metadata.Partitions ?? []).Select(p => p.StartOffset).Append(MbrBootAreaEnd).Min();
        if (MbrSectorSize + (long)size > end || table.BootArea?.Length > size)
            return [];

        var bootArea = new byte[size];
        table.BootArea?.CopyTo(bootArea, 0);
        return bootArea;
    }

    /// <summary>
    /// Writes the boot code area (first 446 bytes) of an MBR or protective MBR: boot
    /// code and disk signature from the backup when recorded. Without them a BIOS
    /// system does not boot, and Windows boot configuration refers to an MBR disk by
    /// its signature. Older backups did not record them and get zeros, as before.
    /// </summary>
    /// <param name="mbrData">The zeroed buffer that starts with the MBR.</param>
    /// <param name="metadata">The geometry metadata.</param>
    private static void WriteBootCode(byte[] mbrData, GeometryMetadata metadata)
    {
        var bootCode = metadata.PartitionTable?.BootCode;
        if (bootCode != null && bootCode.Length == MbrBootCodeSize)
            bootCode.CopyTo(mbrData, 0);
    }

    /// <summary>
    /// Writes a single MBR partition entry to the specified offset.
    /// </summary>
    /// <param name="mbrData">The MBR data buffer.</param>
    /// <param name="offset">The offset in the buffer to write the entry.</param>
    /// <param name="part">The partition geometry.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    private static void WriteMBRPartitionEntry(byte[] mbrData, int offset, PartitionGeometry part, int sectorSize)
    {
        // Status byte (0x80 = bootable, 0x00 = not bootable). The MBR boot code of
        // a BIOS system starts the active partition. Older backups did not record
        // it and get no active partition, as before.
        mbrData[offset] = part.Bootable == true ? MbrActiveStatus : (byte)0x00;

        // CHS start (3 bytes) - use LBA translation or zeros
        // Modern systems use LBA, so we can set these to 0xFF for invalid CHS
        mbrData[offset + 1] = 0xFF;
        mbrData[offset + 2] = 0xFF;
        mbrData[offset + 3] = 0xFF;

        // Partition type byte. Use the recorded one: the filesystem type does not tell
        // hidden, recovery, Linux, swap or LVM partitions apart. Older backups did not
        // record it and get the derived type, as before.
        mbrData[offset + 4] = part.MbrTypeByte is byte typeByte and not 0
            ? typeByte
            : MbrPartitionTypes.ToTypeByte(part.FilesystemType, part.Type);

        // CHS end (3 bytes) - use LBA translation or zeros
        mbrData[offset + 5] = 0xFF;
        mbrData[offset + 6] = 0xFF;
        mbrData[offset + 7] = 0xFF;

        // Start LBA (4 bytes, little-endian)
        uint startLba = (uint)(part.StartOffset / sectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mbrData.AsSpan(offset + 8, 4), startLba);

        // Size in sectors (4 bytes, little-endian)
        uint sizeInSectors = (uint)(part.Size / sectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mbrData.AsSpan(offset + 12, 4), sizeInSectors);
    }

    /// <summary>
    /// Synthesizes a GPT partition table from geometry metadata.
    /// </summary>
    /// <param name="metadata">The geometry metadata containing partition information.</param>
    /// <returns>A byte array containing the synthesized GPT partition table.</returns>
    public static byte[] SynthesizeGPT(GeometryMetadata metadata)
    {
        var sectorSize = metadata.Disk?.SectorSize ?? MbrSize;
        var diskSize = metadata.Disk?.Size ?? 0;
        var diskSectors = diskSize / sectorSize;

        // Calculate sizes
        int numPartitionEntries = 128;  // Standard GPT supports 128 entries
        int partitionEntriesSize = numPartitionEntries * PartitionEntrySize;
        int partitionEntriesSectors = (partitionEntriesSize + sectorSize - 1) / sectorSize;

        // Total GPT data: Protective MBR (1 sector) + GPT Header (1 sector) + Partition Entries
        int totalGptSectors = 2 + partitionEntriesSectors;
        long totalSize = totalGptSectors * sectorSize;

        var gptData = new byte[totalSize];

        // Write protective MBR at LBA 0
        WriteProtectiveMBR(gptData, metadata, sectorSize, diskSectors);

        // Write GPT header at LBA 1 (sectorSize offset)
        WriteGPTHeader(gptData, metadata, sectorSize, partitionEntriesSectors, numPartitionEntries, diskSectors);

        // Write partition entries starting at LBA 2 (2 * sectorSize offset)
        WriteGPTPartitionEntries(gptData, metadata, sectorSize, partitionEntriesSectors);

        return gptData;
    }

    /// <summary>
    /// Writes the protective MBR for GPT.
    /// </summary>
    /// <param name="gptData">The GPT data buffer.</param>
    /// <param name="metadata">The geometry metadata.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    /// <param name="diskSectors">The total number of sectors on the disk.</param>
    private static void WriteProtectiveMBR(byte[] gptData, GeometryMetadata metadata, int sectorSize, long diskSectors)
    {
        WriteBootCode(gptData, metadata);

        // Partition entry 1 (at offset 446): Protective MBR entry
        // Status byte
        gptData[446] = 0x00;

        // CHS start
        gptData[447] = 0x00;
        gptData[448] = 0x02;
        gptData[449] = 0x00;

        // Partition type: 0xEE (GPT protective)
        gptData[450] = ProtectiveMbrType;

        // CHS end (max values for large disks)
        gptData[451] = 0xFF;
        gptData[452] = 0xFF;
        gptData[453] = 0xFF;

        // Start LBA = 1 (GPT header is at LBA 1)
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(454, 4), 1u);

        // Size in sectors (max 0xFFFFFFFF for protective MBR)
        uint sizeInSectors = diskSectors > uint.MaxValue ? uint.MaxValue : (uint)(diskSectors - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(458, 4), sizeInSectors);

        // Boot signature at offset 510-511
        gptData[510] = 0x55;
        gptData[511] = 0xAA;
    }

    /// <summary>
    /// Writes the GPT header.
    /// </summary>
    /// <param name="gptData">The GPT data buffer.</param>
    /// <param name="metadata">The geometry metadata.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    /// <param name="partitionEntriesSectors">The number of sectors for partition entries.</param>
    /// <param name="numPartitionEntries">The number of partition entries.</param>
    /// <param name="diskSectors">The total number of sectors on the disk.</param>
    private static void WriteGPTHeader(byte[] gptData, GeometryMetadata metadata, int sectorSize,
        int partitionEntriesSectors, int numPartitionEntries, long diskSectors)
    {
        int headerOffset = sectorSize;  // GPT header is at LBA 1

        // Signature: "EFI PART" in little-endian
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 0, 8), GptSignature);

        // Revision: 1.0 (0x00010000)
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 8, 4), GptRevision);

        // Header size: 92 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 12, 4), (uint)GptHeaderSize);

        // CRC32 of header (calculated later) - set to 0 for now
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 16, 4), 0u);

        // Reserved: must be 0
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 20, 4), 0u);

        // Current LBA: 1 (this header is at LBA 1)
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 24, 8), (long)1);

        // Backup LBA: last sector of disk
        long backupLba = diskSectors - 1;
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 32, 8), backupLba);

        // First usable LBA: after partition entries
        long firstUsableLba = 2 + partitionEntriesSectors;
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 40, 8), firstUsableLba);

        // Last usable LBA: before backup header
        long lastUsableLba = diskSectors - partitionEntriesSectors - 2;
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 48, 8), lastUsableLba);

        // Disk GUID from the backup when recorded: Windows boot configuration
        // refers to the system disk by it, so a new GUID makes the restored
        // system fail to boot (0xc000000e). Older backups did not record it.
        var diskGuid = metadata.PartitionTable?.DiskGuid ?? Guid.NewGuid();
        diskGuid.ToByteArray().CopyTo(gptData, headerOffset + 56);

        // Partition entry LBA: 2 (entries start at LBA 2)
        BinaryPrimitives.WriteInt64LittleEndian(gptData.AsSpan(headerOffset + 72, 8), (long)2);

        // Number of partition entries
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 80, 4), (uint)numPartitionEntries);

        // Size of partition entry: 128 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 84, 4), (uint)PartitionEntrySize);

        // CRC32 of partition entries (calculated later)
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 88, 4), 0u);

        // Calculate and write CRC32 of header
        uint headerCrc = System.IO.Hashing.Crc32.HashToUInt32(gptData.AsSpan(headerOffset, GptHeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 16, 4), headerCrc);
    }

    /// <summary>
    /// Writes GPT partition entries.
    /// </summary>
    /// <param name="gptData">The GPT data buffer.</param>
    /// <param name="metadata">The geometry metadata.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    /// <param name="partitionEntriesSectors">The number of sectors for partition entries.</param>
    private static void WriteGPTPartitionEntries(byte[] gptData, GeometryMetadata metadata, int sectorSize, int partitionEntriesSectors)
    {
        int entriesOffset = 2 * sectorSize;  // Entries start at LBA 2

        if (metadata.Partitions == null)
            return;

        var gptPartitions = metadata.Partitions
            .Where(p => p.TableType == PartitionTableType.GPT)
            .OrderBy(p => p.Number)
            .Take(128)  // GPT standard supports 128 entries
            .ToList();

        // Calculate partition entries CRC32
        var entriesData = new byte[partitionEntriesSectors * sectorSize];

        for (int i = 0; i < gptPartitions.Count; i++)
        {
            var part = gptPartitions[i];
            int entryOffset = i * PartitionEntrySize;
            WriteGPTPartitionEntry(entriesData, entryOffset, part, sectorSize);
        }

        // Copy entries to main buffer
        entriesData.CopyTo(gptData, entriesOffset);

        // Calculate and write CRC32 of partition entries to header
        uint entriesCrc = System.IO.Hashing.Crc32.HashToUInt32(entriesData.AsSpan(0, entriesData.Length));
        int headerOffset = sectorSize;
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 88, 4), entriesCrc);

        // Recalculate header CRC with updated partition entries CRC
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 16, 4), 0u); // Clear header CRC before calculation
        uint headerCrc = System.IO.Hashing.Crc32.HashToUInt32(gptData.AsSpan(headerOffset, GptHeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(gptData.AsSpan(headerOffset + 16, 4), headerCrc);
    }

    /// <summary>
    /// Writes a single GPT partition entry.
    /// </summary>
    /// <param name="entriesData">The partition entries buffer.</param>
    /// <param name="offset">The offset in the buffer to write the entry.</param>
    /// <param name="part">The partition geometry.</param>
    /// <param name="sectorSize">The sector size in bytes.</param>
    private static void WriteGPTPartitionEntry(byte[] entriesData, int offset, PartitionGeometry part, int sectorSize)
    {
        // Partition type GUID (16 bytes)
        var typeGuid = GptPartitionTypeGuids.ToGuid(part.GptTypeGuid, part.Type);
        typeGuid.ToByteArray().CopyTo(entriesData, offset + 0);

        // Unique partition GUID (16 bytes) - use VolumeGuid if available, otherwise generate
        var uniqueGuid = part.VolumeGuid ?? Guid.NewGuid();
        uniqueGuid.ToByteArray().CopyTo(entriesData, offset + 16);

        // Starting LBA (8 bytes)
        long startLba = part.StartOffset / sectorSize;
        BinaryPrimitives.WriteInt64LittleEndian(entriesData.AsSpan(offset + 32, 8), startLba);

        // Ending LBA (8 bytes)
        long sizeInSectors = part.Size / sectorSize;
        long endLba = startLba + sizeInSectors - 1;
        BinaryPrimitives.WriteInt64LittleEndian(entriesData.AsSpan(offset + 40, 8), endLba);

        // Attributes (8 bytes) - older backups did not record them and get 0, as before
        BinaryPrimitives.WriteInt64LittleEndian(entriesData.AsSpan(offset + 48, 8), part.GptAttributes ?? 0);

        // Partition name (72 bytes, UTF-16LE)
        string name = part.Name ?? "";
        var nameBytes = Encoding.Unicode.GetBytes(name);
        int nameLength = Math.Min(nameBytes.Length, 72);
        Array.Copy(nameBytes, 0, entriesData, offset + 56, nameLength);
        // Pad remainder with zeros (already zeroed)
    }

    /// <summary>
    /// Writes the secondary (backup) GPT header and partition entries to the end of the disk.
    /// </summary>
    /// <param name="targetDisk">The raw disk to write to.</param>
    /// <param name="geometryMetadata">The geometry metadata.</param>
    /// <param name="primaryGptData">The primary GPT data.</param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task WriteSecondaryGPTAsync(IRawDisk targetDisk, GeometryMetadata geometryMetadata, byte[] primaryGptData, CancellationToken cancel)
    {
        if (targetDisk == null || geometryMetadata?.Disk == null)
            return;

        var sectorSize = geometryMetadata.Disk.SectorSize;

        // Derived from the size, as backups made before the sector count was a
        // 64-bit value store a truncated count for disks over 1 TiB
        var diskSectors = geometryMetadata.Disk.Size / sectorSize;

        // Calculate sizes
        int numPartitionEntries = 128;
        int partitionEntriesSize = numPartitionEntries * PartitionEntrySize;
        int partitionEntriesSectors = (partitionEntriesSize + sectorSize - 1) / sectorSize;

        // Secondary GPT layout:
        // - Partition entries (before header)
        // - Secondary GPT header (last sector)

        // Read primary header to get disk GUID and other fields
        int primaryHeaderOffset = sectorSize;
        var diskGuid = new byte[16];
        Array.Copy(primaryGptData, primaryHeaderOffset + 56, diskGuid, 0, 16);

        // Read partition entries CRC from primary
        byte[] partitionEntriesCrcBytes = new byte[4];
        Array.Copy(primaryGptData, primaryHeaderOffset + 88, partitionEntriesCrcBytes, 0, 4);

        // Create secondary header
        var secondaryHeader = new byte[GptHeaderSize];

        // Signature: "EFI PART"
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(0, 8), GptSignature);

        // Revision: 1.0
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(8, 4), GptRevision);

        // Header size: 92 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(12, 4), (uint)GptHeaderSize);

        // CRC32 (calculated later)
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(16, 4), 0u);

        // Reserved
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(20, 4), 0u);

        // Current LBA: last sector (backup header location)
        long secondaryHeaderLba = diskSectors - 1;
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(24, 8), secondaryHeaderLba);

        // Backup LBA: 1 (primary header location)
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(32, 8), (long)1);

        // First usable LBA
        long firstUsableLba = 2 + partitionEntriesSectors;
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(40, 8), firstUsableLba);

        // Last usable LBA
        long lastUsableLba = diskSectors - partitionEntriesSectors - 2;
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(48, 8), lastUsableLba);

        // Disk GUID (same as primary)
        diskGuid.CopyTo(secondaryHeader, 56);

        // Partition entry LBA: right before the secondary header
        long secondaryEntriesLba = diskSectors - partitionEntriesSectors - 1;
        BinaryPrimitives.WriteInt64LittleEndian(secondaryHeader.AsSpan(72, 8), secondaryEntriesLba);

        // Number of partition entries
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(80, 4), (uint)numPartitionEntries);

        // Size of partition entry
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(84, 4), (uint)PartitionEntrySize);

        // Partition entries CRC32 (same as primary)
        partitionEntriesCrcBytes.CopyTo(secondaryHeader, 88);

        // Calculate and write CRC32 of secondary header
        uint headerCrc = System.IO.Hashing.Crc32.HashToUInt32(secondaryHeader.AsSpan(0, GptHeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(secondaryHeader.AsSpan(16, 4), headerCrc);

        // Write secondary partition entries (same as primary)
        long entriesStartOffset = 2 * sectorSize;
        int entriesByteSize = partitionEntriesSectors * sectorSize;
        var partitionEntries = new byte[entriesByteSize];
        Array.Copy(primaryGptData, entriesStartOffset, partitionEntries, 0, entriesByteSize);

        long secondaryEntriesOffset = secondaryEntriesLba * sectorSize;
        await targetDisk.WriteBytesAsync(secondaryEntriesOffset, partitionEntries, cancel).ConfigureAwait(false);

        // Write secondary header at the last sector
        long secondaryHeaderOffset = secondaryHeaderLba * sectorSize;
        await targetDisk.WriteBytesAsync(secondaryHeaderOffset, secondaryHeader, cancel).ConfigureAwait(false);
    }
}
