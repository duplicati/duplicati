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
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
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

        var restored = GeometryMetadata.FromJson(mbr.ToJson())!;
        CollectionAssert.AreEqual(mbr.PartitionTable.BootCode, restored.PartitionTable!.BootCode);
        Assert.AreEqual(true, restored.Partitions![0].Bootable);

        // Metadata written by earlier versions has neither field.
        var old = GeometryMetadata.FromJson(CreateBootIdentityMetadata(PartitionTableType.MBR).ToJson())!;
        Assert.IsNull(old.PartitionTable!.BootCode);
        Assert.IsNull(old.Partitions![0].Bootable);
    }
}
