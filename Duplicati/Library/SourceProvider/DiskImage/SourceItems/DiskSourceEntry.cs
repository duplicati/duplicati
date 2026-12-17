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

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.SourceItems;

/// <summary>
/// Represents a disk as a source entry for backup operations.
/// This is the root entry in the disk image hierarchy.
/// </summary>
internal class DiskSourceEntry(SourceProvider provider, IRawDisk disk, string subpath)
    : DiskImageEntryBase(CalculatePath(provider.MountedPath, disk.DevicePath))
{
    /// <summary>
    /// Helper to construct the slightly odd path needed.
    /// </summary>
    /// <param name="mountPoint">The mount point used</param>
    /// <param name="devicePath">The disk device path</param>
    /// <returns>The mounted full path</returns>
    private static string CalculatePath(string mountPoint, string devicePath)
    {
        // Example: X:\Test\ + \\.\PHYSICAL_DRIVE0 => X:\Test\\.\PHYSICAL_DRIVE0
        devicePath = Util.AppendDirSeparator(devicePath);
        if (string.IsNullOrWhiteSpace(mountPoint))
            return devicePath;

        if (SourceProvider.GetDevicePrefix().StartsWith(System.IO.Path.DirectorySeparatorChar) && mountPoint.EndsWith(System.IO.Path.DirectorySeparatorChar))
            mountPoint = mountPoint.Substring(0, mountPoint.Length - 1);

        return mountPoint + devicePath;

    }

    /// <inheritdoc />
    public override bool IsFolder => true;

    /// <inheritdoc />
    public override bool IsRootEntry => true;

    /// <inheritdoc />
    public override long Size => disk.Size;

    /// <inheritdoc />
    public override async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Create a consolidated geometry metadata object
        var geometryMetadata = new GeometryMetadata
        {
            Version = 1,
            Disk = new DiskGeometry
            {
                DevicePath = disk.DevicePath,
                Size = disk.Size,
                SectorSize = disk.SectorSize,
                Sectors = disk.Sectors,
                TableType = PartitionTableType.Unknown // Will be updated if partition table is found
            },
            Partitions = new List<PartitionGeometry>(),
            Filesystems = new List<FilesystemGeometry>()
        };

        var table = await PartitionTableFactory.CreateAsync(disk, cancellationToken);
        if (table != null)
        {
            // Update disk geometry with partition table type
            geometryMetadata.Disk!.TableType = table.TableType;

            // Add partition table geometry
            geometryMetadata.PartitionTable = new PartitionTableGeometry
            {
                Type = table.TableType,
                SectorSize = disk.SectorSize,
                Size = 0, // Will be updated below
                HasProtectiveMbr = table.TableType == PartitionTableType.GPT,
                HeaderSize = table.TableType == PartitionTableType.GPT ? 92 : 0,
                // Kept so a whole-disk restore writes it back instead of a new
                // one (see PartitionTableSynthesizer)
                DiskGuid = (table as GPT)?.DiskGuid,
                MbrSize = table.TableType == PartitionTableType.MBR ? 512 : 0
            };

            // Start offsets of the MBR partitions marked active (bootable)
            IReadOnlySet<long>? activeMbrStartOffsets = null;
            // Type bytes of the MBR primary partitions, by start offset
            IReadOnlyDictionary<long, byte>? mbrTypeBytes = null;

            // Get the actual partition table data size
            try
            {
                using var tableData = await table.GetPartitionTableDataAsync(cancellationToken);
                geometryMetadata.PartitionTable.Size = tableData.Length;

                // Keep the boot code, disk signature and active partition, so a
                // whole-disk restore writes them back (see PartitionTableSynthesizer).
                // The data of a GPT disk starts with the protective MBR.
                if (table.TableType is PartitionTableType.MBR or PartitionTableType.GPT && tableData.Length >= PartitionTableSynthesizer.MbrSectorSize)
                {
                    var mbr = new byte[PartitionTableSynthesizer.MbrSectorSize];
                    tableData.Position = 0;
                    await tableData.ReadExactlyAsync(mbr, cancellationToken).ConfigureAwait(false);
                    geometryMetadata.PartitionTable.BootCode = mbr[..PartitionTableSynthesizer.MbrBootCodeSize];
                    if (table.TableType == PartitionTableType.MBR)
                    {
                        activeMbrStartOffsets = PartitionTableSynthesizer.GetActiveMbrStartOffsets(mbr, disk.SectorSize);
                        mbrTypeBytes = PartitionTableSynthesizer.GetMbrTypeBytes(mbr, disk.SectorSize);
                    }
                }
            }
            catch
            {
                // Use estimated sizes if we can't get the actual data
                geometryMetadata.PartitionTable.Size = table.TableType switch
                {
                    PartitionTableType.MBR => 512,
                    PartitionTableType.GPT => 512 + 512 + (128 * 4),
                    _ => 0
                };
            }

            // First, enumerate partitions and collect their geometry
            var partitions = new List<IPartition>();
            await foreach (var partition in table.EnumeratePartitions(cancellationToken))
            {
                partitions.Add(partition);

                var gptPartition = table.TableType == PartitionTableType.GPT ? partition as BasePartition : null;

                // Add partition geometry to the consolidated metadata
                geometryMetadata.Partitions.Add(new PartitionGeometry
                {
                    Number = partition.PartitionNumber,
                    Type = partition.Type,
                    StartOffset = partition.StartOffset,
                    Size = partition.Size,
                    Name = partition.Name,
                    FilesystemType = partition.FilesystemType,
                    VolumeGuid = partition.VolumeGuid,
                    TableType = partition.PartitionTable.TableType,
                    Bootable = activeMbrStartOffsets?.Contains(partition.StartOffset),
                    MbrTypeByte = mbrTypeBytes != null && mbrTypeBytes.TryGetValue(partition.StartOffset, out var mbrTypeByte) ? mbrTypeByte : null,
                    GptTypeGuid = gptPartition?.TypeGuid,
                    GptAttributes = gptPartition?.Attributes
                });

                // Create partition source entry which will add filesystem geometry
                var partitionEntry = new PartitionSourceEntry(this.Path, partition, provider.TreatFilesystemAsUnknown, provider.SkipNtfsSystemFiles);

                // Pre-enumerate to collect filesystem geometry
                await foreach (var child in partitionEntry.Enumerate(cancellationToken))
                {
                    if (child is FilesystemSourceEntry fsEntry)
                    {
                        // Collect filesystem geometry
                        var fsGeometry = await fsEntry.GetFilesystemGeometry(cancellationToken);
                        if (fsGeometry != null)
                        {
                            geometryMetadata.Filesystems.Add(fsGeometry);
                        }
                    }
                }
            }

            // Now yield the consolidated geometry metadata file with all geometry collected
            yield return new GeometrySourceEntry(this.Path, geometryMetadata);

            // If the source pointed to a specific partition, only emit that one now.
            // The subpath has no leading or trailing separator (e.g. "part_GPT_1"),
            // while the partition entry paths end with a separator, so the paths
            // are normalized before comparing.
            var subpathmarker = string.IsNullOrWhiteSpace(subpath)
                ? string.Empty
                : System.IO.Path.DirectorySeparatorChar + subpath.Trim(System.IO.Path.DirectorySeparatorChar);

            // Then yield the actual partition and filesystem entries
            foreach (var partition in partitions)
            {
                var pse = new PartitionSourceEntry(this.Path, partition, provider.TreatFilesystemAsUnknown, provider.SkipNtfsSystemFiles);
                if (string.IsNullOrEmpty(subpathmarker) || IsPartitionPathMatch(pse.Path, subpathmarker))
                    yield return pse;
            }
        }
        else
        {
            // No partition table found, still yield the disk geometry
            yield return new GeometrySourceEntry(this.Path, geometryMetadata);
        }
    }

    /// <summary>
    /// Checks whether a partition entry path matches the requested subpath marker.
    /// </summary>
    /// <param name="partitionPath">The partition entry path, which ends with a directory separator.</param>
    /// <param name="subpathmarker">The subpath marker, prefixed with a directory separator and without a trailing one (e.g. "\part_GPT_1").</param>
    /// <returns>True if the subpath targets this partition or an entry inside it; false otherwise.</returns>
    private static bool IsPartitionPathMatch(string partitionPath, string subpathmarker)
    {
        var trimmedPath = partitionPath.TrimEnd(System.IO.Path.DirectorySeparatorChar);

        // The subpath targets this partition
        if (trimmedPath.EndsWith(subpathmarker, Library.Utility.Utility.ClientFilenameStringComparison))
            return true;

        // The subpath targets an entry inside this partition (e.g. a folder in its filesystem)
        var partitionFolder = trimmedPath.Substring(trimmedPath.LastIndexOf(System.IO.Path.DirectorySeparatorChar));
        return subpathmarker.StartsWith(partitionFolder + System.IO.Path.DirectorySeparatorChar, Library.Utility.Utility.ClientFilenameStringComparison);
    }

    /// <inheritdoc />
    public override async Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
    {
        var metadata = await base.GetMinorMetadata(cancellationToken);

        // Add disk-level metadata
        metadata["diskimage:Type"] = "disk";
        metadata["disk:DevicePath"] = disk.DevicePath;
        metadata["disk:Size"] = disk.Size.ToString();
        metadata["disk:SectorSize"] = disk.SectorSize.ToString();
        metadata["disk:Sectors"] = disk.Sectors.ToString();

        // Add partition table metadata if available
        var table = await PartitionTableFactory.CreateAsync(disk, cancellationToken);
        if (table != null)
        {
            metadata["disk:PartitionTableType"] = table.TableType.ToString();

            // Get the full partition table data for restore
            try
            {
                using var tableData = await table.GetPartitionTableDataAsync(cancellationToken);
                metadata["disk:PartitionTableDataSize"] = tableData.Length.ToString();

                // For GPT disks, also record specific info
                if (table.TableType == PartitionTableType.GPT)
                {
                    metadata["disk:HasProtectiveMbr"] = "true";
                }
            }
            catch
            {
                // Partition table data not available
            }
        }

        return metadata;
    }
}
