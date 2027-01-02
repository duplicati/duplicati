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
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;
/// <summary>
/// A whole-disk restore writes a synthesized partition table. A BIOS system
/// boots from the MBR boot code into the active partition, and Windows boot
/// configuration refers to an MBR disk by its signature, so these must come
/// from the backup.
/// These tests work on byte arrays only, so they do not need a disk or
/// administrator privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class PartitionTableMbrBootRecordTests
{
    private const long MiB = 1024 * 1024;

    private static GeometryMetadata CreateBootIdentityMetadata(PartitionTableType tableType)
    {
        const int sectorSize = 512;
        return new GeometryMetadata
        {
            Disk = new DiskGeometry
            {
                SectorSize = sectorSize,
                Size = 100 * MiB,
                Sectors = 100 * MiB / sectorSize,
                TableType = tableType
            },
            PartitionTable = new PartitionTableGeometry
            {
                Type = tableType,
                SectorSize = sectorSize,
                HasProtectiveMbr = tableType == PartitionTableType.GPT
            },
            Partitions =
            [
                new PartitionGeometry
                {
                    Number = 1,
                    Type = PartitionType.Primary,
                    FilesystemType = FileSystemType.FAT32,
                    StartOffset = sectorSize * 2048,
                    Size = 20 * MiB,
                    TableType = tableType,
                    VolumeGuid = tableType == PartitionTableType.GPT ? Guid.NewGuid() : null
                }
            ]
        };
    }

    [Test]
    public async Task Test_PartitionTableSynthesizer_MBR_UsesRecordedBootCode_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        var bootCode = new byte[PartitionTableSynthesizer.MbrBootCodeSize];
        for (var i = 0; i < bootCode.Length; i++)
            bootCode[i] = (byte)(i * 7 + 1);
        metadata.PartitionTable!.BootCode = bootCode;

        var mbrData = PartitionTableSynthesizer.SynthesizeMBR(metadata);

        CollectionAssert.AreEqual(bootCode, mbrData[..PartitionTableSynthesizer.MbrBootCodeSize],
            "Boot code and disk signature should come from the backup.");
        Assert.AreEqual(0x55, mbrData[510]);
        Assert.AreEqual(0xAA, mbrData[511]);

        var mbr = new MBR(null);
        Assert.IsTrue(await mbr.ParseAsync(mbrData, 512, CancellationToken.None), "Synthesized MBR should parse.");
    }

    [Test]
    public void Test_PartitionTableSynthesizer_MBR_WithoutRecordedBootCode_LeavesZeros()
    {
        var mbrData = PartitionTableSynthesizer.SynthesizeMBR(CreateBootIdentityMetadata(PartitionTableType.MBR));

        Assert.IsTrue(mbrData[..PartitionTableSynthesizer.MbrBootCodeSize].AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    [Test]
    public void Test_PartitionTableSynthesizer_MBR_KeepsActivePartition()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].Bootable = true;

        var mbrData = PartitionTableSynthesizer.SynthesizeMBR(metadata);

        Assert.AreEqual(0x80, mbrData[PartitionTableSynthesizer.MbrBootCodeSize], "The active partition should stay active.");

        // Backups made before the flag was recorded get no active partition, as before.
        metadata.Partitions[0].Bootable = null;
        Assert.AreEqual(0x00, PartitionTableSynthesizer.SynthesizeMBR(metadata)[PartitionTableSynthesizer.MbrBootCodeSize]);
    }

    [Test]
    public void Test_PartitionTableSynthesizer_GetActiveMbrStartOffsets_FindsActiveEntries()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].Bootable = true;
        metadata.Partitions.Add(new PartitionGeometry
        {
            Number = 2,
            Type = PartitionType.Primary,
            FilesystemType = FileSystemType.FAT32,
            StartOffset = 512 * 2048 + 20 * MiB,
            Size = 20 * MiB,
            TableType = PartitionTableType.MBR
        });

        var active = PartitionTableSynthesizer.GetActiveMbrStartOffsets(PartitionTableSynthesizer.SynthesizeMBR(metadata), 512);

        CollectionAssert.AreEquivalent(new[] { 512L * 2048 }, active);
    }

    [Test]
    public void Test_GeometryMetadata_RoundTrip_PreservesBootRecord()
    {
        var mbr = CreateBootIdentityMetadata(PartitionTableType.MBR);
        mbr.PartitionTable!.BootCode = new byte[PartitionTableSynthesizer.MbrBootCodeSize];
        mbr.PartitionTable.BootCode[440] = 0x5A;
        mbr.Partitions![0].Bootable = true;
        mbr.Partitions[0].MbrTypeByte = 0x27;

        var restored = GeometryMetadata.FromJson(mbr.ToJson())!;
        CollectionAssert.AreEqual(mbr.PartitionTable.BootCode, restored.PartitionTable!.BootCode!);
        Assert.AreEqual(true, restored.Partitions![0].Bootable);
        Assert.AreEqual((byte)0x27, restored.Partitions[0].MbrTypeByte);

        // Metadata written by earlier versions has neither field.
        var old = GeometryMetadata.FromJson(CreateBootIdentityMetadata(PartitionTableType.MBR).ToJson())!;
        Assert.IsNull(old.PartitionTable!.BootCode);
        Assert.IsNull(old.Partitions![0].Bootable);
    }

    [Test]
    public async Task Test_DiskSourceEntry_MBR_RecordsBootRecord_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        var bootCode = new byte[PartitionTableSynthesizer.MbrBootCodeSize];
        for (var i = 0; i < bootCode.Length; i++)
            bootCode[i] = (byte)(i * 7 + 1);
        metadata.PartitionTable!.BootCode = bootCode;
        metadata.Partitions![0].Bootable = true;
        metadata.Partitions.Add(new PartitionGeometry
        {
            Number = 2,
            Type = PartitionType.Primary,
            FilesystemType = FileSystemType.FAT32,
            StartOffset = 512 * 2048 + 20 * MiB,
            Size = 20 * MiB,
            TableType = PartitionTableType.MBR
        });

        var backedUp = await BackUpGeometryAsync(metadata, PartitionTableSynthesizer.SynthesizeMBR(metadata));

        Assert.AreEqual(PartitionTableType.MBR, backedUp.PartitionTable!.Type);
        CollectionAssert.AreEqual(bootCode, backedUp.PartitionTable.BootCode!, "The backup should record the boot code and disk signature.");
        Assert.AreEqual(2, backedUp.Partitions!.Count);
        Assert.AreEqual(true, backedUp.Partitions.Single(p => p.StartOffset == 512 * 2048).Bootable, "The active partition should be recorded as bootable.");
        Assert.AreEqual(false, backedUp.Partitions.Single(p => p.StartOffset != 512 * 2048).Bootable, "The other partition should be recorded as not bootable.");
    }

    /// <summary>
    /// Creates data for the area after the MBR, which ends with a byte that is not zero.
    /// </summary>
    private static byte[] CreateBootArea(int size)
        => Enumerable.Range(0, size).Select(i => (byte)(i % 251 + 1)).ToArray();

    [TestCase(2048 * 512, 2047 * 512, 2047 * 512, TestName = "BootArea_FillsTheSpaceBeforeThePartition")]
    [TestCase(2048 * 512, 50001, 50001, TestName = "BootArea_WithoutTheZerosAtTheEnd")]
    [TestCase(63 * 512, 62 * 512, 62 * 512, TestName = "BootArea_PartitionAtSector63")]
    [TestCase(8192 * 512, 8191 * 512, 2047 * 512, TestName = "BootArea_StopsAtTheLimit")]
    [TestCase(2048 * 512, 0, 0, TestName = "BootArea_Empty")]
    [TestCase(512, 0, 0, TestName = "BootArea_NoSpace")]
    public async Task Test_DiskSourceEntry_MBR_RecordsAndRestoresBootArea_Async(int partitionOffset, int size, int expectedSize)
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].StartOffset = partitionOffset;

        // The partition starts with data that must not end up in the area
        var start = new byte[partitionOffset + 4096];
        PartitionTableSynthesizer.SynthesizeMBR(metadata).CopyTo(start, 0);
        var bootArea = CreateBootArea(size);
        bootArea.CopyTo(start, 512);
        start.AsSpan(partitionOffset).Fill(0xEE);

        var backedUp = await BackUpGeometryAsync(metadata, start);

        // The whole area is recorded, also when it ends with zeros or has only zeros
        var areaSize = Math.Min(partitionOffset, 2048 * 512) - 512;
        Assert.AreEqual(areaSize, backedUp.PartitionTable!.BootAreaSize);
        if (expectedSize == 0)
            Assert.IsNull(backedUp.PartitionTable!.BootArea);
        else
            CollectionAssert.AreEqual(bootArea[..expectedSize], backedUp.PartitionTable!.BootArea!);

        var restored = PartitionTableSynthesizer.SynthesizeMBR(backedUp);
        Assert.AreEqual(512 + areaSize, restored.Length, "The zeros at the end must be written too, but not the partition.");
        CollectionAssert.AreEqual(start[..restored.Length], restored);
    }

    [Test]
    public void Test_PartitionTableSynthesizer_MBR_BootArea_LargeSectors()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Disk!.SectorSize = 4096;
        var bootArea = CreateBootArea(5000);
        metadata.PartitionTable!.BootArea = bootArea;
        metadata.PartitionTable.BootAreaSize = bootArea.Length;

        var restored = PartitionTableSynthesizer.SynthesizeMBR(metadata);

        Assert.AreEqual(8192, restored.Length, "Only full sectors can be written to a disk.");
        CollectionAssert.AreEqual(bootArea, restored[512..5512]);
    }

    [Test]
    public void Test_PartitionTableSynthesizer_MBR_BootAreaOverPartition_IsNotWritten()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].StartOffset = 63 * 512;
        metadata.PartitionTable!.BootArea = CreateBootArea(63 * 512);
        metadata.PartitionTable.BootAreaSize = 63 * 512;

        Assert.AreEqual(512, PartitionTableSynthesizer.SynthesizeMBR(metadata).Length);
    }

    [Test]
    public async Task Test_DiskSourceEntry_GPT_RecordsNoBootArea_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);

        var backedUp = await BackUpGeometryAsync(metadata, PartitionTableSynthesizer.SynthesizeGPT(metadata));

        Assert.IsNull(backedUp.PartitionTable!.BootArea);
        Assert.IsNull(backedUp.PartitionTable.BootAreaSize);
    }

    [TestCase(8192 * 512, 3 * 1024 * 1024, true, TestName = "DataAfterBootArea_IsFound")]
    [TestCase(8192 * 512, 512, false, TestName = "DataAfterBootArea_OnlyInTheKeptArea")]
    [TestCase(2048 * 512, 2048 * 512, false, TestName = "DataAfterBootArea_PartitionAtTheLimit")]
    public async Task Test_PartitionTableSynthesizer_HasDataAfterMbrBootArea_Async(int partitionOffset, int dataOffset, bool expected)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"duplicati-bootarea-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "disk.img");
            using var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw);
            Assert.IsNull(await disk.InitializeAsync(true, CancellationToken.None), "The image should be created.");
            disk.ApplyGeometry(100 * MiB, 512);
            await disk.WriteBytesAsync(dataOffset, CreateBootArea(512), CancellationToken.None);

            Assert.AreEqual(expected, await PartitionTableSynthesizer.HasDataAfterMbrBootAreaAsync(disk, [partitionOffset], CancellationToken.None));
            Assert.IsFalse(await PartitionTableSynthesizer.HasDataAfterMbrBootAreaAsync(disk, [], CancellationToken.None), "A disk without partitions has no area before the first partition.");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public async Task Test_ImageFileRestore_MBR_WritesBootArea_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.PartitionTable!.BootArea = CreateBootArea(50001);
        metadata.PartitionTable.BootAreaSize = 2047 * 512;
        var expected = PartitionTableSynthesizer.SynthesizeMBR(metadata);
        Assert.AreEqual(2048 * 512, expected.Length);

        var folder = Path.Combine(Path.GetTempPath(), $"duplicati-bootarea-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "restored.img");
            using (var provider = new ImageFileRestoreProvider($"diskimage-file://{path}", new Dictionary<string, string?>()))
            {
                await provider.Initialize(CancellationToken.None);
                await using (var stream = await provider.OpenReadWrite(Path.Combine(provider.TargetDestination, GeometryMetadata.FileName), CancellationToken.None))
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(metadata.ToJson()));
                await provider.Finalize(null, true, CancellationToken.None);
            }

            using var image = new ImageFile(path, path, createNew: false, sparse: true, format: null);
            Assert.IsNull(await image.InitializeAsync(false, CancellationToken.None), "The image should open.");
            var restored = new byte[expected.Length];
            Assert.AreEqual(restored.Length, await image.ReadBytesAsync(0, restored, CancellationToken.None));
            CollectionAssert.AreEqual(expected, restored, "The restore should write the area before the first partition.");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>
    /// Offset of the type byte of the given MBR primary partition entry.
    /// </summary>
    private static int MbrTypeByteOffset(int entry) => PartitionTableSynthesizer.MbrBootCodeSize + entry * 16 + 4;

    [Test]
    public void Test_PartitionTableSynthesizer_MBR_UsesRecordedTypeByte()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].FilesystemType = FileSystemType.NTFS;
        metadata.Partitions[0].MbrTypeByte = 0x27;

        Assert.AreEqual(0x27, PartitionTableSynthesizer.SynthesizeMBR(metadata)[MbrTypeByteOffset(0)], "The recorded type byte should be restored.");

        // Backups made before the type byte was recorded get the derived type, as before.
        metadata.Partitions[0].MbrTypeByte = null;
        Assert.AreEqual(0x07, PartitionTableSynthesizer.SynthesizeMBR(metadata)[MbrTypeByteOffset(0)]);
    }

    [Test]
    public async Task Test_DiskSourceEntry_MBR_RecordsAndRestoresTypeBytes_Async()
    {
        // A hidden Windows recovery partition (NTFS, 0x27) and a Linux partition (0x83).
        // Neither type byte can be derived from the filesystem type.
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].FilesystemType = FileSystemType.NTFS;
        metadata.Partitions.Add(new PartitionGeometry
        {
            Number = 2,
            Type = PartitionType.Primary,
            FilesystemType = FileSystemType.Unknown,
            StartOffset = 512 * 2048 + 20 * MiB,
            Size = 20 * MiB,
            TableType = PartitionTableType.MBR
        });
        var table = PartitionTableSynthesizer.SynthesizeMBR(metadata);
        table[MbrTypeByteOffset(0)] = 0x27;
        table[MbrTypeByteOffset(1)] = 0x83;

        var backedUp = await BackUpGeometryAsync(metadata, table);

        Assert.IsNotNull(backedUp.Partitions);
        Assert.AreEqual((byte)0x27, backedUp.Partitions!.Single(p => p.StartOffset == 512 * 2048).MbrTypeByte, "The recovery partition type should be recorded.");
        Assert.AreEqual((byte)0x83, backedUp.Partitions!.Single(p => p.StartOffset != 512 * 2048).MbrTypeByte, "The Linux partition type should be recorded.");

        var restored = PartitionTableSynthesizer.SynthesizeMBR(backedUp);
        Assert.AreEqual(0x27, restored[MbrTypeByteOffset(0)], "The recovery partition should keep its type on restore.");
        Assert.AreEqual(0x83, restored[MbrTypeByteOffset(1)], "The Linux partition should keep its type on restore.");
    }

    [Test]
    public void Test_PartitionTableSynthesizer_GetMbrTypeBytes_SkipsEmptyEntries()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);
        metadata.Partitions![0].MbrTypeByte = 0x1C;

        var typeBytes = PartitionTableSynthesizer.GetMbrTypeBytes(PartitionTableSynthesizer.SynthesizeMBR(metadata), 512);

        Assert.AreEqual(1, typeBytes.Count);
        Assert.AreEqual((byte)0x1C, typeBytes[512L * 2048]);
    }

    /// <summary>
    /// Writes a partition table to a raw image file and backs the image up with
    /// <see cref="DiskSourceEntry"/>, as a full disk backup does.
    /// </summary>
    /// <param name="metadata">The geometry of the disk to write.</param>
    /// <param name="table">The partition table to write at the start of the disk.</param>
    /// <returns>The geometry metadata the backup emits as geometry.json.</returns>
    private static async Task<GeometryMetadata> BackUpGeometryAsync(GeometryMetadata metadata, byte[] table)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"duplicati-bootid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "disk.img");
            using (var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw))
            {
                Assert.IsNull(await disk.InitializeAsync(true, CancellationToken.None), "The image should be created.");
                disk.ApplyGeometry(metadata.Disk!.Size, metadata.Disk.SectorSize);
                await disk.WriteBytesAsync(0, table, CancellationToken.None);
                if (metadata.PartitionTable!.Type == PartitionTableType.GPT)
                    await PartitionTableSynthesizer.WriteSecondaryGPTAsync(disk, metadata, table, CancellationToken.None);
            }

            using var image = new ImageFile(path, path, createNew: false, sparse: true, format: null);
            Assert.IsNull(await image.InitializeAsync(false, CancellationToken.None), "The image should open.");
            var provider = new SourceProvider($"diskimage://{path}", string.Empty, new Dictionary<string, string?>());

            await foreach (var entry in new DiskSourceEntry(provider, image, string.Empty).Enumerate(CancellationToken.None))
            {
                if (entry is not GeometrySourceEntry geometry)
                    continue;

                using var stream = await geometry.OpenRead(CancellationToken.None);
                using var reader = new StreamReader(stream);
                return GeometryMetadata.FromJson(await reader.ReadToEndAsync())!;
            }

            NUnit.Framework.Assert.Fail("The backup should emit geometry.json.");
            return null!;
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
