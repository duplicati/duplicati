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
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Finds the Linux filesystem in data that is backed up as raw blocks.
/// </summary>
public static class RawFilesystemDetector
{
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(RawFilesystemDetector));

    /// <summary>
    /// Finds out what a partition or volume holds. This only needs the start of it.
    /// </summary>
    /// <param name="source">Reads blocks from the backup.</param>
    /// <param name="blockSize">The block size of the backup.</param>
    /// <param name="size">The size of the partition or volume in bytes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The filesystem, ext2, ext3, ext4 or XFS, or Unknown, and whether it is an LVM physical volume.</returns>
    public static async Task<(FileSystemType Type, bool IsLvm)> DetectAsync(IImageBlockSource source, int blockSize, long size, CancellationToken cancellationToken)
    {
        var reader = new PartitionBlockReader(source, blockSize);
        try
        {
            var data = await reader.ReadAsync(0, SwapFilesystem.ProbeSize, cancellationToken).ConfigureAwait(false);
            return LvmPhysicalVolume.HasLabel(data) ? (FileSystemType.Unknown, true) : (Detect(data, size), false);
        }
        finally
        {
            reader.Release();
        }
    }

    /// <summary>
    /// Finds the filesystem from the first bytes. An old superblock can be left in space that is used for something else now.
    /// </summary>
    /// <param name="data">The first <see cref="SwapFilesystem.ProbeSize"/> bytes.</param>
    /// <param name="size">The size of the partition or volume in bytes.</param>
    /// <returns>The filesystem, or Unknown.</returns>
    internal static FileSystemType Detect(ReadOnlySpan<byte> data, long size)
    {
        if (SwapFilesystem.HasOtherSignature(data))
            return FileSystemType.Unknown;

        var (type, filesystemSize) = XfsSuperblock.TryParse(data) is { } xfs ? (FileSystemType.XFS, xfs.TotalSize)
            : ExtSuperblock.TryParse(data.Slice(ExtSuperblock.Offset, ExtSuperblock.Size)) is { } ext ? (ext.Type, ext.TotalSize)
            : (FileSystemType.Unknown, 0L);

        // The rest of the filesystem is somewhere else, such as on the other members of a RAID that is not a mirror.
        // It would read as zeros, so files would be missing or have the wrong content without any error.
        if (filesystemSize > size)
        {
            Log.WriteInformationMessage(LOGTAG, "RawFilesystemTooLarge", "The {0} filesystem cannot be browsed, because it is larger than the space for it", type);
            return FileSystemType.Unknown;
        }

        return type;
    }
}
