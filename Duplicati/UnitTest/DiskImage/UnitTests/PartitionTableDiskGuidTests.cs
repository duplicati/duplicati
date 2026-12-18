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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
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

    [TestCase("{A52F0BBB-F6F0-4C7A-B70C-D1E03A777312}")]
    [TestCase("a52f0bbb-f6f0-4c7a-b70c-d1e03a777312")]
    [TestCase(" A52F0BBB-F6F0-4C7A-B70C-D1E03A777312 ")]
    public async Task Test_RestoreDiskGuidOption_IsWrittenForOlderBackup_Async(string value)
    {
        // A backup made before the disk GUID was recorded: the GUID from Get-Disk
        // (with braces) or sgdisk (without) is written instead of a random one.
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);
        var options = new Dictionary<string, string?> { [OptionsHelper.DISK_RESTORE_DISK_GUID_OPTION] = value };

        RestoreProvider.ApplyDiskGuidOverride(metadata, RestoreProvider.ParseDiskGuid(options));

        var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(metadata), 512, CancellationToken.None));
        Assert.AreEqual(Guid.Parse("a52f0bbb-f6f0-4c7a-b70c-d1e03a777312"), gpt.DiskGuid);
    }

    [Test]
    public void Test_RestoreDiskGuidOption_ReplacesRecordedGuid()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);
        metadata.PartitionTable!.DiskGuid = Guid.NewGuid();
        var given = Guid.NewGuid();

        RestoreProvider.ApplyDiskGuidOverride(metadata, given);

        Assert.AreEqual(given, metadata.PartitionTable.DiskGuid);
    }

    [Test]
    public void Test_RestoreDiskGuidOption_NotSet_KeepsRecordedGuid()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);
        var recorded = Guid.NewGuid();
        metadata.PartitionTable!.DiskGuid = recorded;

        RestoreProvider.ApplyDiskGuidOverride(metadata, RestoreProvider.ParseDiskGuid(new Dictionary<string, string?>()));
        Assert.AreEqual(recorded, metadata.PartitionTable.DiskGuid);

        RestoreProvider.ApplyDiskGuidOverride(metadata, RestoreProvider.ParseDiskGuid(new Dictionary<string, string?> { [OptionsHelper.DISK_RESTORE_DISK_GUID_OPTION] = " " }));
        Assert.AreEqual(recorded, metadata.PartitionTable.DiskGuid);
    }

    [Test]
    public void Test_RestoreDiskGuidOption_IgnoredOnMbr()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.MBR);

        RestoreProvider.ApplyDiskGuidOverride(metadata, Guid.NewGuid());

        Assert.IsNull(metadata.PartitionTable!.DiskGuid);
    }

    [TestCase("not-a-guid")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public void Test_RestoreDiskGuidOption_RejectsInvalidValue(string value)
    {
        var options = new Dictionary<string, string?> { [OptionsHelper.DISK_RESTORE_DISK_GUID_OPTION] = value };

        var ex = Assert.Throws<Library.Interface.UserInformationException>(() => RestoreProvider.ParseDiskGuid(options));
        Assert.AreEqual("DiskImageRestoreInvalidDiskGuid", ex!.HelpID);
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

    [Test]
    public async Task Test_DiskSourceEntry_GPT_RecordsDiskGuid_Async()
    {
        var metadata = CreateBootIdentityMetadata(PartitionTableType.GPT);
        var diskGuid = Guid.Parse("a52f0bbb-f6f0-4c7a-b70c-d1e03a777312");
        metadata.PartitionTable!.DiskGuid = diskGuid;

        var backedUp = await BackUpGeometryAsync(metadata, PartitionTableSynthesizer.SynthesizeGPT(metadata));

        Assert.AreEqual(PartitionTableType.GPT, backedUp.PartitionTable!.Type);
        Assert.AreEqual(diskGuid, backedUp.PartitionTable.DiskGuid, "The backup should record the disk GUID of the source disk.");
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
