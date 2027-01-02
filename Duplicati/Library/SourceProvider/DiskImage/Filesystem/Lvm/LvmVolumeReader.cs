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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;

/// <summary>
/// A logical volume in a backed up LVM physical volume.
/// </summary>
/// <param name="Group">The name of the volume group.</param>
/// <param name="Name">The name of the logical volume.</param>
/// <param name="Ranges">The ranges of the partition that hold the volume, in the order of its content.</param>
/// <param name="FilesystemType">The file system of the volume, ext2, ext3 or ext4, or Unknown.</param>
public sealed record LvmVolume(string Group, string Name, IReadOnlyList<PartitionRange> Ranges, FileSystemType FilesystemType);

/// <summary>
/// Finds the logical volumes in a backed up LVM physical volume, which is backed up as raw data.
/// The layouts are the same as those where <see cref="LvmFilesystem"/> can skip the unused space.
/// </summary>
public static class LvmVolumeReader
{
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(LvmVolumeReader));

    /// <summary>
    /// Checks if a partition is an LVM physical volume. This only needs its first block.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if it has a valid label.</returns>
    public static async Task<bool> HasLabelAsync(IImageBlockSource source, int blockSize, CancellationToken cancellationToken)
    {
        var reader = new PartitionBlockReader(source, blockSize);
        try
        {
            return LvmPhysicalVolume.HasLabel(await reader.ReadAsync(0, LvmPhysicalVolume.LabelAreaSize, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            reader.Release();
        }
    }

    /// <summary>
    /// Finds the logical volumes. There are none if the partition is not a physical volume with a supported layout.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    /// <param name="size">The size of the partition in bytes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The volumes, in the order of the metadata.</returns>
    public static async Task<IReadOnlyList<LvmVolume>> ReadAsync(IImageBlockSource source, int blockSize, long size, CancellationToken cancellationToken)
    {
        if (size < SwapFilesystem.ProbeSize)
            return [];

        var reader = new PartitionBlockReader(source, blockSize);
        try
        {
            var start = await reader.ReadAsync(0, SwapFilesystem.ProbeSize, cancellationToken).ConfigureAwait(false);
            if (!LvmPhysicalVolume.HasLabel(start))
                return [];
            if (SwapFilesystem.HasOtherSignature(start))
                throw new InvalidDataException("it also has the signature of another system");

            var layout = await LvmPhysicalVolume.ReadAsync(reader.ReadAsync, size, cancellationToken).ConfigureAwait(false);

            // The starts of the volumes are fetched together, as every read of the backup is slow
            var volumes = layout.Volumes.Where(x => x.IsPlain && x.Size >= SwapFilesystem.ProbeSize).ToArray();
            var addresses = new SortedSet<long>();
            foreach (var range in volumes.SelectMany(x => x.Map(0, SwapFilesystem.ProbeSize)))
                reader.AddBlocks(addresses, range.Start, range.Length);
            await reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var result = new List<LvmVolume>();
            foreach (var volume in volumes)
            {
                var data = new List<byte>(SwapFilesystem.ProbeSize);
                foreach (var range in volume.Map(0, SwapFilesystem.ProbeSize))
                    data.AddRange(await reader.ReadAsync(range.Start, (int)range.Length, cancellationToken).ConfigureAwait(false));
                result.Add(new LvmVolume(layout.VolumeGroup, volume.Name, volume.Ranges.Select(x => new PartitionRange(x.Start, x.Length)).ToArray(), DetectFilesystem([.. data])));
            }
            return result;
        }
        catch (InvalidDataException ex)
        {
            Log.WriteInformationMessage(LOGTAG, "LvmVolumesNotListed", "The logical volumes of an LVM physical volume cannot be browsed, because {0}", ex.Message);
            return [];
        }
        finally
        {
            reader.Release();
        }
    }

    /// <summary>
    /// Finds the file system from the first bytes of a volume. An old superblock can be left
    /// in a volume that is used for something else now.
    /// </summary>
    private static FileSystemType DetectFilesystem(byte[] data)
        => SwapFilesystem.HasOtherSignature(data)
            ? FileSystemType.Unknown
            : ExtSuperblock.TryParse(data.AsSpan(ExtSuperblock.Offset, ExtSuperblock.Size))?.Type ?? FileSystemType.Unknown;
}
