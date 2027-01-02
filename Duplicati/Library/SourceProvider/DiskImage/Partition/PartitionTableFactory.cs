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
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Partition;

/// <summary>
/// Factory for creating partition table instances with auto-detection.
/// Parses the MBR first to determine if the disk uses GPT or MBR partition tables.
/// </summary>
internal static class PartitionTableFactory
{
    // MBR constants (from PartitionConstants)
    private const int MbrSize = PartitionConstants.MbrSize;
    private const ushort MbrBootSignature = PartitionConstants.MbrBootSignature;
    private const byte ProtectiveMbrType = PartitionConstants.ProtectiveMbrType;
    private const int PartitionEntriesOffset = 446;

    // GPT constants (from PartitionConstants)
    private const int HeaderSize = PartitionConstants.GptHeaderSize;
    private const long GptSignature = PartitionConstants.GptSignature;

    /// <summary>
    /// Creates a partition table instance by auto-detecting the partition table type.
    /// Reads the MBR first, which determines if we have a GPT or MBR partition table.
    /// </summary>
    /// <param name="disk">The raw disk to analyze.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The appropriate partition table instance (GPT or MBR), or null if detection fails.</returns>
    public static async Task<IPartitionTable?> CreateAsync(IRawDisk disk, CancellationToken cancellationToken)
    {
        if (disk == null)
            throw new ArgumentNullException(nameof(disk));

        // Read the first sector (LBA 0 - MBR)
        var mbrBytes = new byte[MbrSize];
        using var stream = await disk.ReadSectorsAsync(0, 1, cancellationToken).ConfigureAwait(false);
        await stream.ReadAtLeastAsync(mbrBytes, MbrSize, cancellationToken: cancellationToken).ConfigureAwait(false);

        // Detect partition table type from MBR
        var hasGptHeader = HasProtectiveEntry(mbrBytes) && await HasValidGptHeaderAsync(disk, cancellationToken).ConfigureAwait(false);
        var tableType = DetectPartitionTableType(mbrBytes, hasGptHeader, disk.Sectors);

        return tableType switch
        {
            PartitionTableType.GPT => await CreateGPTAsync(disk, cancellationToken).ConfigureAwait(false),
            PartitionTableType.MBR => await CreateMBRAsync(disk, mbrBytes, cancellationToken).ConfigureAwait(false),
            _ => new UnknownPartitionTable(disk)
        };
    }

    /// <summary>
    /// Creates a partition table instance from raw byte array with auto-detection.
    /// </summary>
    /// <param name="bytes">The raw disk bytes.</param>
    /// <param name="sectorSize">The sector size (typically 512 or 4096).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The appropriate partition table instance (GPT or MBR), or null if detection fails.</returns>
    public static async Task<IPartitionTable?> CreateAsync(byte[] bytes, int sectorSize, CancellationToken cancellationToken)
    {
        if (bytes == null)
            throw new ArgumentNullException(nameof(bytes));

        if (bytes.Length < MbrSize)
            throw new ArgumentException($"Byte array must be at least {MbrSize} bytes long.", nameof(bytes));

        if (sectorSize <= 0)
            throw new ArgumentException("Sector size must be positive.", nameof(sectorSize));

        // Read the first sector (LBA 0 - MBR)
        var mbrBytes = bytes[0..sectorSize];

        // Detect partition table type from MBR. The bytes may be only the start of the disk,
        // so the end of the partitions cannot be checked.
        var hasGptHeader = HasProtectiveEntry(mbrBytes) && HasValidGptHeader(bytes, sectorSize);
        var tableType = DetectPartitionTableType(mbrBytes, hasGptHeader, long.MaxValue);

        return tableType switch
        {
            PartitionTableType.GPT => await CreateGPTAsync(bytes, sectorSize, cancellationToken).ConfigureAwait(false),
            PartitionTableType.MBR => await CreateMBRAsync(mbrBytes, sectorSize, cancellationToken).ConfigureAwait(false),
            _ => new UnknownPartitionTable(null)
        };
    }

    /// <summary>
    /// Checks for a GPT protective MBR (type 0xEE). In a hybrid MBR, which also lists some of the
    /// GPT partitions, it can be in any of the partition entries.
    /// </summary>
    /// <param name="mbrBytes">The first sector of the disk</param>
    internal static bool HasProtectiveEntry(ReadOnlySpan<byte> mbrBytes)
    {
        for (var i = 0; i < PartitionConstants.MaxMbrPartitionEntries; i++)
            if (mbrBytes[PartitionEntriesOffset + i * PartitionConstants.MbrPartitionEntrySize + 4] == ProtectiveMbrType)
                return true;

        return false;
    }

    /// <summary>
    /// Checks for a hybrid MBR: a protective entry next to entries for some of the GPT partitions.
    /// Systems that do not read the GPT use these entries, and they are not kept by a backup.
    /// </summary>
    /// <param name="mbrBytes">The first sector of the disk</param>
    internal static bool IsHybridMbr(ReadOnlySpan<byte> mbrBytes)
    {
        if (!HasProtectiveEntry(mbrBytes))
            return false;

        for (var i = 0; i < PartitionConstants.MaxMbrPartitionEntries; i++)
            if (mbrBytes[PartitionEntriesOffset + i * PartitionConstants.MbrPartitionEntrySize + 4] is not (0 or ProtectiveMbrType))
                return true;

        return false;
    }

    /// <summary>
    /// Detects the partition table type by examining the MBR. A disk with an unknown type is
    /// backed up as a whole, while the data outside the partitions of a wrongly detected MBR is
    /// lost, so any doubt ends in <see cref="PartitionTableType.Unknown"/>.
    /// </summary>
    /// <param name="mbrBytes">The first sector of the disk</param>
    /// <param name="hasGptHeader">Whether the disk has a protective MBR and a valid GPT header</param>
    /// <param name="diskSectors">The number of sectors on the disk</param>
    private static PartitionTableType DetectPartitionTableType(byte[] mbrBytes, bool hasGptHeader, long diskSectors)
    {
        // Check for valid MBR boot signature
        ushort bootSignature = BinaryPrimitives.ReadUInt16LittleEndian(mbrBytes.AsSpan(510, 2));
        if (bootSignature != MbrBootSignature)
            return PartitionTableType.Unknown;

        if (hasGptHeader)
            return PartitionTableType.GPT;

        // Some boot tools copy the header of a filesystem into the MBR, so valid entries come first
        var entries = mbrBytes.AsSpan(PartitionEntriesOffset, PartitionConstants.MaxMbrPartitionEntries * PartitionConstants.MbrPartitionEntrySize);
        if (HasPlausibleEntries(entries, diskSectors))
            return PartitionTableType.MBR;

        // A disk that was initialized, but has no partitions yet
        if (entries.IndexOfAnyExcept((byte)0) < 0 && !IsFilesystemBootSector(mbrBytes))
            return PartitionTableType.MBR;

        return PartitionTableType.Unknown;
    }

    /// <summary>
    /// Checks if the partition entries of an MBR describe at least one partition, and nothing
    /// that cannot be on the disk. The boot code of a filesystem can be in the same place.
    /// </summary>
    /// <param name="entries">The four partition entries</param>
    /// <param name="diskSectors">The number of sectors on the disk</param>
    private static bool HasPlausibleEntries(ReadOnlySpan<byte> entries, long diskSectors)
    {
        var partitions = new List<(long Start, long End)>();
        for (; entries.Length > 0; entries = entries[PartitionConstants.MbrPartitionEntrySize..])
        {
            // The status is either inactive or active
            if (entries[0] is not (0x00 or 0x80))
                return false;

            // Type 0 marks an unused entry
            if (entries[4] == 0)
                continue;

            long start = BinaryPrimitives.ReadUInt32LittleEndian(entries[8..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(entries[12..]);
            if (start < 1 || size < 1 || start + size > diskSectors)
                return false;

            if (partitions.Any(p => start < p.End && p.Start < start + size))
                return false;

            partitions.Add((start, start + size));
        }

        return partitions.Count > 0;
    }

    /// <summary>
    /// Checks for the boot sector of a filesystem. If it is the first sector of the disk, the
    /// filesystem was written to the whole disk, without a partition table. It ends with the same
    /// signature as an MBR.
    /// </summary>
    /// <param name="sector">The sector to check</param>
    internal static bool IsFilesystemBootSector(ReadOnlySpan<byte> sector)
    {
        try
        {
            _ = new NtfsBootSector(sector);
            return true;
        }
        catch (ArgumentException)
        {
        }

        try
        {
            _ = new Fat32BootSector(sector);
            return true;
        }
        catch (ArgumentException)
        {
        }

        return IsFat16BootSector(sector) || IsExFatBootSector(sector);
    }

    /// <summary>
    /// Checks the header fields of a FAT12 or FAT16 boot sector. The name of the filesystem in it
    /// is informational only.
    /// </summary>
    private static bool IsFat16BootSector(ReadOnlySpan<byte> sector)
        => (sector[0] == 0xE9 || (sector[0] == 0xEB && sector[2] == 0x90))
            && BinaryPrimitives.ReadUInt16LittleEndian(sector[0x0B..]) is 512 or 1024 or 2048 or 4096 // Bytes per sector
            && BitOperations.IsPow2((uint)sector[0x0D]) // Sectors per cluster
            && BinaryPrimitives.ReadUInt16LittleEndian(sector[0x0E..]) > 0 // Reserved sectors
            && sector[0x10] is 1 or 2 // Number of FATs
            && BinaryPrimitives.ReadUInt16LittleEndian(sector[0x11..]) > 0 // Root entries, zero for FAT32
            && sector[0x15] is 0xF0 or >= 0xF8 // Media
            && BinaryPrimitives.ReadUInt16LittleEndian(sector[0x16..]) > 0 // Sectors per FAT, zero for FAT32
            && (BinaryPrimitives.ReadUInt16LittleEndian(sector[0x13..]) > 0 || BinaryPrimitives.ReadUInt32LittleEndian(sector[0x20..]) > 0); // Total sectors

    /// <summary>
    /// Checks the header fields of an exFAT boot sector
    /// </summary>
    private static bool IsExFatBootSector(ReadOnlySpan<byte> sector)
        => sector[0x03..].StartsWith("EXFAT   "u8)
            && sector[0x0B..0x40].IndexOfAnyExcept((byte)0) < 0 // Where FAT has its header
            && BinaryPrimitives.ReadUInt64LittleEndian(sector[0x48..]) > 0 // Total sectors
            && sector[0x6C] is >= 9 and <= 12 // Bytes per sector, as a power of 2
            && sector[0x6D] <= 25 - sector[0x6C] // Sectors per cluster, as a power of 2
            && sector[0x6E] is 1 or 2; // Number of FATs

    /// <summary>
    /// Checks if the disk has a valid GPT header at LBA 1.
    /// This is used to confirm GPT detection when protective MBR is present.
    /// </summary>
    private static async Task<bool> HasValidGptHeaderAsync(IRawDisk disk, CancellationToken cancellationToken)
    {
        try
        {
            var sectorSize = disk.SectorSize;
            var headerBytes = new byte[HeaderSize];

            // Read a sector at LBA 1 (GPT header)
            using var stream = await disk.ReadBytesAsync(sectorSize, sectorSize, cancellationToken).ConfigureAwait(false);
            await stream.ReadAtLeastAsync(headerBytes, HeaderSize, cancellationToken: cancellationToken).ConfigureAwait(false);

            var signature = BinaryPrimitives.ReadInt64LittleEndian(headerBytes.AsSpan(0, 8));
            return signature == GptSignature;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Checks if the byte array has a valid GPT header at sector 1.
    /// </summary>
    private static bool HasValidGptHeader(byte[] bytes, int sectorSize)
    {
        try
        {
            if (bytes.Length < sectorSize + HeaderSize)
                return false;

            var headerBytes = bytes[sectorSize..(sectorSize + HeaderSize)];
            var signature = BinaryPrimitives.ReadInt64LittleEndian(headerBytes.AsSpan(0, 8));
            return signature == GptSignature;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IPartitionTable> CreateGPTAsync(IRawDisk disk, CancellationToken cancellationToken)
    {
        var gpt = new GPT(disk);
        await gpt.ParseAsync(cancellationToken).ConfigureAwait(false);

        return gpt;
    }

    private static async Task<IPartitionTable> CreateGPTAsync(byte[] mbrBytes, int sectorSize, CancellationToken cancellationToken)
    {
        var gpt = new GPT(null);
        await gpt.ParseAsync(mbrBytes, sectorSize, cancellationToken).ConfigureAwait(false);
        return gpt;
    }

    private static async Task<IPartitionTable> CreateMBRAsync(IRawDisk disk, byte[] mbrBytes, CancellationToken cancellationToken)
    {
        var mbr = new MBR(disk);
        // Use the already read bytes to avoid race conditions and redundant reads
        if (!await mbr.ParseAsync(mbrBytes, disk.SectorSize, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to parse MBR from validated bytes.");
        }
        return mbr;
    }

    private static async Task<IPartitionTable> CreateMBRAsync(byte[] mbrBytes, int sectorSize, CancellationToken cancellationToken)
    {
        var mbr = new MBR(null);
        await mbr.ParseAsync(mbrBytes, sectorSize, cancellationToken).ConfigureAwait(false);
        return mbr;
    }
}
