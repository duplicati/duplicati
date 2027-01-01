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
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests that the filesystem of a partition is detected regardless of the partition size.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class FilesystemDetectionTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const int SectorSize = 512;
    private const long PartitionStart = 1024 * 1024;

    /// <summary>
    /// Builds a minimal NTFS boot sector.
    /// </summary>
    private static byte[] NtfsBootSector(long partitionSize)
    {
        var sector = new byte[SectorSize];
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(sector, 0x03);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0B, 2), SectorSize);
        sector[0x0D] = 8; // 4 KiB clusters
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x28, 8), partitionSize / SectorSize - 1);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x30, 8), 4); // $MFT cluster
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x38, 8), 8); // $MFTMirr cluster
        sector[0x40] = unchecked((byte)-10); // 1 KiB MFT records
        sector[0x44] = unchecked((byte)-12); // 4 KiB index blocks
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(510, 2), 0xAA55);
        return sector;
    }

    /// <summary>
    /// Builds a minimal FAT32 boot sector.
    /// </summary>
    private static byte[] Fat32BootSector(long partitionSize)
    {
        const int sectorsPerCluster = 64; // 32 KiB clusters
        var totalSectors = partitionSize / SectorSize;
        var sector = new byte[SectorSize];
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0B, 2), SectorSize);
        sector[0x0D] = sectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0E, 2), 32); // reserved sectors
        sector[0x10] = 2; // number of FATs
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x20, 4), (uint)totalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x24, 4), (uint)(totalSectors / sectorsPerCluster * 4 / SectorSize + 1)); // FAT size
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x2C, 4), 2); // root cluster
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x30, 2), 1); // FSInfo sector
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(sector, 0x52);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(510, 2), 0xAA55);
        return sector;
    }

    private static GeometryMetadata Geometry(PartitionTableType tableType, long partitionSize, PartitionType partitionType = PartitionType.Primary) => new()
    {
        Disk = new DiskGeometry
        {
            SectorSize = SectorSize,
            Size = PartitionStart + partitionSize + GiB,
            Sectors = (PartitionStart + partitionSize + GiB) / SectorSize
        },
        PartitionTable = new PartitionTableGeometry { Type = tableType, SectorSize = SectorSize },
        Partitions =
        [
            new PartitionGeometry
            {
                Number = 1,
                Type = partitionType,
                FilesystemType = FileSystemType.NTFS,
                StartOffset = PartitionStart,
                Size = partitionSize,
                TableType = tableType
            }
        ]
    };

    [TestCase(512)]
    [TestCase(4096)]
    public async Task Test_MBR_IsReadWithAnySectorSize_Async(int sectorSize)
    {
        const uint startLba = 256;
        const uint sectors = 1024;
        var mbr = new byte[512];
        mbr[446 + 4] = 0x07; // NTFS
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 8, 4), startLba);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 12, 4), sectors);
        BinaryPrimitives.WriteUInt16LittleEndian(mbr.AsSpan(510, 2), 0xAA55);

        using var disk = new SparseRawDisk(GiB, new() { [0] = mbr }, sectorSize);
        using var table = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        Assert.AreEqual(PartitionTableType.MBR, table!.TableType);

        var partitions = new List<IPartition>();
        await foreach (var partition in table.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual((long)startLba * sectorSize, partitions[0].StartOffset);
        Assert.AreEqual((long)sectors * sectorSize, partitions[0].Size);

        using var data = await table.GetPartitionTableDataAsync(CancellationToken.None);
        Assert.AreEqual(512, data.Length);
    }

    [TestCase(1L)]
    [TestCase(3L)]
    [TestCase(100L)]
    public async Task Test_GPT_DetectsNtfs_OnLargePartition_Async(long sizeInGiB)
    {
        var size = sizeInGiB * GiB;
        var geometry = Geometry(PartitionTableType.GPT, size);
        using var disk = new SparseRawDisk(geometry.Disk!.Size, new() { [PartitionStart] = NtfsBootSector(size) });

        using var gpt = new GPT(disk);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(geometry), SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(size, partitions[0].Size);
        Assert.AreEqual(FileSystemType.NTFS, partitions[0].FilesystemType, "NTFS should be detected from the boot sector");
    }

    [TestCase(1L)]
    [TestCase(3L)]
    [TestCase(100L)]
    public async Task Test_GPT_DetectsFat32_OnLargePartition_Async(long sizeInGiB)
    {
        // A basic data partition is probed for NTFS first and then for FAT32
        var size = sizeInGiB * GiB;
        var geometry = Geometry(PartitionTableType.GPT, size);
        using var disk = new SparseRawDisk(geometry.Disk!.Size, new() { [PartitionStart] = Fat32BootSector(size) });
        using var gpt = new GPT(disk);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(geometry), SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(FileSystemType.FAT32, partitions[0].FilesystemType, "FAT32 should be detected from the boot sector");
    }

    /// <summary>
    /// Builds a GPT disk with one partition of the given type and boot sector and returns the parsed partition.
    /// </summary>
    private static async Task<IPartition> ParseSinglePartitionAsync(PartitionType partitionType, long size, byte[]? bootSector)
    {
        var geometry = Geometry(PartitionTableType.GPT, size, partitionType);
        var sectors = new Dictionary<long, byte[]>();
        if (bootSector is not null)
            sectors[PartitionStart] = bootSector;
        using var disk = new SparseRawDisk(geometry.Disk!.Size, sectors);
        using var gpt = new GPT(disk);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(geometry), SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(partitionType, partitions[0].Type, "The partition type must not depend on the detected filesystem");
        return partitions[0];
    }

    [Test]
    public async Task Test_GPT_DetectsFat32_OnEfiSystemPartition_Async()
    {
        var size = 100L * 1024 * 1024;
        var partition = await ParseSinglePartitionAsync(PartitionType.EFI, size, Fat32BootSector(size));
        Assert.AreEqual(FileSystemType.FAT32, partition.FilesystemType);
    }

    [Test]
    public async Task Test_GPT_DetectsNtfs_OnRecoveryPartition_Async()
    {
        var size = 1L * GiB;
        var partition = await ParseSinglePartitionAsync(PartitionType.Recovery, size, NtfsBootSector(size));
        Assert.AreEqual(FileSystemType.NTFS, partition.FilesystemType);
    }

    [Test]
    public async Task Test_GPT_EfiAndRecoveryPartitions_OnlyProbeTheirUsualFilesystem_Async()
    {
        var size = 100L * 1024 * 1024;
        Assert.AreEqual(FileSystemType.Unknown, (await ParseSinglePartitionAsync(PartitionType.EFI, size, NtfsBootSector(size))).FilesystemType, "EFI with NTFS");
        Assert.AreEqual(FileSystemType.Unknown, (await ParseSinglePartitionAsync(PartitionType.EFI, size, null)).FilesystemType, "empty EFI");
        Assert.AreEqual(FileSystemType.Unknown, (await ParseSinglePartitionAsync(PartitionType.Recovery, size, Fat32BootSector(size))).FilesystemType, "Recovery with FAT32");
    }

    [TestCase(PartitionType.Primary, false)]
    [TestCase(PartitionType.EFI, true)]
    public async Task Test_Fat32_EfiPartition_RereadsAllocatedBlocks_Async(PartitionType partitionType, bool expectReread)
    {
        // A 100 MiB FAT32 volume (32 KiB clusters, 32 reserved sectors, two FATs of 26 sectors)
        // with one file, written in 2020, in the root directory. Its cluster lies in the third 1 MiB block.
        const long size = 100L * 1024 * 1024;
        const int clusterSize = 32 * 1024;
        const long fatOffset = 32 * SectorSize;
        const long dataOffset = (32 + 2 * 26) * SectorSize;
        const uint fileCluster = 65;
        const int blockSize = 1024 * 1024;
        var writeTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var fat = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(0, 4), 0x0FFFFFF8);
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(4, 4), 0x0FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(2 * 4, 4), 0x0FFFFFFF); // root directory
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)fileCluster * 4, 4), 0x0FFFFFFF);

        var root = new byte[SectorSize];
        Encoding.ASCII.GetBytes("BOOTX64 EFI").CopyTo(root, 0);
        root[0x0B] = 0x20; // archive
        BinaryPrimitives.WriteUInt16LittleEndian(root.AsSpan(0x16, 2), 0); // write time 00:00:00
        BinaryPrimitives.WriteUInt16LittleEndian(root.AsSpan(0x18, 2), (ushort)((2020 - 1980) << 9 | 1 << 5 | 1)); // write date 2020-01-01
        BinaryPrimitives.WriteUInt16LittleEndian(root.AsSpan(0x1A, 2), (ushort)fileCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(0x1C, 4), 4096);

        var geometry = Geometry(PartitionTableType.GPT, size, partitionType);
        using var disk = new SparseRawDisk(geometry.Disk!.Size, new()
        {
            [PartitionStart] = Fat32BootSector(size),
            [PartitionStart + fatOffset] = fat,
            [PartitionStart + dataOffset] = root,
        });
        using var gpt = new GPT(disk);
        Assert.IsTrue(await gpt.ParseAsync(PartitionTableSynthesizer.SynthesizeGPT(geometry), SectorSize, CancellationToken.None));

        IPartition? partition = null;
        await foreach (var p in gpt.EnumeratePartitions(CancellationToken.None))
            partition = p;
        Assert.IsNotNull(partition);
        Assert.AreEqual(FileSystemType.FAT32, partition!.FilesystemType);

        var start = DateTime.UtcNow;
        using var filesystem = new Fat32Filesystem(partition, blockSize);
        var blocks = new List<IFile>();
        await foreach (var block in filesystem.ListFilesAsync(CancellationToken.None))
            blocks.Add(block);

        var fileBlock = (Fat32File)blocks[(int)((dataOffset + (fileCluster - 2) * clusterSize) / blockSize)];
        Assert.AreEqual(2L * blockSize, fileBlock.Address, "The file cluster should be in the third block");
        Assert.IsTrue(fileBlock.IsAllocated);
        if (expectReread)
            Assert.GreaterOrEqual(fileBlock.LastModified!.Value, start, "Allocated EFI blocks must be read on every backup");
        else
            Assert.AreEqual(0, (int)((fileBlock.LastModified!.Value - writeTime).TotalSeconds / 2), "Other FAT32 partitions keep the write time of the files, to the two seconds that FAT32 stores");

        var freeBlock = (Fat32File)blocks[5];
        Assert.IsFalse(freeBlock.IsAllocated, "Free blocks are still skipped");
        Assert.AreEqual(DateTime.UnixEpoch, freeBlock.LastModified);
    }

    // The size is not a multiple of 64 KiB, so each version of the metadata has its own place
    private const long RaidPartitionSize = 100L * 1024 * 1024 + 20 * 1024;

    private const long RaidVersion10Position = RaidPartitionSize - 8 * 1024;
    private const long RaidVersion090Position = RaidPartitionSize - 20 * 1024 - 64 * 1024;

    [TestCase((byte)0x83, 0L, FileSystemType.FAT32)]
    [TestCase((byte)0xFD, 0L, FileSystemType.FAT32)]
    [TestCase((byte)0x0C, 0L, FileSystemType.FAT32)]
    [TestCase((byte)0x0C, 4096L, FileSystemType.Unknown, Description = "Version 1.2, with the type of the old filesystem")]
    [TestCase((byte)0xFD, 4096L, FileSystemType.Unknown, Description = "Version 1.2")]
    [TestCase((byte)0x83, 4096L, FileSystemType.Unknown, Description = "Version 1.2")]
    [TestCase((byte)0xFD, RaidVersion10Position, FileSystemType.Unknown, Description = "Version 1.0")]
    [TestCase((byte)0x0C, RaidVersion10Position, FileSystemType.Unknown, Description = "Version 1.0, with the type of the old filesystem")]
    [TestCase((byte)0xFD, RaidVersion090Position, FileSystemType.Unknown, Description = "Version 0.90")]
    public async Task Test_MBR_Fat32_IsNotDetectedOnARaid_Async(byte typeByte, long metadataPosition, FileSystemType expected)
        => Assert.AreEqual(expected, await DetectMbrFat32Async(typeByte, metadataPosition,
            metadataPosition == RaidVersion090Position ? RaidMetadata090(5, false) : RaidMetadata1(5, metadataPosition, 2048),
            RaidPartitionSize, RaidPartitionSize));

    [Test]
    public async Task Test_MBR_Fat32_IsNotDetectedOnARaidFromABigEndianSystem_Async()
        => Assert.AreEqual(FileSystemType.Unknown, await DetectMbrFat32Async(0xFD, RaidVersion090Position, RaidMetadata090(5, true), RaidPartitionSize, RaidPartitionSize));

    [TestCase(50L * 1024 * 1024, Description = "A place where Linux does not look")]
    [TestCase(RaidVersion10Position, Description = "Version 1.0")]
    [TestCase(RaidVersion090Position, Description = "Version 0.90")]
    public async Task Test_MBR_Fat32_IsDetectedWithOnlyTheRaidSignatureInTheData_Async(long signaturePosition)
        => Assert.AreEqual(FileSystemType.FAT32, await DetectMbrFat32Async(0x0C, signaturePosition, [0xFC, 0x4E, 0x2B, 0xA9], RaidPartitionSize, RaidPartitionSize));

    [Test]
    public async Task Test_MBR_Fat32_IsDetectedWithRaidMetadataOfAnotherPlace_Async()
        => Assert.AreEqual(FileSystemType.FAT32, await DetectMbrFat32Async(0x0C, RaidVersion10Position, RaidMetadata1(5, 4096, 2048), RaidPartitionSize, RaidPartitionSize));

    [TestCase(RaidVersion10Position, false, FileSystemType.FAT32, Description = "Version 1.0, as used for an EFI system partition")]
    [TestCase(RaidVersion090Position, false, FileSystemType.FAT32, Description = "Version 0.90")]
    [TestCase(RaidVersion10Position, true, FileSystemType.Unknown, Description = "Version 1.0, with a filesystem from before the RAID")]
    [TestCase(RaidVersion090Position, true, FileSystemType.Unknown, Description = "Version 0.90, with a filesystem from before the RAID")]
    public async Task Test_MBR_Fat32_IsDetectedOnAMirrorOfTheFilesystem_Async(long metadataPosition, bool filesystemCoversMetadata, FileSystemType expected)
        => Assert.AreEqual(expected, await DetectMbrFat32Async(0xFD, metadataPosition,
            metadataPosition == RaidVersion090Position ? RaidMetadata090(1, false) : RaidMetadata1(1, metadataPosition, 0),
            filesystemCoversMetadata ? RaidPartitionSize : metadataPosition, RaidPartitionSize));

    [Test]
    public async Task Test_MBR_Fat32_IsNotDetectedWhenTheRaidMetadataCannotBeRead_Async()
        => Assert.AreEqual(FileSystemType.Unknown, await DetectMbrFat32Async(0x0C, 0, [], RaidPartitionSize, RaidPartitionSize / 2));

    /// <summary>
    /// Builds the start of RAID metadata version 1, which is little-endian.
    /// </summary>
    private static byte[] RaidMetadata1(uint level, long position, ulong dataOffset)
    {
        var data = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xA92B4EFC);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 1); // major version
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(72), level);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(128), dataOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(144), (ulong)(position / 512)); // the place of the metadata
        return data;
    }

    /// <summary>
    /// Builds the start of RAID metadata version 0.90, which has the byte order of the system that wrote it.
    /// </summary>
    private static byte[] RaidMetadata090(uint level, bool bigEndian)
    {
        var data = new byte[256];
        void Write(int position, uint value)
        {
            if (bigEndian)
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(position), value);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(position), value);
        }

        Write(0, 0xA92B4EFC);
        Write(4, 0); // major version
        Write(8, 90); // minor version
        Write(28, level);
        return data;
    }

    private static async Task<FileSystemType> DetectMbrFat32Async(byte typeByte, long metadataPosition, byte[] metadata, long filesystemSize, long readableSize)
    {
        var sectors = new Dictionary<long, byte[]> { [PartitionStart] = Fat32BootSector(filesystemSize) };
        if (metadataPosition > 0)
            sectors[PartitionStart + metadataPosition] = metadata;

        var table = PartitionTableSynthesizer.SynthesizeMBR(Geometry(PartitionTableType.MBR, RaidPartitionSize));
        table[446 + 4] = typeByte;
        using var disk = new SparseRawDisk(PartitionStart + readableSize, sectors);
        using var mbr = new MBR(disk);
        Assert.IsTrue(await mbr.ParseAsync(table, SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        return partitions[0].FilesystemType;
    }

    [TestCase(1L)]
    [TestCase(3L)]
    [TestCase(100L)]
    public async Task Test_MBR_DetectsNtfs_OnLargePartition_Async(long sizeInGiB)
    {
        var size = sizeInGiB * GiB;
        var geometry = Geometry(PartitionTableType.MBR, size);
        using var disk = new SparseRawDisk(geometry.Disk!.Size, new() { [PartitionStart] = NtfsBootSector(size) });

        using var mbr = new MBR(disk);
        Assert.IsTrue(await mbr.ParseAsync(PartitionTableSynthesizer.SynthesizeMBR(geometry), SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(FileSystemType.NTFS, partitions[0].FilesystemType, "NTFS should be detected from the boot sector");
    }

    // An extended partition can start where a FAT32 partition was before
    [TestCase((byte)0x05, true, FileSystemType.Unknown)]
    [TestCase((byte)0x0F, true, FileSystemType.Unknown)]
    [TestCase((byte)0x85, true, FileSystemType.Unknown)]
    // Tools and cameras also use the FAT32 types for FAT16
    [TestCase((byte)0x0B, false, FileSystemType.Unknown)]
    [TestCase((byte)0x0C, false, FileSystemType.Unknown)]
    [TestCase((byte)0x0B, true, FileSystemType.FAT32)]
    [TestCase((byte)0x0C, true, FileSystemType.FAT32)]
    [TestCase((byte)0x83, true, FileSystemType.FAT32)]
    [TestCase((byte)0x0E, false, FileSystemType.FAT16)]
    public async Task Test_MBR_Fat32_NeedsABootSectorAndAPartition_Async(byte typeByte, bool hasFat32BootSector, FileSystemType expected)
    {
        const long size = 100L * 1024 * 1024;
        var bootSector = Fat32BootSector(size);
        if (!hasFat32BootSector)
        {
            bootSector.AsSpan(0x52, 8).Clear();
            Encoding.ASCII.GetBytes("FAT16   ").CopyTo(bootSector, 0x36);
        }

        var table = PartitionTableSynthesizer.SynthesizeMBR(Geometry(PartitionTableType.MBR, size));
        table[446 + 4] = typeByte;
        using var disk = new SparseRawDisk(PartitionStart + size + GiB, new() { [PartitionStart] = bootSector });
        using var mbr = new MBR(disk);
        Assert.IsTrue(await mbr.ParseAsync(table, SectorSize, CancellationToken.None));

        var partitions = new List<IPartition>();
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);

        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(expected, partitions[0].FilesystemType);
    }

    /// <summary>
    /// A read-only disk of the given size that is zero except for the given sectors.
    /// Like the platform disks, a read allocates a buffer of the requested length;
    /// reads larger than 1 MiB are rejected, as detection must not read the whole partition.
    /// </summary>
    private sealed class SparseRawDisk(long size, Dictionary<long, byte[]> sectors, int sectorSize = FilesystemDetectionTests.SectorSize) : IRawDisk
    {
        private const int MaxReadLength = 1024 * 1024;

        public static string Prefix => "sparse";
        public string DevicePath => "sparse";
        public long Size => size;
        public int SectorSize => sectorSize;
        public long Sectors => size / SectorSize;
        public bool IsWriteable => false;

        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public async Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
        {
            var buffer = new byte[length];
            var read = await ReadBytesAsync(offset, buffer, cancellationToken);
            return new MemoryStream(buffer, 0, read);
        }

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (destination.Length > MaxReadLength)
                throw new InvalidOperationException($"Unexpected read of {destination.Length} bytes");
            if (offset + destination.Length > size)
                throw new InvalidOperationException("Read beyond the end of the disk");

            destination.Span.Clear();
            foreach (var (sectorOffset, data) in sectors)
            {
                var start = Math.Max(offset, sectorOffset);
                var end = Math.Min(offset + destination.Length, sectorOffset + data.Length);
                if (start < end)
                    data.AsSpan((int)(start - sectorOffset), (int)(end - start)).CopyTo(destination.Span[(int)(start - offset)..]);
            }
            return Task.FromResult(destination.Length);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();

        public static async IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void Dispose() { }
    }
}
