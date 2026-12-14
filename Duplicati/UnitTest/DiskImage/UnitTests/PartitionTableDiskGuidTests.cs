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

namespace Duplicati.UnitTest.DiskImage.UnitTests;
/// <summary>
/// A whole-disk restore writes a synthesized partition table. Windows boot
/// configuration refers to a GPT system disk by its disk GUID, so the GUID must
/// come from the backup, not be generated anew.
/// These tests work on byte arrays only, so they do not need a disk or
/// administrator privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class PartitionTableDiskGuidTests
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
    public async Task Test_PartitionTableSynthesizer_GPT_UsesRecordedDiskGuid_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);
        var diskGuid = Guid.Parse("a52f0bbb-f6f0-4c7a-b70c-d1e03a777312");
        metadata.PartitionTable!.DiskGuid = diskGuid;

        var gptData = PartitionTableSynthesizer.SynthesizeGPT(metadata);

        // Parsing also validates the header and entry checksums.
        var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(gptData, 512, CancellationToken.None), "Synthesized GPT should parse.");
        Assert.AreEqual(diskGuid, gpt.DiskGuid, "The restored disk should keep the disk GUID from the backup.");
    }

    [Test]
    public async Task Test_PartitionTableSynthesizer_GPT_WithoutRecordedDiskGuid_GeneratesOne_Async()
    {
        // Backups made before the disk GUID was recorded still restore.
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);

        var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(metadata), 512, CancellationToken.None));
        Assert.AreNotEqual(Guid.Empty, gpt.DiskGuid);
    }

    [Test]
    public void Test_GeometryMetadata_RoundTrip_PreservesDiskGuid()
    {
        var gpt = CreateBootIdentityMetadata(PartitionTableType.GPT);
        gpt.PartitionTable!.DiskGuid = Guid.NewGuid();

        Assert.AreEqual(gpt.PartitionTable.DiskGuid, GeometryMetadata.FromJson(gpt.ToJson())!.PartitionTable!.DiskGuid);

        // Metadata written by earlier versions has no disk GUID.
        Assert.IsNull(GeometryMetadata.FromJson(CreateBootIdentityMetadata(PartitionTableType.GPT).ToJson())!.PartitionTable!.DiskGuid);
    }
}
