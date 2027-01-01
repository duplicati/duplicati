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
    /// Checks if a partition has the metadata of a RAID that leaves the first sector of the partition as it was.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk where the partition starts.</param>
    /// <param name="size">The size of the partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the partition is a part of a RAID, otherwise false.</returns>
    public static async Task<bool> DetectAsync(IRawDisk disk, long offset, long size, CancellationToken cancellationToken)
    {
        // Version 1.1 is in the first sector, so it does not leave another header there
        long[] positions =
        [
            4096, // Version 1.2
            (size - 8192) / 4096 * 4096, // Version 1.0
            size / 65536 * 65536 - 65536 // Version 0.90
        ];

        foreach (var position in positions)
        {
            if (position <= 0 || position + ReadSize > size)
                continue;

            try
            {
                var data = new byte[ReadSize];
                using var stream = await disk.ReadBytesAsync(offset + position, data.Length, cancellationToken).ConfigureAwait(false);
                await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
                if (data.AsSpan().StartsWith(Signature) || data.AsSpan().StartsWith(BigEndianSignature))
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The partition cannot be read there, which is reported when its content is backed up
            }
        }

        return false;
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
