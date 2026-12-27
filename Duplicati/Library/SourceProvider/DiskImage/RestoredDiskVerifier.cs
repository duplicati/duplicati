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
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Localization.Short;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

#nullable enable

namespace Duplicati.Library.SourceProvider.DiskImage;

/// <summary>
/// Checks that a disk restored from a backup is a usable disk: that the partition table matches the
/// one recorded in <c>geometry.json</c>, with valid checksums, and that the file systems start where
/// they should. The checks read the restored disk directly and do not use the code that wrote it, so
/// a fault in the restore shows up as a problem. Booting the disk is out of reach, as it needs a
/// hypervisor, but the checks cover what made restored disks fail to boot before, such as a wrong
/// disk GUID.
/// </summary>
internal static class RestoredDiskVerifier
{
    /// <summary>The signature of a GPT header</summary>
    private static readonly byte[] GptSignature = Encoding.ASCII.GetBytes("EFI PART");
    /// <summary>The size of the GPT header fields covered by the header checksum, at least</summary>
    private const int GptMinHeaderSize = 92;
    /// <summary>The size of a GPT partition entry that is understood</summary>
    private const int GptMinEntrySize = 128;
    /// <summary>The offset of the partition entries in an MBR</summary>
    private const int MbrEntriesOffset = 446;
    /// <summary>The size of a boot sector that is read</summary>
    private const int BootSectorSize = 512;
    /// <summary>The signature of an NTFS file record</summary>
    private static readonly byte[] MftRecordSignature = Encoding.ASCII.GetBytes("FILE");
    /// <summary>The offset of the state byte in a FAT32 boot sector, which holds the dirty flag on Linux</summary>
    private const int Fat32StateOffset = 0x41;
    /// <summary>The name of the partition table in the problems</summary>
    private static string PartitionTableItem => LC.L("partition table");

    /// <summary>
    /// Tells whether an item of a disk image backup is restored for the quick check: the disk and
    /// partition descriptions, the partition table, and the first block of each file system, which
    /// holds its boot sector.
    /// </summary>
    /// <param name="relativePath">The path of the item below the disk folder</param>
    /// <returns><c>true</c> if the quick check needs the item</returns>
    public static bool IsNeededForPartialVerification(string relativePath)
    {
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            1 => parts[0] == GeometryMetadata.FileName || parts[0].StartsWith("partition_table_", StringComparison.Ordinal),
            2 => IsPartition(parts[0]) && parts[1] == PartitionInfoMetadata.FileName,
            3 => IsPartition(parts[0]) && parts[1].StartsWith("fs_", StringComparison.Ordinal) && parts[2] == 0L.ToString("X016"),
            _ => false
        };

        static bool IsPartition(string segment) => PartitionSegment.TryParse(segment, out _, out _);
    }

    /// <summary>
    /// Checks a restored disk against the geometry recorded in the backup.
    /// </summary>
    /// <param name="disk">The restored disk, opened for reading</param>
    /// <param name="geometry">The geometry recorded in the backup, as it was restored</param>
    /// <param name="partial"><c>true</c> if only the items for the quick check were restored</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The problems found, empty if the disk is usable</returns>
    public static async Task<IReadOnlyList<RestoreVerificationProblem>> VerifyAsync(IRawDisk disk, GeometryMetadata geometry, bool partial, CancellationToken cancel)
    {
        var problems = new List<RestoreVerificationProblem>();
        var recordedSize = geometry.Disk?.Size ?? 0;
        if (recordedSize > 0 && disk.Size < recordedSize)
            problems.Add(new(LC.L("disk"), LC.L("at least {0} bytes", recordedSize), LC.L("{0} bytes", disk.Size), DescribesSource: false));

        var sectorSize = geometry.Disk?.SectorSize is int s and > 0 ? s : geometry.PartitionTable?.SectorSize is int t and > 0 ? t : disk.SectorSize;
        var partitions = geometry.Partitions ?? [];

        switch (geometry.PartitionTable?.Type)
        {
            case PartitionTableType.GPT:
                await VerifyGptAsync(disk, geometry, partitions.Where(p => p.TableType == PartitionTableType.GPT).ToList(), sectorSize, problems, cancel).ConfigureAwait(false);
                break;
            case PartitionTableType.MBR:
                await VerifyMbrAsync(disk, geometry, partitions.Where(p => p.TableType == PartitionTableType.MBR).ToList(), sectorSize, problems, cancel).ConfigureAwait(false);
                break;
        }

        foreach (var partition in partitions.OrderBy(p => p.Number))
        {
            cancel.ThrowIfCancellationRequested();
            var item = PartitionSegment.Format(partition.TableType, partition.Number);
            switch (partition.FilesystemType)
            {
                case FileSystemType.NTFS:
                    await VerifyNtfsAsync(disk, partition, item, partial, problems, cancel).ConfigureAwait(false);
                    break;
                case FileSystemType.FAT32:
                    await VerifyFat32Async(disk, partition, item, partial ? GetPartialRestoredLength(geometry, partition) : long.MaxValue, problems, cancel).ConfigureAwait(false);
                    break;
            }
        }

        return problems;
    }

    /// <summary>
    /// Checks a GPT: the protective MBR, both headers with their checksums and positions, both entry
    /// arrays, the disk GUID, and an entry for each recorded partition.
    /// </summary>
    private static async Task VerifyGptAsync(IRawDisk disk, GeometryMetadata geometry, List<PartitionGeometry> partitions, int sectorSize, List<RestoreVerificationProblem> problems, CancellationToken cancel)
    {
        var mbr = await ReadAsync(disk, 0, sectorSize, cancel).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt16LittleEndian(mbr.AsSpan(510)) != 0xAA55 || mbr[MbrEntriesOffset + 4] != 0xEE)
            problems.Add(new(PartitionTableItem, LC.L("a protective MBR"), LC.L("no protective MBR"), DescribesSource: false));
        else
            VerifyBootCode(geometry, mbr, problems);

        var lastLba = disk.Size / sectorSize - 1;
        var primaryItem = LC.L("primary GPT header");
        var primary = await ReadGptHeaderAsync(disk, 1, sectorSize, primaryItem, problems, cancel).ConfigureAwait(false);
        if (primary == null)
            return;

        if (primary.BackupLba != lastLba)
            problems.Add(new(primaryItem, LC.L("the backup header at sector {0}", lastLba), LC.L("the backup header at sector {0}", primary.BackupLba), DescribesSource: false));

        var recordedGuid = geometry.PartitionTable?.DiskGuid;
        if (recordedGuid is Guid guid && guid != Guid.Empty && primary.DiskGuid != guid)
            problems.Add(new(PartitionTableItem, LC.L("disk GUID {0}", guid), LC.L("disk GUID {0}", primary.DiskGuid), DescribesSource: false));

        var backupItem = LC.L("backup GPT header");
        var backup = await ReadGptHeaderAsync(disk, lastLba, sectorSize, backupItem, problems, cancel).ConfigureAwait(false);
        if (backup != null)
        {
            if (backup.BackupLba != 1)
                problems.Add(new(backupItem, LC.L("a reference to the primary header at sector 1"), LC.L("a reference to sector {0}", backup.BackupLba), DescribesSource: false));
            if (backup.DiskGuid != primary.DiskGuid)
                problems.Add(new(backupItem, LC.L("disk GUID {0}", primary.DiskGuid), LC.L("disk GUID {0}", backup.DiskGuid), DescribesSource: false));
            if (backup.EntriesCrc != primary.EntriesCrc)
                problems.Add(new(backupItem, LC.L("the partition entries of the primary header"), LC.L("different partition entries"), DescribesSource: false));
        }

        var entries = primary.Entries;
        var used = new List<(Guid Type, Guid Unique, long First, long Last)>();
        for (var i = 0; i < primary.EntryCount; i++)
        {
            var entry = entries.AsSpan(i * primary.EntrySize, primary.EntrySize);
            var type = new Guid(entry.Slice(0, 16));
            if (type == Guid.Empty)
                continue;
            used.Add((type, new Guid(entry.Slice(16, 16)), BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(32, 8)), BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(40, 8))));
        }

        if (used.Count != partitions.Count)
            problems.Add(new(PartitionTableItem, LC.L("{0} partition(s)", partitions.Count), LC.L("{0} partition(s)", used.Count), DescribesSource: false));

        foreach (var partition in partitions)
        {
            var item = PartitionSegment.Format(partition.TableType, partition.Number);
            var first = partition.StartOffset / sectorSize;
            var last = first + partition.Size / sectorSize - 1;
            var match = used.FirstOrDefault(e => e.First == first);
            if (match.Type == Guid.Empty)
            {
                problems.Add(new(item, LC.L("a partition table entry starting at sector {0}", first), LC.L("no such entry"), DescribesSource: false));
                continue;
            }

            if (match.Last != last)
                problems.Add(new(item, LC.L("end at sector {0}", last), LC.L("end at sector {0}", match.Last), DescribesSource: false));

            var expectedType = GptPartitionTypeGuids.ToGuid(partition.GptTypeGuid, partition.Type);
            if (match.Type != expectedType)
                problems.Add(new(item, LC.L("type {0}", expectedType), LC.L("type {0}", match.Type), DescribesSource: false));

            if (partition.VolumeGuid is Guid unique && unique != Guid.Empty && match.Unique != unique)
                problems.Add(new(item, LC.L("partition GUID {0}", unique), LC.L("partition GUID {0}", match.Unique), DescribesSource: false));
        }
    }

    /// <summary>
    /// The fields of a valid GPT header, and its partition entries
    /// </summary>
    private sealed record GptHeader(long BackupLba, Guid DiskGuid, uint EntriesCrc, int EntryCount, int EntrySize, byte[] Entries);

    /// <summary>
    /// Reads a GPT header and its partition entries, and checks the signature, both checksums and the
    /// position recorded in the header.
    /// </summary>
    /// <returns>The header, or <c>null</c> if it is not valid, in which case a problem is added</returns>
    private static async Task<GptHeader?> ReadGptHeaderAsync(IRawDisk disk, long lba, int sectorSize, string item, List<RestoreVerificationProblem> problems, CancellationToken cancel)
    {
        var sector = await ReadAsync(disk, lba * sectorSize, sectorSize, cancel).ConfigureAwait(false);
        if (!sector.AsSpan(0, GptSignature.Length).SequenceEqual(GptSignature))
        {
            problems.Add(new(item, LC.L("a GPT header at sector {0}", lba), LC.L("no GPT header"), DescribesSource: false));
            return null;
        }

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(sector.AsSpan(12, 4));
        if (headerSize < GptMinHeaderSize || headerSize > sectorSize)
        {
            problems.Add(new(item, LC.L("a header size between {0} and {1}", GptMinHeaderSize, sectorSize), headerSize.ToString(CultureInfo.InvariantCulture), DescribesSource: false));
            return null;
        }

        var storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(16, 4));
        var header = sector.AsSpan(0, headerSize).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 0);
        var crc = System.IO.Hashing.Crc32.HashToUInt32(header);
        if (crc != storedCrc)
        {
            problems.Add(new(item, LC.L("header checksum {0}", crc.ToString("X8")), storedCrc.ToString("X8"), DescribesSource: false));
            return null;
        }

        var currentLba = BinaryPrimitives.ReadInt64LittleEndian(sector.AsSpan(24, 8));
        if (currentLba != lba)
            problems.Add(new(item, LC.L("its own position, sector {0}", lba), LC.L("sector {0}", currentLba), DescribesSource: false));

        var entryLba = BinaryPrimitives.ReadInt64LittleEndian(sector.AsSpan(72, 8));
        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(sector.AsSpan(80, 4));
        var entrySize = BinaryPrimitives.ReadInt32LittleEndian(sector.AsSpan(84, 4));
        var entriesCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(88, 4));
        var entriesLength = (long)entryCount * entrySize;
        if (entryCount <= 0 || entrySize < GptMinEntrySize || entriesLength > 16 * 1024 * 1024 || entryLba <= 0 || (entryLba + (entriesLength + sectorSize - 1) / sectorSize) * sectorSize > disk.Size)
        {
            problems.Add(new(item, LC.L("a valid partition entry array"), LC.L("{0} entries of {1} bytes at sector {2}", entryCount, entrySize, entryLba), DescribesSource: false));
            return null;
        }

        var entries = await ReadAsync(disk, entryLba * sectorSize, (int)entriesLength, cancel).ConfigureAwait(false);
        var actualEntriesCrc = System.IO.Hashing.Crc32.HashToUInt32(entries);
        if (actualEntriesCrc != entriesCrc)
        {
            problems.Add(new(item, LC.L("partition entries checksum {0}", entriesCrc.ToString("X8")), actualEntriesCrc.ToString("X8"), DescribesSource: false));
            return null;
        }

        return new GptHeader(BinaryPrimitives.ReadInt64LittleEndian(sector.AsSpan(32, 8)), new Guid(sector.AsSpan(56, 16)), entriesCrc, entryCount, entrySize, entries);
    }

    /// <summary>
    /// Checks an MBR: the signature, the recorded boot code and disk signature, and an entry for each
    /// recorded primary partition. Logical partitions are described in extended boot records, which
    /// are not checked.
    /// </summary>
    private static async Task VerifyMbrAsync(IRawDisk disk, GeometryMetadata geometry, List<PartitionGeometry> partitions, int sectorSize, List<RestoreVerificationProblem> problems, CancellationToken cancel)
    {
        var mbr = await ReadAsync(disk, 0, sectorSize, cancel).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt16LittleEndian(mbr.AsSpan(510)) != 0xAA55)
        {
            problems.Add(new(PartitionTableItem, LC.L("an MBR signature"), LC.L("none"), DescribesSource: false));
            return;
        }

        VerifyBootCode(geometry, mbr, problems);

        var bootAreaSize = PartitionTableSynthesizer.GetMbrBootArea(geometry).Length;
        if (bootAreaSize > 0)
        {
            var start = await ReadAsync(disk, 0, (PartitionTableSynthesizer.MbrSectorSize + bootAreaSize + sectorSize - 1) / sectorSize * sectorSize, cancel).ConfigureAwait(false);
            if (!start.AsSpan(PartitionTableSynthesizer.MbrSectorSize, bootAreaSize).SequenceEqual(PartitionTableSynthesizer.GetMbrBootArea(geometry)))
                problems.Add(new(PartitionTableItem, LC.L("the recorded data before the first partition"), LC.L("different data"), DescribesSource: false));
        }

        var used = new List<(byte Status, byte Type, long First, long Count)>();
        for (var i = 0; i < 4; i++)
        {
            var entry = mbr.AsSpan(MbrEntriesOffset + i * 16, 16);
            if (entry[4] == 0)
                continue;
            used.Add((entry[0], entry[4], BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4)), BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4))));
        }

        foreach (var partition in partitions.Where(p => p.Type != PartitionType.Logical))
        {
            var item = PartitionSegment.Format(partition.TableType, partition.Number);
            var first = partition.StartOffset / sectorSize;
            var match = used.FirstOrDefault(e => e.First == first);
            if (match.Type == 0)
            {
                problems.Add(new(item, LC.L("a partition table entry starting at sector {0}", first), LC.L("no such entry"), DescribesSource: false));
                continue;
            }

            var count = partition.Size / sectorSize;
            if (match.Count != count)
                problems.Add(new(item, LC.L("{0} sectors", count), LC.L("{0} sectors", match.Count), DescribesSource: false));
            if (partition.MbrTypeByte is byte type and not 0 && match.Type != type)
                problems.Add(new(item, LC.L("type 0x{0}", type.ToString("X2")), LC.L("type 0x{0}", match.Type.ToString("X2")), DescribesSource: false));
            if (partition.Bootable is bool bootable && (match.Status == 0x80) != bootable)
                problems.Add(new(item, bootable ? LC.L("active") : LC.L("not active"), bootable ? LC.L("not active") : LC.L("active"), DescribesSource: false));
        }
    }

    /// <summary>
    /// Checks that the boot code and the disk signature in the first sector are the recorded ones.
    /// Windows refers to an MBR disk by its signature, and a BIOS system needs the boot code.
    /// </summary>
    private static void VerifyBootCode(GeometryMetadata geometry, byte[] mbr, List<RestoreVerificationProblem> problems)
    {
        var bootCode = geometry.PartitionTable?.BootCode;
        if (bootCode == null || bootCode.Length != PartitionTableSynthesizer.MbrBootCodeSize)
            return;

        if (!mbr.AsSpan(0, 440).SequenceEqual(bootCode.AsSpan(0, 440)))
            problems.Add(new(PartitionTableItem, LC.L("the recorded boot code"), LC.L("different boot code"), DescribesSource: false));
        if (!mbr.AsSpan(440, 4).SequenceEqual(bootCode.AsSpan(440, 4)))
            problems.Add(new(PartitionTableItem, LC.L("disk signature {0}", BinaryPrimitives.ReadUInt32LittleEndian(bootCode.AsSpan(440)).ToString("X8")), BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(440)).ToString("X8"), DescribesSource: false));
    }

    /// <summary>
    /// Checks an NTFS file system: the boot sector, and for a full restore also the backup boot sector
    /// after the end of the volume and the first record of the <c>$MFT</c>.
    /// </summary>
    private static async Task VerifyNtfsAsync(IRawDisk disk, PartitionGeometry partition, string item, bool partial, List<RestoreVerificationProblem> problems, CancellationToken cancel)
    {
        var bootSector = await ReadAsync(disk, partition.StartOffset, BootSectorSize, cancel).ConfigureAwait(false);
        NtfsBootSector boot;
        try
        {
            boot = new NtfsBootSector(bootSector);
        }
        catch (ArgumentException ex)
        {
            problems.Add(new(item, LC.L("an NTFS boot sector"), ex.Message, DescribesSource: false));
            return;
        }

        if (boot.TotalSize > partition.Size)
        {
            problems.Add(new(item, LC.L("an NTFS volume of at most {0} bytes", partition.Size), LC.L("{0} bytes", boot.TotalSize), DescribesSource: false));
            return;
        }

        if (partial)
            return;

        // The backup boot sector is in the sector after the volume, which Windows checks
        if (boot.TotalSize + boot.BytesPerSector <= partition.Size)
        {
            var backup = await ReadAsync(disk, partition.StartOffset + boot.TotalSize, BootSectorSize, cancel).ConfigureAwait(false);
            if (!backup.AsSpan().SequenceEqual(bootSector))
                problems.Add(new(item, LC.L("a backup boot sector equal to the boot sector"), DescribeBackupSector(backup), DescribesSource: true));
        }

        if (boot.MftByteOffset + MftRecordSignature.Length > boot.TotalSize)
        {
            problems.Add(new(item, LC.L("the $MFT inside the volume"), LC.L("the $MFT at byte {0}", boot.MftByteOffset), DescribesSource: false));
            return;
        }

        var record = await ReadAsync(disk, partition.StartOffset + boot.MftByteOffset, MftRecordSignature.Length, cancel).ConfigureAwait(false);
        if (!record.AsSpan().SequenceEqual(MftRecordSignature))
            problems.Add(new(item, LC.L("an $MFT record at byte {0}", boot.MftByteOffset), LC.L("no $MFT record"), DescribesSource: false));
    }

    /// <summary>
    /// Gets the number of bytes at the start of a file system that the quick check restores: the
    /// first block of the file system. Without a recorded block size only the boot sector is
    /// known to be restored.
    /// </summary>
    private static long GetPartialRestoredLength(GeometryMetadata geometry, PartitionGeometry partition)
        => geometry.Filesystems?.FirstOrDefault(f => f.PartitionStartOffset == partition.StartOffset && f.BlockSize > 0)?.BlockSize ?? BootSectorSize;

    /// <summary>
    /// Checks a FAT32 file system: the boot sector, the FSInfo sector and the start of the first FAT,
    /// and for a full restore also the backup boot sector. The FSInfo sector and the FAT are only
    /// checked when they lie in the restored start of the file system, as a quick check restores
    /// only its first block, and a large reserved area places the FAT after it.
    /// </summary>
    /// <param name="disk">The restored disk</param>
    /// <param name="partition">The partition of the file system</param>
    /// <param name="item">The name of the partition in the problems</param>
    /// <param name="restoredLength">The number of restored bytes at the start of the file system, <see cref="long.MaxValue"/> for a full restore</param>
    /// <param name="problems">The list the problems are added to</param>
    /// <param name="cancel">The cancellation token</param>
    private static async Task VerifyFat32Async(IRawDisk disk, PartitionGeometry partition, string item, long restoredLength, List<RestoreVerificationProblem> problems, CancellationToken cancel)
    {
        var partial = restoredLength != long.MaxValue;
        var bootSector = await ReadAsync(disk, partition.StartOffset, BootSectorSize, cancel).ConfigureAwait(false);
        Fat32BootSector boot;
        try
        {
            boot = new Fat32BootSector(bootSector);
        }
        catch (ArgumentException ex)
        {
            problems.Add(new(item, LC.L("a FAT32 boot sector"), ex.Message, DescribesSource: false));
            return;
        }

        var volumeSize = (long)boot.TotalSectors32 * boot.BytesPerSector;
        if (volumeSize > partition.Size)
        {
            problems.Add(new(item, LC.L("a FAT32 volume of at most {0} bytes", partition.Size), LC.L("{0} bytes", volumeSize), DescribesSource: false));
            return;
        }

        // The FSInfo sector and the FATs are in the reserved area at the start of the file system
        var fsInfoOffset = (long)boot.FsInfoSector * boot.BytesPerSector;
        if (boot.FsInfoSector is > 0 and < 0xFFFF && fsInfoOffset + BootSectorSize <= restoredLength)
        {
            var fsInfo = await ReadAsync(disk, partition.StartOffset + fsInfoOffset, BootSectorSize, cancel).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(fsInfo.AsSpan(0, 4)) != 0x41615252 || BinaryPrimitives.ReadUInt32LittleEndian(fsInfo.AsSpan(484, 4)) != 0x61417272)
                problems.Add(new(item, LC.L("an FSInfo sector at sector {0}", boot.FsInfoSector), LC.L("no FSInfo sector"), DescribesSource: false));
        }

        if (boot.FatStartOffset + 8 <= restoredLength)
        {
            var fat = await ReadAsync(disk, partition.StartOffset + boot.FatStartOffset, 8, cancel).ConfigureAwait(false);
            var media = bootSector[0x15];
            if ((BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(0, 4)) & 0x0FFFFFFF) != (0x0FFFFF00u | media))
                problems.Add(new(item, LC.L("a FAT starting with media type 0x{0}", media.ToString("X2")), "0x" + BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(0, 4)).ToString("X8"), DescribesSource: false));
        }

        if (partial)
            return;

        var backupSector = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x32, 2));
        if (backupSector is > 0 and < 0xFFFF && backupSector < boot.ReservedSectorCount)
        {
            var backup = await ReadAsync(disk, partition.StartOffset + (long)backupSector * boot.BytesPerSector, BootSectorSize, cancel).ConfigureAwait(false);
            if (!Fat32BootSectorsMatch(bootSector, backup))
                problems.Add(new(item, LC.L("a backup boot sector at sector {0} equal to the boot sector", backupSector), DescribeBackupSector(backup), DescribesSource: true));
        }
    }

    /// <summary>
    /// Compares a FAT32 boot sector with its backup copy, ignoring the state byte. Linux sets the
    /// dirty flag in that byte of the boot sector while the volume is mounted read-write, and leaves
    /// the backup copy alone, so a backup of a mounted volume has copies that differ in that byte.
    /// </summary>
    /// <param name="bootSector">The boot sector</param>
    /// <param name="backup">The backup boot sector</param>
    /// <returns><c>true</c> if the copies are equal apart from the state byte</returns>
    internal static bool Fat32BootSectorsMatch(ReadOnlySpan<byte> bootSector, ReadOnlySpan<byte> backup)
        => bootSector.Length == backup.Length
            && bootSector.Slice(0, Fat32StateOffset).SequenceEqual(backup.Slice(0, Fat32StateOffset))
            && bootSector.Slice(Fat32StateOffset + 1).SequenceEqual(backup.Slice(Fat32StateOffset + 1));

    /// <summary>
    /// Describes a backup boot sector that differs from the boot sector
    /// </summary>
    private static string DescribeBackupSector(byte[] backup)
        => backup.All(b => b == 0) ? LC.L("an empty sector") : LC.L("a different sector");

    /// <summary>
    /// Reads bytes from the disk, treating the part past the end as zeros
    /// </summary>
    private static async Task<byte[]> ReadAsync(IRawDisk disk, long offset, int length, CancellationToken cancel)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length && offset + read < disk.Size)
        {
            var count = await disk.ReadBytesAsync(offset + read, buffer.AsMemory(read, (int)Math.Min(length - read, disk.Size - offset - read)), cancel).ConfigureAwait(false);
            if (count <= 0)
                break;
            read += count;
        }
        return buffer;
    }
}
