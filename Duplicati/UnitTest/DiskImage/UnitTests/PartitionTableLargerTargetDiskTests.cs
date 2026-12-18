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
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// A whole-disk restore to a disk larger than the backed up disk must put the
/// secondary GPT header in the last sector of the target disk.
/// These tests work on byte arrays only, so they do not need a disk or
/// administrator privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class PartitionTableLargerTargetDiskTests
{
    private const int SectorSize = 512;
    private const long MiB = 1024 * 1024;

    private static GeometryMetadata CreateGptMetadata(long diskSize) => new()
    {
        Disk = new DiskGeometry { SectorSize = SectorSize, Size = diskSize, Sectors = diskSize / SectorSize, TableType = PartitionTableType.GPT },
        PartitionTable = new PartitionTableGeometry { Type = PartitionTableType.GPT, SectorSize = SectorSize, HasProtectiveMbr = true, DiskGuid = Guid.NewGuid() },
        Partitions =
        [
            new PartitionGeometry
            {
                Number = 1,
                Type = PartitionType.Primary,
                FilesystemType = FileSystemType.NTFS,
                StartOffset = MiB,
                Size = 6 * MiB,
                TableType = PartitionTableType.GPT,
                VolumeGuid = Guid.NewGuid()
            }
        ]
    };

    private static long ReadLba(byte[] data, long headerOffset, int field)
        => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((int)headerOffset + field, 8));

    [Test]
    public async Task Test_RestoreToLargerDisk_WritesSecondaryHeaderAtEndOfTarget_Async()
    {
        const long sourceSize = 10 * MiB;
        const long targetSize = 20 * MiB;
        var metadata = CreateGptMetadata(sourceSize);
        using var disk = new MemoryRawDisk((int)targetSize);

        // As the restore does for a whole disk
        var geometry = PartitionTableSynthesizer.ForTargetDisk(metadata, disk.Size);
        var primary = PartitionTableSynthesizer.SynthesizeGPT(geometry);
        await disk.WriteBytesAsync(0, primary, CancellationToken.None);
        await PartitionTableSynthesizer.WriteSecondaryGPTAsync(disk, geometry, primary, CancellationToken.None);

        var lastLba = targetSize / SectorSize - 1;
        Assert.AreEqual(lastLba, ReadLba(disk.Data, SectorSize, 32), "The primary header must point to the last sector of the target disk.");
        Assert.AreEqual(lastLba - 33, ReadLba(disk.Data, SectorSize, 48), "The usable space must reach the secondary partition entries of the target disk.");
        Assert.AreEqual("EFI PART", Encoding.ASCII.GetString(disk.Data, (int)(lastLba * SectorSize), 8), "The secondary header must be in the last sector.");
        Assert.AreEqual(lastLba, ReadLba(disk.Data, lastLba * SectorSize, 24), "The secondary header must point to itself.");
        Assert.AreEqual(0, disk.Data[sourceSize - SectorSize], "Nothing must be written at the end of the source disk size.");
        Assert.AreEqual((uint)lastLba, BinaryPrimitives.ReadUInt32LittleEndian(disk.Data.AsSpan(446 + 12, 4)), "The protective MBR must cover the target disk.");

        // The partitions, the disk GUID and the checksums are unchanged and valid
        var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(primary, SectorSize, CancellationToken.None));
        Assert.AreEqual(metadata.PartitionTable!.DiskGuid, gpt.DiskGuid);
        var partitions = new List<IPartition>();
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
            partitions.Add(partition);
        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(MiB, partitions[0].StartOffset);
        Assert.AreEqual(6 * MiB, partitions[0].Size);

        Assert.AreEqual(sourceSize, metadata.Disk!.Size, "The geometry from the backup must not be changed.");
    }

    [Test]
    public void Test_ForTargetDisk_KeepsGeometry_WhenTargetIsNotLarger_OrNotGpt()
    {
        var gpt = CreateGptMetadata(10 * MiB);
        Assert.AreSame(gpt, PartitionTableSynthesizer.ForTargetDisk(gpt, 10 * MiB));
        Assert.AreSame(gpt, PartitionTableSynthesizer.ForTargetDisk(gpt, 10 * MiB + SectorSize - 1), "A partial sector does not count");

        var mbr = CreateGptMetadata(10 * MiB);
        mbr.PartitionTable!.Type = PartitionTableType.MBR;
        Assert.AreSame(mbr, PartitionTableSynthesizer.ForTargetDisk(mbr, 20 * MiB));
    }

    private sealed class MemoryRawDisk(int size) : IRawDisk
    {
        public byte[] Data { get; } = new byte[size];

        public static string Prefix => string.Empty;
        public string DevicePath => "memory";
        public long Size => Data.Length;
        public int SectorSize => PartitionTableLargerTargetDiskTests.SectorSize;
        public long Sectors => Data.Length / SectorSize;
        public bool IsWriteable => true;

        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(Data, (int)offset, length, false));

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return Task.FromResult(destination.Length);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken)
            => WriteBytesAsync(startSector * SectorSize, data, cancellationToken);

        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken)
            => WriteBytesAsync(offset, data.AsMemory(), cancellationToken);

        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            if (offset + data.Length > Size)
                throw new InvalidOperationException("The requested write would write beyond disk size.");
            data.CopyTo(Data.AsMemory((int)offset));
            return Task.FromResult(data.Length);
        }

        public static async IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void Dispose() { }
    }
}
