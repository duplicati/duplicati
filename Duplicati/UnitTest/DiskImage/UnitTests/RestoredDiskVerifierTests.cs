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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// The restore test rebuilds each disk image in a sparse image file and checks it with
/// <see cref="RestoredDiskVerifier"/>. These tests build such an image file by hand, with a
/// partition table and file system boot sectors, and damage it in the ways a faulty restore
/// would. They need no disk and no privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class RestoredDiskVerifierTests
{
    private const long MiB = 1024 * 1024;
    private const int SectorSize = 512;
    private const long DiskSize = 64 * MiB;
    private const long FatStart = 1 * MiB;
    private const long FatSize = 20 * MiB;
    private const long NtfsStart = 21 * MiB;
    private const long NtfsSize = 40 * MiB;
    /// <summary>The cluster of the $MFT in the test NTFS volume (4 KiB clusters)</summary>
    private const long MftCluster = 4;
    private static readonly Guid DiskGuid = Guid.Parse("a52f0bbb-f6f0-4c7a-b70c-d1e03a777312");

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-verifier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_folder, true); } catch { }
    }

    private static GeometryMetadata CreateMetadata(PartitionTableType tableType) => new()
    {
        Disk = new DiskGeometry { SectorSize = SectorSize, Size = DiskSize, Sectors = DiskSize / SectorSize, TableType = tableType },
        PartitionTable = new PartitionTableGeometry
        {
            Type = tableType,
            SectorSize = SectorSize,
            HasProtectiveMbr = tableType == PartitionTableType.GPT,
            DiskGuid = tableType == PartitionTableType.GPT ? DiskGuid : null,
            BootCode = CreateBootCode()
        },
        Partitions =
        [
            new PartitionGeometry
            {
                Number = 1,
                Type = tableType == PartitionTableType.GPT ? PartitionType.EFI : PartitionType.Primary,
                FilesystemType = FileSystemType.FAT32,
                StartOffset = FatStart,
                Size = FatSize,
                TableType = tableType,
                VolumeGuid = tableType == PartitionTableType.GPT ? Guid.NewGuid() : null,
                MbrTypeByte = tableType == PartitionTableType.MBR ? (byte)0x0C : null,
                Bootable = tableType == PartitionTableType.MBR ? true : null
            },
            new PartitionGeometry
            {
                Number = 2,
                Type = PartitionType.Primary,
                FilesystemType = FileSystemType.NTFS,
                StartOffset = NtfsStart,
                Size = NtfsSize,
                TableType = tableType,
                VolumeGuid = tableType == PartitionTableType.GPT ? Guid.NewGuid() : null,
                MbrTypeByte = tableType == PartitionTableType.MBR ? (byte)0x07 : null,
                Bootable = tableType == PartitionTableType.MBR ? false : null
            }
        ],
        // The backup reads both file systems in blocks of 1 MiB, the first of which a quick check restores
        Filesystems =
        [
            new FilesystemGeometry { Type = FileSystemType.FAT32, PartitionNumber = 1, PartitionStartOffset = FatStart, BlockSize = (int)MiB },
            new FilesystemGeometry { Type = FileSystemType.NTFS, PartitionNumber = 2, PartitionStartOffset = NtfsStart, BlockSize = (int)MiB }
        ]
    };

    /// <summary>Boot code with a disk signature, as recorded from a BIOS disk</summary>
    private static byte[] CreateBootCode()
    {
        var code = new byte[PartitionTableSynthesizer.MbrBootCodeSize];
        for (var i = 0; i < 440; i++)
            code[i] = (byte)(i * 7 + 3);
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(440), 0x1234ABCD);
        return code;
    }

    /// <summary>
    /// Writes an image file the way a correct restore does: the synthesized partition table, both
    /// GPT headers, and the start of a FAT32 and an NTFS file system.
    /// </summary>
    private async Task<ImageFile> CreateImageAsync(GeometryMetadata metadata)
    {
        var path = Path.Combine(_folder, $"{Guid.NewGuid():N}.img");
        var image = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw);
        Assert.IsNull(await image.InitializeAsync(true, CancellationToken.None), "The image should be created.");
        image.ApplyGeometry(DiskSize, SectorSize);

        var table = PartitionTableSynthesizer.SynthesizePartitionTable(metadata)!;
        await image.WriteBytesAsync(0, table, CancellationToken.None);
        if (metadata.PartitionTable!.Type == PartitionTableType.GPT)
            await PartitionTableSynthesizer.WriteSecondaryGPTAsync(image, metadata, table, CancellationToken.None);

        // FAT32: boot sector, FSInfo, backup boot sector and the first FAT entries
        var fatBoot = CreateFat32BootSector();
        await image.WriteBytesAsync(FatStart, fatBoot, CancellationToken.None);
        await image.WriteBytesAsync(FatStart + 6 * SectorSize, fatBoot, CancellationToken.None);
        var fsInfo = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(0), 0x41615252);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(484), 0x61417272);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(508), 0xAA550000);
        await image.WriteBytesAsync(FatStart + SectorSize, fsInfo, CancellationToken.None);
        var fat = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(0), 0x0FFFFFF8);
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(4), 0x0FFFFFFF);
        await image.WriteBytesAsync(FatStart + 32 * SectorSize, fat, CancellationToken.None);

        // NTFS: boot sector, backup boot sector in the last sector of the partition, and the $MFT
        var ntfsBoot = CreateNtfsBootSector();
        await image.WriteBytesAsync(NtfsStart, ntfsBoot, CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + NtfsSize - SectorSize, ntfsBoot, CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + MftCluster * 4096, Encoding.ASCII.GetBytes("FILE0"), CancellationToken.None);

        return image;
    }

    private static byte[] CreateFat32BootSector()
    {
        var b = new byte[SectorSize];
        b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90;
        Encoding.ASCII.GetBytes("MSDOS5.0").CopyTo(b, 3);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x0B), SectorSize);
        b[0x0D] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x0E), 32);
        b[0x10] = 2;
        b[0x15] = 0xF8;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x20), (uint)(FatSize / SectorSize));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x24), 320);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x2C), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x30), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x32), 6);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 0x52);
        b[510] = 0x55; b[511] = 0xAA;
        return b;
    }

    private static byte[] CreateNtfsBootSector()
    {
        var b = new byte[SectorSize];
        b[0] = 0xEB; b[1] = 0x52; b[2] = 0x90;
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(b, 3);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x0B), SectorSize);
        b[0x0D] = 8;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x28), (ulong)(NtfsSize / SectorSize - 1));
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x30), MftCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x38), 2);
        b[0x40] = 0xF6;
        b[0x44] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x48), 0x1122334455667788);
        b[510] = 0x55; b[511] = 0xAA;
        return b;
    }

    private static Task<IReadOnlyList<RestoreVerificationProblem>> VerifyAsync(ImageFile image, GeometryMetadata metadata, bool partial)
        => RestoredDiskVerifier.VerifyAsync(image, metadata, partial, CancellationToken.None);

    private static string Describe(IEnumerable<RestoreVerificationProblem> problems)
        => string.Join("; ", problems.Select(p => $"{p.Item}: expected {p.Expected}, actual {p.Actual}"));

    private static void AssertProblem(IReadOnlyList<RestoreVerificationProblem> problems, string item, string text)
        => Assert.IsTrue(problems.Any(p => p.Item == item && (p.Expected + " " + p.Actual).Contains(text, StringComparison.Ordinal)),
            $"Expected a problem with {item} about '{text}', got: {Describe(problems)}");

    [TestCase(PartitionTableType.GPT, false)]
    [TestCase(PartitionTableType.GPT, true)]
    [TestCase(PartitionTableType.MBR, false)]
    [TestCase(PartitionTableType.MBR, true)]
    public async Task Test_RestoredDiskVerifier_CorrectDisk_HasNoProblems_Async(PartitionTableType tableType, bool partial)
    {
        var metadata = CreateMetadata(tableType);
        using var image = await CreateImageAsync(metadata);

        var problems = await VerifyAsync(image, metadata, partial);

        Assert.AreEqual(0, problems.Count, Describe(problems));
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_OtherDiskGuid_IsReported_Async()
    {
        // The cause of 0xc000000e after a restore: Windows looks for the system disk by its GUID
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        metadata.PartitionTable!.DiskGuid = Guid.NewGuid();

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "partition table", "disk GUID " + metadata.PartitionTable.DiskGuid);
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_DamagedPrimaryHeader_IsReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(SectorSize + 40, new byte[] { 0x01 }, CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "primary GPT header", "header checksum");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_DamagedPartitionEntries_AreReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(2 * SectorSize + 56, new byte[] { 0x41 }, CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "primary GPT header", "partition entries checksum");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_MissingBackupHeader_IsReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(DiskSize - SectorSize, new byte[SectorSize], CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "backup GPT header", "no GPT header");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_MissingAndChangedPartitions_AreReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        metadata.Partitions!.Add(new PartitionGeometry { Number = 3, Type = PartitionType.Primary, StartOffset = 61 * MiB, Size = 2 * MiB, TableType = PartitionTableType.GPT });
        metadata.Partitions[1].Size = 30 * MiB;

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "partition table", "3 partition(s)");
        AssertProblem(problems, "part_GPT_3", "no such entry");
        AssertProblem(problems, "part_GPT_2", $"end at sector {(NtfsStart + 30 * MiB) / SectorSize - 1}");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_MbrBootCodeAndType_AreChecked_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.MBR);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(440, new byte[4], CancellationToken.None);
        await image.WriteBytesAsync(446 + 16 + 4, new byte[] { 0x83 }, CancellationToken.None);
        await image.WriteBytesAsync(446, new byte[] { 0x00 }, CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "partition table", "disk signature 1234ABCD");
        AssertProblem(problems, "part_MBR_2", "type 0x07");
        AssertProblem(problems, "part_MBR_1", "active");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_MbrBootArea_IsChecked_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.MBR);
        metadata.PartitionTable!.BootArea = Enumerable.Repeat((byte)0x5A, 3000).ToArray();
        metadata.PartitionTable.BootAreaSize = 3000;
        using var image = await CreateImageAsync(metadata);
        Assert.AreEqual(string.Empty, Describe(await VerifyAsync(image, metadata, partial: true)));

        await image.WriteBytesAsync(512 + 2999, new byte[1], CancellationToken.None);

        AssertProblem(await VerifyAsync(image, metadata, partial: true), "partition table", "data before the first partition");
    }

    [TestCase(1, TestName = "MbrBootArea_OneByteOnAReusedDisk")]
    [TestCase(0, TestName = "MbrBootArea_OnlyZerosOnAReusedDisk")]
    public async Task Test_RestoredDiskVerifier_MbrBootArea_ReusedDisk_Async(int used)
    {
        var metadata = CreateMetadata(PartitionTableType.MBR);
        var areaSize = (int)Math.Min(metadata.Partitions!.Min(p => p.StartOffset), 1024 * 1024) - 512;
        metadata.PartitionTable!.BootArea = used == 0 ? null : Enumerable.Repeat((byte)0x5A, used).ToArray();
        metadata.PartitionTable.BootAreaSize = areaSize;
        using var image = await CreateImageAsync(metadata);

        // Old data in the area is found, also after the recorded data
        await image.WriteBytesAsync(512, Enumerable.Repeat((byte)0xEE, areaSize).ToArray(), CancellationToken.None);
        await image.WriteBytesAsync(512, metadata.PartitionTable.BootArea ?? [], CancellationToken.None);
        AssertProblem(await VerifyAsync(image, metadata, partial: true), "partition table", "data before the first partition");

        // Writing the partition table again replaces all of it
        await image.WriteBytesAsync(0, PartitionTableSynthesizer.SynthesizePartitionTable(metadata)!, CancellationToken.None);
        Assert.AreEqual(string.Empty, Describe(await VerifyAsync(image, metadata, partial: true)));
        using var stream = await image.ReadBytesAsync(512, areaSize, CancellationToken.None);
        var restored = new byte[areaSize];
        await stream.ReadExactlyAsync(restored);
        Assert.IsTrue(restored.AsSpan(used).IndexOfAnyExcept((byte)0) < 0, "No old data may be left");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_MissingBootSectors_AreReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart, new byte[SectorSize], CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + 3, Encoding.ASCII.GetBytes("XXXX"), CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "part_GPT_1", "FAT32 boot sector");
        AssertProblem(problems, "part_GPT_2", "NTFS boot sector");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_NtfsBackupBootSectorAndMft_AreCheckedOnlyWhenFull_Async()
    {
        // The parts further into the file system are only restored by a full check
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(NtfsStart + NtfsSize - SectorSize, new byte[SectorSize], CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + MftCluster * 4096, new byte[4], CancellationToken.None);

        var partialProblems = await VerifyAsync(image, metadata, partial: true);
        var fullProblems = await VerifyAsync(image, metadata, partial: false);

        Assert.AreEqual(0, partialProblems.Count, Describe(partialProblems));
        AssertProblem(fullProblems, "part_GPT_2", "an empty sector");
        AssertProblem(fullProblems, "part_GPT_2", "no $MFT record");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_Fat32ReservedArea_IsChecked_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart + SectorSize, new byte[4], CancellationToken.None);
        await image.WriteBytesAsync(FatStart + 32 * SectorSize, new byte[4], CancellationToken.None);
        await image.WriteBytesAsync(FatStart + 6 * SectorSize + 0x20, new byte[] { 0x01 }, CancellationToken.None);

        var partialProblems = await VerifyAsync(image, metadata, partial: true);
        var fullProblems = await VerifyAsync(image, metadata, partial: false);

        AssertProblem(partialProblems, "part_GPT_1", "FSInfo");
        AssertProblem(partialProblems, "part_GPT_1", "media type 0xF8");
        Assert.IsFalse(partialProblems.Any(p => p.Expected.Contains("backup boot sector")), Describe(partialProblems));
        AssertProblem(fullProblems, "part_GPT_1", "a different sector");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_Fat32DirtyFlag_IsNotReported_Async()
    {
        // Linux sets the dirty flag in the state byte of the boot sector while the volume is
        // mounted read-write, and leaves the backup copy alone
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart + 0x41, new byte[] { 0x01 }, CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: false);

        Assert.AreEqual(0, problems.Count, Describe(problems));
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_DifferentBackupBootSectors_DescribeTheSource_Async()
    {
        // Copies that differ were restored as they were backed up, so the problem is in the source
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart + 6 * SectorSize + 0x20, new byte[] { 0x01 }, CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + NtfsSize - SectorSize, new byte[SectorSize], CancellationToken.None);
        await image.WriteBytesAsync(NtfsStart + MftCluster * 4096, new byte[4], CancellationToken.None);

        var problems = await VerifyAsync(image, metadata, partial: false);

        AssertProblem(problems, "part_GPT_1", "a different sector");
        AssertProblem(problems, "part_GPT_2", "an empty sector");
        AssertProblem(problems, "part_GPT_2", "no $MFT record");
        Assert.IsTrue(problems.Where(p => p.Expected.Contains("backup boot sector", StringComparison.Ordinal)).All(p => p.DescribesSource), Describe(problems));
        Assert.IsFalse(problems.Single(p => p.Actual.Contains("$MFT", StringComparison.Ordinal)).DescribesSource, "A missing $MFT record is a fault of the restored disk.");
    }

    [TestCase(0x41, true)]
    [TestCase(0x40, false)]
    [TestCase(0x42, false)]
    public void Test_RestoredDiskVerifier_Fat32BootSectorsMatch_IgnoresOnlyTheStateByte(int offset, bool expected)
    {
        var bootSector = CreateFat32BootSector();
        var backup = (byte[])bootSector.Clone();
        backup[offset] ^= 0x01;

        Assert.AreEqual(expected, RestoredDiskVerifier.Fat32BootSectorsMatch(bootSector, backup));
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_Fat32PastFirstBlock_IsCheckedOnlyWhenFull_Async()
    {
        // With blocks of 4 KiB, the FAT after 32 reserved sectors is not in the first block,
        // which is all a quick check restores, while the FSInfo sector is
        var metadata = CreateMetadata(PartitionTableType.GPT);
        metadata.Filesystems![0].BlockSize = 4096;
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart + 32 * SectorSize, new byte[4], CancellationToken.None);

        var partialProblems = await VerifyAsync(image, metadata, partial: true);
        var fullProblems = await VerifyAsync(image, metadata, partial: false);

        Assert.AreEqual(0, partialProblems.Count, Describe(partialProblems));
        AssertProblem(fullProblems, "part_GPT_1", "media type 0xF8");

        await image.WriteBytesAsync(FatStart + SectorSize, new byte[4], CancellationToken.None);
        AssertProblem(await VerifyAsync(image, metadata, partial: true), "part_GPT_1", "FSInfo");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_Fat32WithoutBlockSize_ChecksOnlyBootSectorWhenPartial_Async()
    {
        // Without the block size, only the boot sector is known to be restored by a quick check
        var metadata = CreateMetadata(PartitionTableType.GPT);
        metadata.Filesystems = null;
        using var image = await CreateImageAsync(metadata);
        await image.WriteBytesAsync(FatStart + SectorSize, new byte[4], CancellationToken.None);
        await image.WriteBytesAsync(FatStart + 32 * SectorSize, new byte[4], CancellationToken.None);

        var partialProblems = await VerifyAsync(image, metadata, partial: true);
        var fullProblems = await VerifyAsync(image, metadata, partial: false);

        Assert.AreEqual(0, partialProblems.Count, Describe(partialProblems));
        AssertProblem(fullProblems, "part_GPT_1", "FSInfo");
        AssertProblem(fullProblems, "part_GPT_1", "media type 0xF8");
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_SmallerDisk_IsReported_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        metadata.Disk!.Size = DiskSize + MiB;

        var problems = await VerifyAsync(image, metadata, partial: true);

        AssertProblem(problems, "disk", $"at least {DiskSize + MiB} bytes");
    }

    [TestCase("geometry.json", true)]
    [TestCase("partition_table_GPT", true)]
    [TestCase("part_GPT_1/partitioninfo.json", true)]
    [TestCase(@"part_GPT_1\fs_NTFS\0000000000000000", true)]
    [TestCase("part_MBR_5/fs_FAT32/0000000000000000", true)]
    [TestCase("part_GPT_1/fs_NTFS/0000000000100000", false)]
    [TestCase("part_GPT_1/fs_Unknown/0000000000000000", true)]
    [TestCase("part_GPT_1", false)]
    [TestCase("other/geometry.json", false)]
    [TestCase("notapartition/fs_NTFS/0000000000000000", false)]
    public void Test_RestoredDiskVerifier_PartialSelection(string path, bool expected)
    {
        Assert.AreEqual(expected, RestoredDiskVerifier.IsNeededForPartialVerification(path));
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_HybridMbr_IsRead_Async([Range(0, 3)] int protectiveEntry)
    {
        // A hybrid MBR also lists some of the GPT partitions, before or after the protective entry
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);
        for (var i = 0; i < 4; i++)
        {
            var entry = new byte[16];
            entry[4] = (byte)(i == protectiveEntry ? 0xEE : 0x0C);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(8), (uint)(1 + i * 8)); // Start sector
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(12), 8); // Number of sectors
            await image.WriteBytesAsync(446 + i * 16, entry, CancellationToken.None);
        }

        var problems = await VerifyAsync(image, metadata, partial: true);
        Assert.AreEqual(0, problems.Count, Describe(problems));

        using var table = await PartitionTableFactory.CreateAsync(image, CancellationToken.None);
        Assert.AreEqual(PartitionTableType.GPT, table!.TableType);
        var partitions = 0;
        await foreach (var _ in table.EnumeratePartitions(CancellationToken.None))
            partitions++;
        Assert.AreEqual(2, partitions, "The GPT partitions are listed");

        // A backup of one partition can have the path from when the disk was read as MBR
        foreach (var (path, warnings) in new[] { ("part_GPT_1", 0), ("part_MBR_1", 1) })
        {
            var messages = new List<string?>();
            using (Library.Logging.Log.StartScope(x => { lock (messages) messages.Add(x.Id); }))
                await foreach (var _ in new DiskSourceEntry(new SourceProvider("diskimage://test", "", []), image, path).Enumerate(CancellationToken.None)) { }
            Assert.AreEqual(warnings, messages.Count(x => x == "PartitionNotFound"), path);
            Assert.AreEqual(1, messages.Count(x => x == "HybridMbrNotKept"), "The backup tells that the hybrid MBR is not kept");
        }

        // The provider fails for such a path, so the backup handles it as a missing source
        await SourceProvider.VerifyPartitionExistsAsync(image, "part_GPT_1", CancellationToken.None);
        await SourceProvider.VerifyPartitionExistsAsync(image, Path.Combine("part_GPT_1", "fs_FAT32"), CancellationToken.None);
        await SourceProvider.VerifyPartitionExistsAsync(image, string.Empty, CancellationToken.None);
        var mismatch = NUnit.Framework.Assert.ThrowsAsync<UserInformationException>(() => SourceProvider.VerifyPartitionExistsAsync(image, "part_MBR_1", CancellationToken.None));
        Assert.AreEqual("DiskSourcePartitionTableMismatch", mismatch!.HelpID);
        var missing = NUnit.Framework.Assert.ThrowsAsync<UserInformationException>(() => SourceProvider.VerifyPartitionExistsAsync(image, "part_GPT_9", CancellationToken.None));
        Assert.AreEqual("DiskSourcePartitionNotFound", missing!.HelpID);
    }

    [Test]
    public async Task Test_RestoredDiskVerifier_ProtectiveMbr_IsNotHybrid_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.GPT);
        using var image = await CreateImageAsync(metadata);

        var messages = new List<string?>();
        using (Library.Logging.Log.StartScope(x => { lock (messages) messages.Add(x.Id); }))
            await foreach (var _ in new DiskSourceEntry(new SourceProvider("diskimage://test", "", []), image, string.Empty).Enumerate(CancellationToken.None)) { }
        Assert.AreEqual(0, messages.Count(x => x == "HybridMbrNotKept"), "A normal protective MBR gives no warning");
    }
}
