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

using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests for the MBR partition type byte written for a partition.
/// These tests work on byte arrays only, so they do not need a disk or
/// administrator privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class MbrPartitionTypesTests
{
    private const long MiB = 1024 * 1024;

    [TestCase(FileSystemType.FAT32, PartitionType.EFI, (byte)0xEF)]
    [TestCase(FileSystemType.Unknown, PartitionType.EFI, (byte)0xEF)]
    [TestCase(FileSystemType.FAT32, PartitionType.Primary, (byte)0x0C)]
    [TestCase(FileSystemType.NTFS, PartitionType.Primary, (byte)0x07)]
    [TestCase(FileSystemType.Unknown, PartitionType.Extended, (byte)0x0F)]
    public void Test_ToTypeByte(FileSystemType filesystemType, PartitionType partitionType, byte expected)
    {
        Assert.AreEqual(expected, MbrPartitionTypes.ToTypeByte(filesystemType, partitionType));
    }

    [Test]
    public void Test_PartitionCreator_EfiPartitionWithFat32_GetsEfiTypeByte()
    {
        // The FAT32 filesystem of an EFI system partition on a GPT disk is detected,
        // but restored alone to an MBR disk the partition must keep the EFI type byte
        var mbr = new byte[512];

        Assert.IsTrue(PartitionCreator.TryWriteMbrEntry(mbr, 512, slot: 1, startOffset: 2 * MiB, size: 100 * MiB, FileSystemType.FAT32, PartitionType.EFI));
        Assert.AreEqual(0xEF, mbr[446 + 4]);
    }
}
