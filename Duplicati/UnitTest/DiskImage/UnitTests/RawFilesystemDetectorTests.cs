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
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests finding the filesystem in a partition or volume that is backed up as raw blocks.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class RawFilesystemDetectorTests
{
    private const int BlockSize = LogicalPartitionReaderTests.BlockSize;
    private const int XfsBlockSize = 4096;

    /// <summary>The feature of XFS that tells that the filesystem has to be repaired before it is used.</summary>
    internal const uint XfsNeedsRepair = 0x10;

    /// <summary>
    /// Makes the start of an XFS filesystem with one group and blocks of 4 KiB. Only the superblock is filled in,
    /// so the test needs no tools.
    /// </summary>
    /// <param name="blocks">The number of blocks of the filesystem.</param>
    /// <param name="incompatibleFeatures">The features that a reader has to know.</param>
    /// <returns>The first bytes of the filesystem.</returns>
    internal static byte[] CreateXfsStart(int blocks, uint incompatibleFeatures)
    {
        var data = new byte[2 * BlockSize];
        "XFSB"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), XfsBlockSize);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(8), blocks);
        // The root folder
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(56), 128);
        // The size and the number of the groups
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(84), (uint)blocks);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(88), 1);
        // Version 5, with inodes of 512 bytes
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(100), 5);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(104), 512);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(106), XfsBlockSize / 512);
        // The number of bits for a block, for an inode in a block, and for a block in a group
        data[120] = (byte)BitOperations.Log2(XfsBlockSize);
        data[123] = (byte)BitOperations.Log2(XfsBlockSize / 512);
        data[124] = (byte)(BitOperations.Log2((uint)blocks - 1) + 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(216), incompatibleFeatures);
        return data;
    }

    private static Task<(FileSystemType Type, bool IsLvm)> DetectAsync(byte[] data, long size)
        => RawFilesystemDetector.DetectAsync(new LogicalPartitionReaderTests.MemoryBlockSource(data, null), BlockSize, size, CancellationToken.None);

    [Test]
    public async Task XfsIsFoundWhenAllOfItIsInThePartitionAsync()
    {
        const int blocks = 256;
        var data = CreateXfsStart(blocks, 0);
        Assert.That(await DetectAsync(data, blocks * XfsBlockSize), Is.EqualTo((FileSystemType.XFS, false)));
        Assert.That(await DetectAsync(data, blocks * XfsBlockSize + 12345), Is.EqualTo((FileSystemType.XFS, false)), "The partition can be larger than the filesystem");
    }

    [Test]
    public async Task XfsThatIsLargerThanThePartitionIsNotFoundAsync()
    {
        // The first member of a RAID that is not a mirror starts with the superblock of the whole array
        const int blocks = 256;
        var data = CreateXfsStart(blocks, 0);
        Assert.That(await DetectAsync(data, blocks * XfsBlockSize - 1), Is.EqualTo((FileSystemType.Unknown, false)));
        Assert.That(await DetectAsync(data, blocks * XfsBlockSize / 2), Is.EqualTo((FileSystemType.Unknown, false)));
    }

    [Test]
    public async Task ExtThatIsLargerThanThePartitionIsNotFoundAsync()
    {
        if (!ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        const int size = 16 * 1024 * 1024;
        using var source = new Library.Utility.TempFolder();
        using var image = new Library.Utility.TempFile();
        ExtImageBrowserTests.CreateFilesystem(image, source, "-t ext4", size);

        Task<(FileSystemType Type, bool IsLvm)> DetectImageAsync(long partitionSize)
            => RawFilesystemDetector.DetectAsync(new ExtImageBrowserTests.FileBlockSource(image, BlockSize), BlockSize, partitionSize, CancellationToken.None);

        Assert.That(await DetectImageAsync(size), Is.EqualTo((FileSystemType.Ext4, false)));
        Assert.That(await DetectImageAsync(size / 2), Is.EqualTo((FileSystemType.Unknown, false)));
    }
}
