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
    /// Checks for RAID metadata near the end, where versions 0.90 and 1.0 have it. The data of a RAID 1
    /// member of these versions starts where the partition starts, so an LVM label or a filesystem can
    /// be found there too.
    /// </summary>
    /// <param name="read">Reads the partition or volume.</param>
    /// <param name="size">The size of the partition or volume.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if there is RAID metadata.</returns>
    internal static async Task<bool> HasMetadataAtEndAsync(VolumeReader read, long size, CancellationToken cancellationToken)
    {
        // Version 0.90 is in the last full 64 KiB, and version 1.0 is 8 to 12 KiB from the end
        foreach (var offset in new[] { size / 65536 * 65536 - 65536, (size - 8192) / 4096 * 4096 })
        {
            if (offset < 0 || offset > size - 4096)
                continue;
            var data = await read(offset, 4096, cancellationToken).ConfigureAwait(false);
            if (data.AsSpan().StartsWith(Signature) || data.AsSpan().StartsWith(BigEndianSignature))
                return true;
        }
        return false;
    }
}
