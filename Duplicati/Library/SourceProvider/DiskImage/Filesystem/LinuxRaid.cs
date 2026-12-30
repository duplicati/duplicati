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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Recognizes partitions that are a part of a Linux RAID (md).
/// </summary>
internal static class LinuxRaid
{
    /// <summary>
    /// The number of bytes that are read at each place the metadata can be.
    /// </summary>
    private const int ReadSize = 4096;

    /// <summary>
    /// The start of the metadata, on little-endian systems.
    /// </summary>
    private static readonly byte[] Signature = [0xFC, 0x4E, 0x2B, 0xA9];

    /// <summary>
    /// The start of the metadata of version 0.90 on big-endian systems. The later versions are always little-endian.
    /// </summary>
    private static readonly byte[] BigEndianSignature = [0xA9, 0x2B, 0x4E, 0xFC];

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
}
