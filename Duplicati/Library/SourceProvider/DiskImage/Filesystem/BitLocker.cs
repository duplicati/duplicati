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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Recognizes partitions that are encrypted with BitLocker.
/// </summary>
internal static class BitLocker
{
    /// <summary>
    /// The number of bytes needed to recognize the volume header.
    /// </summary>
    private const int HeaderSize = 512;

    /// <summary>
    /// The offset of the OEM ID in the volume header.
    /// </summary>
    private const int OemIdOffset = 0x03;

    /// <summary>
    /// The offset of the BitLocker identifier in the volume header of a removable drive (BitLocker To Go).
    /// </summary>
    private const int ToGoIdentifierOffset = 0x1A8;

    /// <summary>
    /// The identifiers that mark a volume header as BitLocker. The second one is for
    /// volumes that are encrypted when they are written (encrypt-on-write).
    /// </summary>
    private static readonly byte[][] Identifiers =
    [
        new Guid("4967d63b-2e29-4ad8-8399-f6a339e3d001").ToByteArray(),
        new Guid("92a84d3b-dd80-4d0e-9e4e-b1e3284eaed8").ToByteArray()
    ];

    /// <summary>
    /// Checks if a partition is encrypted with BitLocker, as seen through the given disk.
    /// An unlocked volume that is read from a snapshot has no BitLocker header.
    /// </summary>
    /// <param name="disk">The disk to read from.</param>
    /// <param name="offset">The offset on the disk where the partition starts.</param>
    /// <param name="size">The size of the partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the data of the partition is encrypted with BitLocker, otherwise false.</returns>
    public static async Task<bool> DetectAsync(IRawDisk disk, long offset, long size, CancellationToken cancellationToken)
    {
        if (size < HeaderSize)
            return false;

        try
        {
            var header = new byte[HeaderSize];
            using var stream = await disk.ReadBytesAsync(offset, header.Length, cancellationToken).ConfigureAwait(false);
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            return IsBitLockerHeader(header);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The partition cannot be read, which is reported when its content is backed up
            return false;
        }
    }

    /// <summary>
    /// Checks if a volume header is a BitLocker header.
    /// </summary>
    /// <param name="header">The first sector of the volume.</param>
    /// <returns>True if the header is a BitLocker header, otherwise false.</returns>
    private static bool IsBitLockerHeader(byte[] header)
    {
        var oemId = header.AsSpan(OemIdOffset, 8);
        if (oemId.SequenceEqual("-FVE-FS-"u8))
            return true;

        // A removable drive starts with a small FAT volume that holds the reader
        // application, so only the identifier tells it from a normal FAT volume
        return oemId.SequenceEqual("MSWIN4.1"u8)
            && Array.Exists(Identifiers, x => header.AsSpan(ToGoIdentifierOffset, x.Length).SequenceEqual(x));
    }
}
