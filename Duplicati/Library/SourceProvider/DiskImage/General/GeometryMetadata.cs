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
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Duplicati.Library.SourceProvider.DiskImage.General;

/// <summary>
/// Represents the consolidated geometry metadata for a disk image.
/// This metadata is stored as a single file during backup and used during restore
/// to reconstruct the disk, partition table, partition, and filesystem structures.
/// </summary>
public class GeometryMetadata
{
    /// <summary>
    /// The file name used for the geometry metadata file at the disk level.
    /// </summary>
    public const string FileName = "geometry.json";

    /// <summary>
    /// The version of the metadata format.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Disk-level geometry information.
    /// </summary>
    public DiskGeometry? Disk { get; set; }

    /// <summary>
    /// Partition table-level geometry information.
    /// </summary>
    public PartitionTableGeometry? PartitionTable { get; set; }

    /// <summary>
    /// Array of partition geometries.
    /// </summary>
    public List<PartitionGeometry>? Partitions { get; set; }

    /// <summary>
    /// Array of filesystem geometries, keyed by partition number.
    /// </summary>
    public List<FilesystemGeometry>? Filesystems { get; set; }

    /// <summary>
    /// JSON serialization options.
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        WriteIndented = true
    };

    /// <summary>
    /// Serializes this metadata to a JSON string.
    /// </summary>
    public string ToJson()
    {
        return JsonSerializer.Serialize(this, _jsonOptions);
    }

    /// <summary>
    /// Deserializes a JSON string to a GeometryMetadata instance.
    /// </summary>
    public static GeometryMetadata? FromJson(string json)
    {
        return JsonSerializer.Deserialize<GeometryMetadata>(json, _jsonOptions);
    }
}

/// <summary>
/// Disk-level geometry information.
/// </summary>
public class DiskGeometry
{
    /// <summary>
    /// The device path of the source disk.
    /// </summary>
    public string? DevicePath { get; set; }

    /// <summary>
    /// The total size of the disk in bytes.
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// The sector size in bytes.
    /// </summary>
    public int SectorSize { get; set; }

    /// <summary>
    /// The number of sectors on the disk.
    /// </summary>
    public long Sectors { get; set; }

    /// <summary>
    /// The type of partition table on the disk.
    /// </summary>
    public PartitionTableType TableType { get; set; }
}

/// <summary>
/// Partition table-level geometry information.
/// </summary>
public class PartitionTableGeometry
{
    /// <summary>
    /// The type of partition table (MBR, GPT, etc.).
    /// </summary>
    public PartitionTableType Type { get; set; }

    /// <summary>
    /// The size of the partition table data in bytes.
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// The sector size of the disk.
    /// </summary>
    public int SectorSize { get; set; }

    /// <summary>
    /// For GPT: whether the disk has a protective MBR.
    /// </summary>
    public bool HasProtectiveMbr { get; set; }

    /// <summary>
    /// For GPT: the size of the GPT header in bytes.
    /// </summary>
    public int HeaderSize { get; set; }

    /// <summary>
    /// For GPT: the disk GUID from the GPT header. Windows boot configuration
    /// (BCD) refers to the system disk by this GUID, so it must be restored
    /// for the restored system to boot. Null for backups made before it was recorded.
    /// </summary>
    public Guid? DiskGuid { get; set; }

    /// <summary>
    /// For MBR: the size of the MBR in bytes (typically 512).
    /// </summary>
    public int MbrSize { get; set; }

    /// <summary>
    /// The first 446 bytes of the master boot record, that is the boot code, the
    /// disk signature (offset 440) and the reserved bytes. Without them a BIOS
    /// system cannot boot, and Windows boot configuration refers to an MBR disk
    /// by its signature. For GPT this is the protective MBR, where boot loaders
    /// such as GRUB put their first stage to boot a GPT disk on a BIOS system.
    /// Null for backups made before it was recorded.
    /// </summary>
    public byte[]? BootCode { get; set; }

    /// <summary>
    /// For MBR: the data after the master boot record (offset 512) and before the first
    /// partition, without the zeros at the end. Boot loaders such as GRUB put their second
    /// stage there, and the boot code cannot start the system without it. Null if there are
    /// only zeros, or if <see cref="BootAreaSize"/> is null.
    /// </summary>
    public byte[]? BootArea { get; set; }

    /// <summary>
    /// For MBR: the size in bytes of the area that <see cref="BootArea"/> was read from,
    /// including the zeros at the end, which are restored too. Null for GPT, if the area
    /// could not be read, and for backups made before it was recorded.
    /// </summary>
    public int? BootAreaSize { get; set; }
}

/// <summary>
/// Partition-level geometry information.
/// </summary>
public class PartitionGeometry
{
    /// <summary>
    /// The partition number (1-based).
    /// </summary>
    public int Number { get; set; }

    /// <summary>
    /// The partition type.
    /// </summary>
    public PartitionType Type { get; set; }

    /// <summary>
    /// The starting offset of the partition in bytes.
    /// </summary>
    public long StartOffset { get; set; }

    /// <summary>
    /// The size of the partition in bytes.
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// The partition name (if available).
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The filesystem type detected for this partition.
    /// </summary>
    public FileSystemType FilesystemType { get; set; }

    /// <summary>
    /// The volume GUID for GPT partitions.
    /// </summary>
    public Guid? VolumeGuid { get; set; }

    /// <summary>
    /// The partition table type this partition belongs to.
    /// </summary>
    public PartitionTableType TableType { get; set; }

    /// <summary>
    /// For MBR: whether the partition is marked active (bootable). The MBR boot
    /// code of a BIOS system starts the active partition. Null for GPT and for
    /// backups made before it was recorded.
    /// </summary>
    public bool? Bootable { get; set; }

    /// <summary>
    /// For MBR primary partitions: the partition type byte from the partition table,
    /// for example 0x27 for a hidden Windows recovery partition or 0x83 for Linux.
    /// It cannot be derived from the filesystem type. Null for GPT, for logical
    /// partitions and for backups made before it was recorded.
    /// </summary>
    public byte? MbrTypeByte { get; set; }

    /// <summary>
    /// For GPT: the partition type GUID from the partition table. <see cref="Type"/>
    /// only covers the well-known types, so other types, such as the Linux root and
    /// home partitions, cannot be derived from it. Null for MBR and for backups made
    /// before it was recorded.
    /// </summary>
    public Guid? GptTypeGuid { get; set; }

    /// <summary>
    /// For GPT: the attribute bits from the partition table, for example "required
    /// partition" and "no drive letter" on a Windows recovery partition. Null for
    /// MBR and for backups made before they were recorded.
    /// </summary>
    public long? GptAttributes { get; set; }
}

/// <summary>
/// Geometry information for a filesystem, used for reconstruction after restore.
/// </summary>
public class FilesystemGeometry
{
    /// <summary>
    /// The type of filesystem.
    /// </summary>
    public FileSystemType Type { get; set; }

    /// <summary>
    /// The partition number containing this filesystem.
    /// </summary>
    public int PartitionNumber { get; set; }

    /// <summary>
    /// The starting offset of the partition containing this filesystem.
    /// </summary>
    public long PartitionStartOffset { get; set; }

    /// <summary>
    /// Block size used for reading/writing.
    /// </summary>
    public int BlockSize { get; set; }

    /// <summary>
    /// Filesystem-specific metadata as JSON.
    /// </summary>
    public string? Metadata { get; set; }
}

/// <summary>
/// Consolidated info for a single partition, stored as partitioninfo.json inside
/// the partition folder. Unlike geometry.json (which sits at the disk level),
/// this file is included when a restore selection contains only the partition,
/// providing the partition size and filesystem block size without geometry metadata.
/// </summary>
public sealed record PartitionInfoMetadata
{
    /// <summary>
    /// The file name used for the partition info file within a partition folder.
    /// </summary>
    public const string FileName = "partitioninfo.json";

    /// <summary>
    /// The current version of the partition info format.
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// The version of the partition info format.
    /// </summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>
    /// Geometry information for the partition.
    /// </summary>
    public PartitionGeometry? Partition { get; init; }

    /// <summary>
    /// Geometry information for the filesystem on the partition, including the block size.
    /// </summary>
    public FilesystemGeometry? Filesystem { get; init; }

    /// <summary>
    /// JSON serializer options with string enum conversion.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Serializes this metadata to JSON.
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// Deserializes partition info from JSON.
    /// </summary>
    public static PartitionInfoMetadata? FromJson(string json) => JsonSerializer.Deserialize<PartitionInfoMetadata>(json, JsonOptions);
}
