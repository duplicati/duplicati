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
using System.Globalization;
using System.IO;
using System.Text;
using Duplicati.Library.Interface;
using Microsoft.Win32.SafeHandles;
using static Duplicati.Library.SourceProvider.DiskImage.General.Alignment;

namespace Duplicati.Library.SourceProvider.DiskImage.Disk;

/// <summary>
/// The layout of a monolithic sparse VMDK file (a hosted sparse extent with
/// an embedded descriptor), as described in the VMware "Virtual Disk Format
/// 1.1" specification. The file is:
/// <list type="bullet">
/// <item>the sparse extent header (one sector),</item>
/// <item>the text descriptor (20 sectors),</item>
/// <item>the grain directory, one little-endian sector offset per grain table,</item>
/// <item>the grain tables, one sector offset per grain,</item>
/// <item>the allocated grains.</item>
/// </list>
/// New files use 64 KiB grains, the size VMware uses, and the grain tables
/// are placed right after a grain directory that has room for the largest
/// supported disk, so the directory never moves. Such files open in VMware
/// Workstation, VirtualBox and QEMU, and ESXi imports them with
/// <c>vmkfstools -i</c>. Existing uncompressed files can be written as well,
/// including files with a redundant grain directory; stream-optimized
/// (compressed) files and descriptor files of flat disks are not supported.
/// </summary>
internal sealed class VmdkImageLayout : DynamicImageLayout
{
    /// <summary>
    /// The size of the sectors the format addresses, in bytes.
    /// </summary>
    private const int VmdkSectorSize = 512;

    /// <summary>
    /// The size of the sparse extent header in bytes.
    /// </summary>
    private const int HeaderSize = 512;

    /// <summary>
    /// The grain size of new files, in sectors (64 KiB).
    /// </summary>
    private const long DefaultGrainSectors = 128;

    /// <summary>
    /// The number of entries in a grain table of a new file.
    /// </summary>
    private const int DefaultEntriesPerTable = 512;

    /// <summary>
    /// The sector where the descriptor of a new file starts.
    /// </summary>
    private const long DescriptorOffsetSectors = 1;

    /// <summary>
    /// The space reserved for the descriptor of a new file, in sectors.
    /// </summary>
    private const long DescriptorSectors = 20;

    /// <summary>
    /// The sector where the grain directory of a new file starts.
    /// </summary>
    private const long DirectoryOffsetSectors = DescriptorOffsetSectors + DescriptorSectors;

    /// <summary>
    /// The largest virtual disk a new file can describe (2040 GiB), which keeps
    /// all sector offsets of the file within 32 bits.
    /// </summary>
    private const long VmdkMaxSize = 2040L * 1024 * 1024 * 1024;

    /// <summary>
    /// The alignment of grains and grain tables in the file.
    /// </summary>
    private const int DataAlignment = 4096;

    private const uint HeaderVersion = 1;

    /// <summary>
    /// Header flag: the newline detection characters are valid.
    /// </summary>
    private const uint FlagValidNewlineDetection = 0x1;

    /// <summary>
    /// Header flag: the file has a redundant grain directory.
    /// </summary>
    private const uint FlagRedundantDirectory = 0x2;

    /// <summary>
    /// Header flag: grains are compressed.
    /// </summary>
    private const uint FlagCompressed = 0x10000;

    /// <summary>
    /// Header flag: the file has stream markers.
    /// </summary>
    private const uint FlagMarkers = 0x20000;

    /// <summary>
    /// The grain directory offset of stream-optimized files, whose directory is at the end.
    /// </summary>
    private const ulong DirectoryAtEnd = ulong.MaxValue;

    /// <summary>
    /// The magic number that starts the sparse extent header ("KDMV").
    /// </summary>
    public static ReadOnlySpan<byte> HeaderMagic => "KDMV"u8;

    /// <summary>
    /// The text that starts a descriptor file.
    /// </summary>
    public static ReadOnlySpan<byte> DescriptorFileSignature => "# Disk DescriptorFile"u8;

    private readonly long m_grainSize;
    private readonly int m_entriesPerTable;
    private readonly long m_directoryOffset;
    private readonly long m_redundantDirectoryOffset;
    private readonly string m_extentName;
    private readonly uint m_contentId = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
    private readonly long m_maxSize;

    /// <summary>
    /// The sector offset of each grain, zero for grains that are not allocated.
    /// Grain i is in grain table i / entries per table.
    /// </summary>
    private volatile uint[] m_grains;

    /// <summary>
    /// The sector offset of each grain table, zero for tables that are not placed.
    /// </summary>
    private uint[] m_tables;

    /// <summary>
    /// The sector offset of each redundant grain table, for files with a redundant directory.
    /// </summary>
    private uint[]? m_redundantTables;

    /// <summary>
    /// The number of grain tables placed in a new file; the tables of a new file
    /// are only written by <see cref="ImageLayout.Commit"/>.
    /// </summary>
    private int m_placedTables;

    /// <summary>
    /// The end of the metadata of a new file, in sectors, where the first grain goes.
    /// </summary>
    private long m_overhead;

    /// <summary>
    /// The file offset where the next grain or grain table goes, or -1 if the
    /// tables of a new file are not placed yet.
    /// </summary>
    private long m_nextFree;

    private VmdkImageLayout(bool isNew, long size, long grainSize, int entriesPerTable, long directoryOffset, long redundantDirectoryOffset,
        string extentName, long maxSize, uint[] grains, uint[] tables, uint[]? redundantTables, long nextFree)
        : base(isNew, size, VmdkSectorSize)
    {
        m_grainSize = grainSize;
        m_entriesPerTable = entriesPerTable;
        m_directoryOffset = directoryOffset;
        m_redundantDirectoryOffset = redundantDirectoryOffset;
        m_extentName = extentName;
        m_maxSize = maxSize;
        m_grains = grains;
        m_tables = tables;
        m_redundantTables = redundantTables;
        m_nextFree = nextFree;
    }

    /// <summary>
    /// The number of directory entries reserved in a new file, enough for the largest disk.
    /// </summary>
    private static long ReservedDirectoryEntries
        => (VmdkMaxSize + DefaultGrainSectors * VmdkSectorSize * DefaultEntriesPerTable - 1) / (DefaultGrainSectors * VmdkSectorSize * DefaultEntriesPerTable);

    /// <summary>
    /// Creates the layout for a new file.
    /// </summary>
    /// <param name="extentName">The file name the descriptor refers to, which is the name of the finished image.</param>
    /// <returns>The layout.</returns>
    public static VmdkImageLayout CreateNew(string extentName)
        => new(isNew: true, size: 0, DefaultGrainSectors * VmdkSectorSize, DefaultEntriesPerTable, DirectoryOffsetSectors * VmdkSectorSize,
            redundantDirectoryOffset: -1, extentName, VmdkMaxSize, [], [], null, nextFree: -1);

    /// <inheritdoc />
    public override ImageFormat Format => ImageFormat.Vmdk;

    /// <inheritdoc />
    public override long MaxSize => m_maxSize;

    /// <inheritdoc />
    protected override long BlockSize => m_grainSize;

    /// <summary>
    /// The number of bytes one grain table covers.
    /// </summary>
    private long TableCoverage => m_grainSize * m_entriesPerTable;

    /// <inheritdoc />
    public override bool SupportsSectorSize(int sectorSize) => sectorSize == VmdkSectorSize;

    /// <inheritdoc />
    public override void Resize(SafeFileHandle handle, long size, int sectorSize)
    {
        if (!IsNew)
            throw new InvalidOperationException("The size of an existing VMDK file cannot be changed.");

        lock (m_lock)
        {
            var tableCount = (int)((size + TableCoverage - 1) / TableCoverage);

            // When the tables are already placed, the tables for the larger disk go
            // to the end of the file now, so a file that cannot grow fails here,
            // while the layout still describes the smaller disk and can be committed
            var tables = m_tables;
            var nextFree = m_nextFree;
            if (nextFree >= 0 && tableCount > m_placedTables)
            {
                tables = new uint[tableCount];
                m_tables.CopyTo(tables, 0);
                for (var i = m_placedTables; i < tableCount; i++)
                {
                    tables[i] = ToSector(nextFree);
                    nextFree += m_entriesPerTable * 4L;
                }

                nextFree = AlignUp(nextFree, DataAlignment);
                ToSector(nextFree);
                SetFileLength(handle, nextFree);
            }
            else if (tableCount > tables.Length)
            {
                tables = new uint[tableCount];
                m_tables.CopyTo(tables, 0);
            }

            var grains = m_grains;
            if ((long)tableCount * m_entriesPerTable > grains.Length)
            {
                grains = new uint[tableCount * m_entriesPerTable];
                m_grains.CopyTo(grains, 0);
            }

            m_tables = tables;
            if (m_nextFree >= 0)
                m_placedTables = Math.Max(m_placedTables, tableCount);
            m_nextFree = nextFree;
            m_grains = grains;

            Size = size;
            SectorSize = sectorSize;
            MarkDirty();
        }
    }

    /// <summary>
    /// Places the grain tables of a new file right after the reserved grain
    /// directory, and the first grain after them, if that is not done yet.
    /// </summary>
    /// <param name="handle">The file handle.</param>
    private void PlaceTables(SafeFileHandle handle)
    {
        if (!IsNew || m_nextFree >= 0)
            return;

        var tableStart = AlignUp(m_directoryOffset + ReservedDirectoryEntries * 4, DataAlignment);
        var tables = m_tables;
        for (var i = 0; i < tables.Length; i++)
            tables[i] = ToSector(tableStart + i * m_entriesPerTable * 4L);

        // The metadata ends on a grain boundary, as in files VMware creates
        var overhead = AlignUp(tableStart + tables.Length * m_entriesPerTable * 4L, m_grainSize);
        SetFileLength(handle, overhead);

        m_overhead = overhead / VmdkSectorSize;
        m_placedTables = tables.Length;
        m_nextFree = overhead;
    }

    /// <inheritdoc />
    protected override void OnBeforeFirstWrite(SafeFileHandle handle)
        => PlaceTables(handle);

    /// <inheritdoc />
    protected override long GetBlockOffset(long block)
    {
        var grains = m_grains;
        // Entry 1 marks a grain that reads as zeros in newer files; no grain can be at sector 1
        if (block >= grains.Length || grains[block] <= 1)
            return -1;

        return (long)grains[block] * VmdkSectorSize;
    }

    /// <inheritdoc />
    protected override bool IsPreexistingBlock(long block) => false;

    /// <inheritdoc />
    protected override long AllocateBlock(SafeFileHandle handle, long block)
    {
        PlaceTables(handle);

        var table = (int)(block / m_entriesPerTable);
        if (!IsNew && m_tables[table] == 0)
            PlaceExistingTable(handle, table);

        var dataOffset = m_nextFree;
        var dataEnd = dataOffset + m_grainSize;

        // Grains past the disk are never written, so the end of the last grain bounds the file
        ToSector(dataEnd);
        SetFileLength(handle, dataEnd);
        m_nextFree = dataEnd;
        m_grains[block] = ToSector(dataOffset);

        // An existing file gets the grain table entry right away, so the grain is
        // found even if the restore stops before the layout is committed
        if (!IsNew)
        {
            var entry = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(entry, m_grains[block]);
            var index = block % m_entriesPerTable * 4;
            RandomAccess.Write(handle, entry, (long)m_tables[table] * VmdkSectorSize + index);
            if (m_redundantTables != null)
                RandomAccess.Write(handle, entry, (long)m_redundantTables[table] * VmdkSectorSize + index);
        }

        return dataOffset;
    }

    /// <summary>
    /// Places a missing grain table of an existing file at the end of the file,
    /// and records it in the grain directory (and the redundant directory).
    /// </summary>
    /// <param name="handle">The file handle.</param>
    /// <param name="table">The index of the grain table.</param>
    private void PlaceExistingTable(SafeFileHandle handle, int table)
    {
        var tableBytes = AlignUp(m_entriesPerTable * 4L, VmdkSectorSize);
        var offset = m_nextFree;
        var redundantOffset = m_redundantTables != null ? offset + AlignUp(tableBytes, DataAlignment) : -1;
        var end = AlignUp((m_redundantTables != null ? redundantOffset : offset) + tableBytes, DataAlignment);
        ToSector(end);

        // The new table is all zeros, which marks all its grains as not allocated
        SetFileLength(handle, end);

        var entry = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, ToSector(offset));
        RandomAccess.Write(handle, entry, m_directoryOffset + table * 4L);
        m_tables[table] = ToSector(offset);

        if (m_redundantTables != null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(entry, ToSector(redundantOffset));
            RandomAccess.Write(handle, entry, m_redundantDirectoryOffset + table * 4L);
            m_redundantTables[table] = ToSector(redundantOffset);
        }

        m_nextFree = end;
    }

    /// <summary>
    /// Converts a file offset to a sector offset, which the format stores in 32 bits.
    /// </summary>
    /// <param name="offset">The file offset in bytes.</param>
    /// <returns>The sector offset.</returns>
    /// <exception cref="IOException">Thrown if the offset cannot be stored.</exception>
    private static uint ToSector(long offset)
    {
        var sector = offset / VmdkSectorSize;
        if (sector > uint.MaxValue)
            throw new IOException("The VMDK file has grown beyond the size its grain tables can address.");
        return (uint)sector;
    }

    /// <inheritdoc />
    protected override void WriteMetadata(SafeFileHandle handle)
    {
        // An existing file has every change written as it is made
        if (!IsNew)
            return;

        PlaceTables(handle);

        var grains = m_grains;
        var tables = m_tables;
        var tableBytes = new byte[m_entriesPerTable * 4];
        for (var t = 0; t < tables.Length; t++)
        {
            for (var i = 0; i < m_entriesPerTable; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(tableBytes.AsSpan(i * 4), grains[t * m_entriesPerTable + i]);
            RandomAccess.Write(handle, tableBytes, (long)tables[t] * VmdkSectorSize);
        }

        var directory = new byte[AlignUp(tables.Length * 4L, VmdkSectorSize)];
        for (var t = 0; t < tables.Length; t++)
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(t * 4), tables[t]);
        RandomAccess.Write(handle, directory, m_directoryOffset);

        var descriptor = new byte[DescriptorSectors * VmdkSectorSize];
        var text = CreateDescriptor(Size, m_extentName, m_contentId);
        if (Encoding.UTF8.GetByteCount(text) > descriptor.Length)
            throw new IOException("The VMDK descriptor does not fit the space reserved for it.");
        Encoding.UTF8.GetBytes(text, descriptor);
        RandomAccess.Write(handle, descriptor, DescriptorOffsetSectors * VmdkSectorSize);

        RandomAccess.Write(handle, CreateHeader(Size / VmdkSectorSize, m_grainSize / VmdkSectorSize, m_entriesPerTable, m_directoryOffset / VmdkSectorSize, m_overhead), 0);
    }

    /// <summary>
    /// Creates the sparse extent header of a new file.
    /// </summary>
    /// <param name="capacity">The size of the disk in sectors.</param>
    /// <param name="grainSectors">The grain size in sectors.</param>
    /// <param name="entriesPerTable">The number of entries in a grain table.</param>
    /// <param name="directorySector">The sector of the grain directory.</param>
    /// <param name="overhead">The sectors used by the metadata at the start of the file.</param>
    /// <returns>The header.</returns>
    internal static byte[] CreateHeader(long capacity, long grainSectors, int entriesPerTable, long directorySector, long overhead)
    {
        var header = new byte[HeaderSize];
        var span = header.AsSpan();
        HeaderMagic.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], HeaderVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], FlagValidNewlineDetection);
        BinaryPrimitives.WriteUInt64LittleEndian(span[12..], (ulong)capacity);
        BinaryPrimitives.WriteUInt64LittleEndian(span[20..], (ulong)grainSectors);
        BinaryPrimitives.WriteUInt64LittleEndian(span[28..], DescriptorOffsetSectors);
        BinaryPrimitives.WriteUInt64LittleEndian(span[36..], DescriptorSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..], (uint)entriesPerTable);
        BinaryPrimitives.WriteUInt64LittleEndian(span[48..], 0); // No redundant grain directory
        BinaryPrimitives.WriteUInt64LittleEndian(span[56..], (ulong)directorySector);
        BinaryPrimitives.WriteUInt64LittleEndian(span[64..], (ulong)overhead);
        span[72] = 0; // Clean shutdown
        span[73] = (byte)'\n';
        span[74] = (byte)' ';
        span[75] = (byte)'\r';
        span[76] = (byte)'\n';
        BinaryPrimitives.WriteUInt16LittleEndian(span[77..], 0); // No compression
        return header;
    }

    /// <summary>
    /// Creates the descriptor of a new file.
    /// </summary>
    /// <param name="size">The size of the disk in bytes.</param>
    /// <param name="extentName">The file name of the image.</param>
    /// <param name="contentId">The content ID of the disk.</param>
    /// <returns>The descriptor text.</returns>
    internal static string CreateDescriptor(long size, string extentName, uint contentId)
    {
        var sectors = size / VmdkSectorSize;
        // The geometry SCSI disks report; the size itself is given by the extent
        var cylinders = Math.Clamp(sectors / (255 * 63), 1, 65535);
        var name = extentName.Replace("\"", "", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.Append("# Disk DescriptorFile\n");
        sb.Append("version=1\n");
        sb.Append(CultureInfo.InvariantCulture, $"CID={contentId:x8}\n");
        sb.Append("parentCID=ffffffff\n");
        sb.Append("createType=\"monolithicSparse\"\n\n");
        sb.Append("# Extent description\n");
        sb.Append(CultureInfo.InvariantCulture, $"RW {sectors} SPARSE \"{name}\"\n\n");
        sb.Append("# The Disk Data Base\n#DDB\n\n");
        sb.Append("ddb.virtualHWVersion = \"4\"\n");
        sb.Append(CultureInfo.InvariantCulture, $"ddb.geometry.cylinders = \"{cylinders}\"\n");
        sb.Append("ddb.geometry.heads = \"255\"\n");
        sb.Append("ddb.geometry.sectors = \"63\"\n");
        sb.Append("ddb.adapterType = \"lsilogic\"\n");
        return sb.ToString();
    }

    /// <summary>
    /// Opens the layout of an existing monolithic sparse VMDK file.
    /// </summary>
    /// <param name="handle">The file handle.</param>
    /// <param name="path">The file path, for messages.</param>
    /// <param name="length">The length of the file in bytes.</param>
    /// <returns>The layout.</returns>
    /// <exception cref="UserInformationException">Thrown if the file is not a supported VMDK file.</exception>
    public static VmdkImageLayout Open(SafeFileHandle handle, string path, long length)
    {
        var header = new byte[HeaderSize];
        ReadExactly(handle, header, 0);
        var span = header.AsSpan();

        UserInformationException Invalid(string reason)
            => new($"The VMDK file {path} cannot be used: {reason}", "DiskImageFileInvalidVmdk");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
        var capacity = BinaryPrimitives.ReadUInt64LittleEndian(span[12..]);
        var grainSectors = BinaryPrimitives.ReadUInt64LittleEndian(span[20..]);
        var entriesPerTable = BinaryPrimitives.ReadUInt32LittleEndian(span[44..]);
        var redundantDirectory = BinaryPrimitives.ReadUInt64LittleEndian(span[48..]);
        var directory = BinaryPrimitives.ReadUInt64LittleEndian(span[56..]);
        var compression = BinaryPrimitives.ReadUInt16LittleEndian(span[77..]);

        if (version is < 1 or > 3)
            throw Invalid($"version {version} is not supported.");
        if ((flags & (FlagCompressed | FlagMarkers)) != 0 || compression != 0 || directory == DirectoryAtEnd)
            throw Invalid("compressed (stream-optimized) files are not supported. Convert it to a monolithic sparse file first.");
        if (grainSectors < 8 || grainSectors > 2048 || (grainSectors & (grainSectors - 1)) != 0)
            throw Invalid($"the grain size of {grainSectors} sectors is not supported.");
        if (entriesPerTable is 0 or > 4096)
            throw Invalid($"{entriesPerTable} entries per grain table are not supported.");
        if (capacity == 0 || capacity > (ulong)(long.MaxValue / VmdkSectorSize))
            throw Invalid($"the disk size of {capacity} sectors is not valid.");

        // A delta disk (a snapshot) reads an empty grain from its parent, so blocks
        // that are skipped because they are zero would show the parent's data
        var descriptorOffset = BinaryPrimitives.ReadUInt64LittleEndian(span[28..]);
        var descriptorSectors = BinaryPrimitives.ReadUInt64LittleEndian(span[36..]);
        if (descriptorOffset != 0 && descriptorSectors is > 0 and <= 2048 && (long)(descriptorOffset + descriptorSectors) * VmdkSectorSize <= length)
        {
            var descriptor = new byte[(int)descriptorSectors * VmdkSectorSize];
            ReadExactly(handle, descriptor, (long)descriptorOffset * VmdkSectorSize);
            var text = System.Text.Encoding.ASCII.GetString(descriptor).TrimEnd('\0');
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("parentCID", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = trimmed[(trimmed.IndexOf('=') + 1)..].Trim().Trim('"');
                if (trimmed.Contains('=') && !value.Equals("ffffffff", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("it is a delta disk (a snapshot) of another disk. Restore into the base disk, or into a new .vmdk file.");
            }
        }

        var grainSize = (long)grainSectors * VmdkSectorSize;
        var coverage = grainSize * entriesPerTable;
        var size = (long)capacity * VmdkSectorSize;
        var tableCount = (size + coverage - 1) / coverage;
        if (tableCount * entriesPerTable > int.MaxValue / 4)
            throw Invalid("the disk is too large.");

        var hasRedundant = (flags & FlagRedundantDirectory) != 0 && redundantDirectory != 0;
        uint[] ReadDirectory(ulong sector)
        {
            var bytes = new byte[tableCount * 4];
            if ((long)sector * VmdkSectorSize + bytes.Length > length)
                throw Invalid("the grain directory is past the end of the file.");
            ReadExactly(handle, bytes, (long)sector * VmdkSectorSize);
            var entries = new uint[tableCount];
            for (var i = 0; i < entries.Length; i++)
                entries[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
            return entries;
        }

        var tables = ReadDirectory(directory);
        var redundantTables = hasRedundant ? ReadDirectory(redundantDirectory) : null;

        var grains = new uint[tableCount * entriesPerTable];
        var tableBuffer = new byte[entriesPerTable * 4];
        for (var t = 0; t < tables.Length; t++)
        {
            if (tables[t] == 0)
            {
                // A table that is placed in only one of the directories cannot be kept in step
                if (redundantTables != null && redundantTables[t] != 0)
                    throw Invalid("the grain directory and the redundant grain directory do not match.");
                continue;
            }

            if (redundantTables != null && redundantTables[t] == 0)
                throw Invalid("the grain directory and the redundant grain directory do not match.");
            if ((long)tables[t] * VmdkSectorSize + tableBuffer.Length > length)
                throw Invalid("a grain table is past the end of the file.");

            ReadExactly(handle, tableBuffer, (long)tables[t] * VmdkSectorSize);
            for (var i = 0; i < entriesPerTable; i++)
                grains[t * entriesPerTable + i] = BinaryPrimitives.ReadUInt32LittleEndian(tableBuffer.AsSpan(i * 4));
        }

        return new VmdkImageLayout(isNew: false, size, grainSize, (int)entriesPerTable, (long)directory * VmdkSectorSize,
            hasRedundant ? (long)redundantDirectory * VmdkSectorSize : -1, Path.GetFileName(path), size, grains, tables, redundantTables,
            nextFree: AlignUp(length, DataAlignment));
    }
}
