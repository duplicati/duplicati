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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
using NUnit.Framework;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// A filesystem can be written to the whole disk, without a partition table. Its boot sector ends
/// with the signature of an MBR, so it was read as one: the backup had no partitions, or partitions
/// made from the boot code, and did not contain the data on the disk.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class DiskWithoutPartitionTableTests
{
    private const int SectorSize = 512;
    private const long DiskSize = 16 * 1024 * 1024;

    private static byte[] BootSector(int labelOffset, string label, byte bootCode)
    {
        var sector = new byte[SectorSize];
        Array.Fill(sector, bootCode, 0x78, 510 - 0x78);
        Encoding.ASCII.GetBytes(label).CopyTo(sector, labelOffset);
        sector[510] = 0x55;
        sector[511] = 0xAA;
        return sector;
    }

    [TestCase(0x03, "NTFS    ", 0x20)]
    [TestCase(0x03, "EXFAT   ", 0xF4)]
    [TestCase(0x52, "FAT32   ", 0x00)]
    [TestCase(0x36, "FAT16   ", 0x00)]
    [TestCase(0x36, "FAT12   ", 0x00)]
    public async Task TheWholeDiskIsBackedUpAsync(int labelOffset, string label, byte bootCode)
    {
        var path = Path.Combine(Path.GetTempPath(), $"duplicati-nopartitions-{Guid.NewGuid():N}.img");
        try
        {
            using var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw);
            Assert.That(await disk.InitializeAsync(true, CancellationToken.None), Is.Null);
            disk.ApplyGeometry(DiskSize, SectorSize);
            await disk.WriteBytesAsync(0, BootSector(labelOffset, label, bootCode), CancellationToken.None);

            var partitions = new List<IPartition>();
            var provider = new SourceProvider($"diskimage://{path}", string.Empty, new Dictionary<string, string?>());
            await foreach (var entry in new DiskSourceEntry(provider, disk, string.Empty).Enumerate(CancellationToken.None))
                if (entry is PartitionSourceEntry partition)
                    partitions.Add(partition.Partition);

            Assert.That(partitions, Has.Count.EqualTo(1));
            Assert.That(partitions[0].PartitionTable.TableType, Is.EqualTo(PartitionTableType.Unknown));
            Assert.That(partitions[0].StartOffset, Is.Zero);
            Assert.That(partitions[0].Size, Is.EqualTo(DiskSize));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
