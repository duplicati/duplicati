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

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Finds the metadata of a Linux software RAID (MD) on a partition or a logical volume.
/// </summary>
internal static class LinuxRaid
{
    /// <summary>
    /// The signature at the start of the metadata.
    /// </summary>
    internal static readonly byte[] Signature = [0xFC, 0x4E, 0x2B, 0xA9];

    /// <summary>
    /// The signature of metadata version 0.90 from a big-endian system. That version has the byte
    /// order of the system that wrote it, and the later ones are always little-endian.
    /// </summary>
    internal static readonly byte[] BigEndianSignature = [0xA9, 0x2B, 0x4E, 0xFC];

    /// <summary>
    /// The number of bytes that are read at each place the metadata can be.
    /// </summary>
    private const int ReadSize = 4096;

    /// <summary>
    /// The offset of metadata version 1.2 from the start of the partition.
    /// </summary>
    private const int Version12Offset = 4096;

    /// <summary>
    /// The log tag for this class.
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(LinuxRaid));

    /// <summary>
    /// The level of a mirror (RAID 1).
    /// </summary>
    private const uint MirrorLevel = 1;

    /// <summary>
    /// The flag of metadata version 1 that tells that the layout of the RAID is being changed.
    /// </summary>
    private const uint FeatureReshapeActive = 4;

    /// <summary>
    /// Checks for RAID metadata near the end, where versions 0.90 and 1.0 have it. The data of a RAID 1
    /// member of these versions starts where the partition starts, so an LVM label or a filesystem can
    /// be found there too.
    /// </summary>
    /// <param name="read">Reads the partition or volume.</param>
    /// <param name="size">The size of the partition or volume.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if there is RAID metadata.</returns>
    internal static async Task<bool> HasMetadataAtEndAsync(VolumeReader read, long size, CancellationToken cancellationToken)
        => await FindMetadataAtEndAsync(read, size, cancellationToken).ConfigureAwait(false) != null;

    /// <summary>
    /// Finds RAID metadata near the end, where versions 0.90 and 1.0 have it.
    /// </summary>
    /// <param name="read">Reads the partition or volume.</param>
    /// <param name="size">The size of the partition or volume.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The offset of the metadata, and if the member is a full copy of the data (RAID 1) that starts
    /// where the partition starts. Null if there is no RAID metadata.
    /// </returns>
    internal static async Task<(long Offset, bool IsMirror)?> FindMetadataAtEndAsync(VolumeReader read, long size, CancellationToken cancellationToken)
    {
        // Version 0.90 is in the last full 64 KiB, and version 1.0 is 8 to 12 KiB from the end
        foreach (var offset in new[] { size / 65536 * 65536 - 65536, (size - 8192) / 4096 * 4096 })
        {
            if (offset < 0 || offset > size - 4096)
                continue;
            var data = await read(offset, 4096, cancellationToken).ConfigureAwait(false);
            if (data.AsSpan().StartsWith(Signature))
                return (offset, IsMirror(data, false));
            if (data.AsSpan().StartsWith(BigEndianSignature))
                return (offset, IsMirror(data, true));
        }
        return null;
    }

    /// <summary>
    /// Checks if a partition is used for a RAID in a way that makes a filesystem header in its first
    /// sector describe something else than the data of the partition. Version 1.1 is not checked, as
    /// it is in the first sector and leaves no other header there.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk where the partition starts.</param>
    /// <param name="size">The size of the partition.</param>
    /// <param name="filesystemSize">The size of the filesystem, as given by the header in the first sector.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if all of the partition must be read, otherwise false.</returns>
    public static async Task<bool> ReplacesFilesystemAsync(IRawDisk disk, long offset, long size, long filesystemSize, CancellationToken cancellationToken)
    {
        try
        {
            // Version 1.2 has the data of the RAID after the metadata, so the first sector is never a part of it
            if (size >= Version12Offset + ReadSize && IsMetadata(await ReadAsync(disk, offset + Version12Offset, cancellationToken).ConfigureAwait(false), Version12Offset))
                return Report(offset);

            // Version 0.90 is in the last full 64 KiB, and version 1.0 is 8 to 12 KiB from the end
            foreach (var position in new[] { size / 65536 * 65536 - 65536, (size - 8192) / 4096 * 4096 })
            {
                if (position <= 0 || position > size - ReadSize)
                    continue;

                var data = await ReadAsync(disk, offset + position, cancellationToken).ConfigureAwait(false);
                if (!IsMetadata(data, position))
                    continue;

                // A mirror has the filesystem where the partition starts, such as an EFI system partition
                // that the firmware must be able to read. It is only that filesystem if it ends before the metadata.
                if (!(IsMirror(data, data.AsSpan().StartsWith(BigEndianSignature)) && filesystemSize <= position))
                    return Report(offset);
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the metadata it is not known if the header can be trusted, and reading too much is safe
            Log.WriteWarningMessage(LOGTAG, "RaidMetadataReadFailed", ex, "Failed to check the partition at offset {0} for Linux RAID metadata, so all of it is read", offset);
            return true;
        }
    }

    /// <summary>
    /// Logs why the filesystem header is not used, so a full read of a small filesystem can be understood.
    /// </summary>
    /// <param name="offset">The offset on the disk where the partition starts.</param>
    /// <returns>Always true, which is the result for a partition that must be read in full.</returns>
    private static bool Report(long offset)
    {
        Log.WriteInformationMessage(LOGTAG, "FilesystemOnRaidMember", "The filesystem header of the partition at offset {0} is not used, and all of the partition is read, because the partition is used for a Linux RAID that is not a mirror of the filesystem", offset);
        return true;
    }

    /// <summary>
    /// Reads the place where metadata can be.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The data.</returns>
    private static async Task<byte[]> ReadAsync(IRawDisk disk, long offset, CancellationToken cancellationToken)
    {
        var data = new byte[ReadSize];
        using var stream = await disk.ReadBytesAsync(offset, data.Length, cancellationToken).ConfigureAwait(false);
        await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return data;
    }

    /// <summary>
    /// Checks if the data is RAID metadata that Linux accepts at this place. The signature alone can
    /// also be the data of a file, or be left from a RAID that was at another place.
    /// </summary>
    /// <param name="data">The data at the place where metadata can be.</param>
    /// <param name="position">The offset of the data from the start of the partition.</param>
    /// <returns>True if the data is RAID metadata.</returns>
    private static bool IsMetadata(ReadOnlySpan<byte> data, long position)
    {
        var bigEndian = data.StartsWith(BigEndianSignature);
        if (!bigEndian && !data.StartsWith(Signature))
            return false;

        var major = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var minor = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        return major switch
        {
            // Version 0.90, where minor version 91 is a RAID that is being changed
            0 => minor is 90 or 91,

            // Version 1 is always little-endian, and records its own place in sectors of 512 bytes
            1 => !bigEndian && BinaryPrimitives.ReadUInt64LittleEndian(data[144..]) == (ulong)(position / 512),

            _ => false
        };
    }

    /// <summary>
    /// Checks if the metadata is of a RAID 1 whose data starts where the member starts. All other
    /// values, also those that are not known, give false, so the space is read.
    /// </summary>
    /// <param name="data">The metadata.</param>
    /// <param name="bigEndian">True if the signature has the byte order of a big-endian system.</param>
    private static bool IsMirror(ReadOnlySpan<byte> data, bool bigEndian)
    {
        static uint Read(ReadOnlySpan<byte> data, int position, bool bigEndian) => bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(data[position..])
            : BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);

        switch (Read(data, 4, bigEndian))
        {
            // Version 0.90, where a minor version above 90 is a RAID that is being changed
            case 0:
                return Read(data, 8, bigEndian) == 90 && Read(data, 28, bigEndian) == MirrorLevel;

            // Version 1 is always little-endian. The feature flags, the level and the offset of the data
            case 1 when !bigEndian:
                return (Read(data, 8, bigEndian) & FeatureReshapeActive) == 0
                    && Read(data, 72, bigEndian) == MirrorLevel
                    && BinaryPrimitives.ReadUInt64LittleEndian(data[128..]) == 0;

            default:
                return false;
        }
    }
}
