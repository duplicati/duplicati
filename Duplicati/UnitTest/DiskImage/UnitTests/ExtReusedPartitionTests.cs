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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests a partition that was an ext2 filesystem before it was used for a Linux RAID. The RAID does not
/// clear the superblock of ext2, and stores data in the space that was free.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class ExtReusedPartitionTests
{
    private const int MiB = 1024 * 1024;
    private const int BlockSize = 4096;
    private const int Groups = 32;
    private const int BlocksPerGroup = MiB / BlockSize;

    /// <summary>
    /// Makes an ext2 filesystem of the first revision, with groups of 1 MiB where only the first one is in use
    /// </summary>
    private static byte[] CreateExt2()
    {
        var data = new byte[Groups * MiB];
        var superblock = data.AsSpan(1024);
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x00..], Groups * 128); // Inodes
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x04..], Groups * BlocksPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x18..], 2); // Blocks of 4 KiB
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x1C..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x20..], BlocksPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x24..], BlocksPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superblock[0x28..], 128); // Inodes per group
        BinaryPrimitives.WriteUInt16LittleEndian(superblock[0x38..], 0xEF53);
        BinaryPrimitives.WriteUInt16LittleEndian(superblock[0x3A..], 1); // Unmounted cleanly

        // The group descriptors are in the second block, and the block bitmaps after them
        data.AsSpan(2 * BlockSize, BlocksPerGroup / 8).Fill(0xFF);
        for (var group = 0; group < Groups; group++)
        {
            var descriptor = data.AsSpan(BlockSize + group * 32);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, (uint)(2 + group));
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x0C..], (ushort)(group == 0 ? 0 : BlocksPerGroup));
        }

        return data;
    }

    [TestCase(null, null, 0)]
    [TestCase("1.1", 0, 0)]
    [TestCase("1.2", BlockSize, 0)]
    [TestCase("1.0", Groups * MiB - 8192, 0)]
    [TestCase("1.0", Groups * MiB - 8192, 3584)]
    [TestCase("0.90", Groups * MiB - 65536, 0)]
    [TestCase("0.90", Groups * MiB - 65536, 3584)]
    [TestCase("0.90 big-endian", Groups * MiB - 65536, 0)]
    [TestCase("0.90 big-endian", Groups * MiB - 65536, 3584)]
    public async Task TheFreeSpaceIsReadWhenThePartitionIsUsedForARaidAsync(string? version, int? raidHeader, int extraSize)
    {
        // The space after the filesystem is too small for another block of 4 KiB
        var data = CreateExt2();
        Array.Resize(ref data, data.Length + extraSize);
        if (raidHeader is int offset)
        {
            // The signature and the major version, as mdadm writes them
            data.AsSpan(offset, 512).Clear();
            if (version == "0.90 big-endian")
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), 0xA92B4EFC);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), 0xA92B4EFC);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 4), version!.StartsWith("0.90") ? 0u : 1u);
        }

        var path = Path.Combine(Path.GetTempPath(), $"duplicati-ext-{Guid.NewGuid():N}.img");
        try
        {
            using var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw);
            Assert.IsNull(await disk.InitializeAsync(true, CancellationToken.None));
            disk.ApplyGeometry(MiB + data.Length, 512);
            await disk.WriteBytesAsync(MiB, data, CancellationToken.None);

            Assert.AreEqual(FileSystemType.Ext2, await ExtFilesystem.DetectAsync(disk, MiB, data.Length, CancellationToken.None));
            using var filesystem = await ExtFilesystem.CreateAsync(new BasePartition
            {
                PartitionNumber = 1,
                Type = PartitionType.LinuxFilesystem,
                PartitionTable = new UnknownPartitionTable(disk),
                StartOffset = MiB,
                Size = data.Length,
                FilesystemType = FileSystemType.Ext2,
                RawDisk = disk
            }, CancellationToken.None);

            var read = 0;
            await foreach (var file in filesystem.ListFilesAsync(CancellationToken.None))
                if (((RawBlockFile)file).IsAllocated)
                    read++;
            Assert.AreEqual(raidHeader == null ? 1 : (data.Length + MiB - 1) / MiB, read);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
