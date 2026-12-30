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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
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
    private const int EntriesOffset = 446;

    // The start of the boot sectors written by mkfs.vfat, up to the last byte before the signature that is not zero
    private const string MkfsFat12 =
        "6zyQbWtmcy5mYXQAAgEBAAIAAtAH+AYAIABAAAAAAAAAAAAAgAApeFY0ElRlc3QhICAgICAgRkFUMTIgICAOH75bfKwiwHQLVrQOuwcAzRBe6/Ay5M0WzRnr" +
        "/lRoaXMgaXMgbm90IGEgYm9vdGFibGUgZGlzay4gIFBsZWFzZSBpbnNlcnQgYSBib290YWJsZSBmbG9wcHkgYW5kDQpwcmVzcyBhbnkga2V5IHRvIHRyeSBh" +
        "Z2FpbiAuLi4gDQo=";
    private const string MkfsFat16 =
        "6zyQbWtmcy5mYXQAAgEBAAIAAogT+BQAIABAAAAAAAAAAAAAgAApeFY0ElRlc3QhICAgICAgRkFUMTYgICAOH75bfKwiwHQLVrQOuwcAzRBe6/Ay5M0WzRnr" +
        "/lRoaXMgaXMgbm90IGEgYm9vdGFibGUgZGlzay4gIFBsZWFzZSBpbnNlcnQgYSBib290YWJsZSBmbG9wcHkgYW5kDQpwcmVzcyBhbnkga2V5IHRvIHRyeSBh" +
        "Z2FpbiAuLi4gDQo=";
    private const string MkfsFat32 =
        "61iQbWtmcy5mYXQAAgEgAAIAAAAA+AAAIABAAAAAAACgCQEACwIAAAAAAAACAAAAAQAGAAAAAAAAAAAAAAAAAIAAKXhWNBJUZXN0ISAgICAgIEZBVDMyICAg" +
        "Dh++d3ysIsB0C1a0DrsHAM0QXuvwMuTNFs0Z6/5UaGlzIGlzIG5vdCBhIGJvb3RhYmxlIGRpc2suICBQbGVhc2UgaW5zZXJ0IGEgYm9vdGFibGUgZmxvcHB5" +
        "IGFuZA0KcHJlc3MgYW55IGtleSB0byB0cnkgYWdhaW4gLi4uIA0K";

    private static byte[] Sector(string start = "")
    {
        var sector = new byte[SectorSize];
        Convert.FromBase64String(start).CopyTo(sector, 0);
        sector[510] = 0x55;
        sector[511] = 0xAA;
        return sector;
    }

    private static byte[] NtfsSector(byte bootCode)
    {
        var sector = Sector();
        new byte[] { 0xEB, 0x52, 0x90 }.CopyTo(sector, 0);
        "NTFS    "u8.CopyTo(sector.AsSpan(0x03));
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0B), SectorSize);
        sector[0x0D] = 8;
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(0x28), DiskSize / SectorSize - 1);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(0x30), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(0x38), 2);
        sector[0x40] = 0xF6;
        sector[0x44] = 1;
        sector.AsSpan(0x54..510).Fill(bootCode);
        return sector;
    }

    private static byte[] ExFatSector(byte bootCode)
    {
        var sector = Sector();
        new byte[] { 0xEB, 0x76, 0x90 }.CopyTo(sector, 0);
        "EXFAT   "u8.CopyTo(sector.AsSpan(0x03));
        BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(0x48), DiskSize / SectorSize);
        sector[0x6C] = 9;
        sector[0x6D] = 3;
        sector[0x6E] = 1;
        sector.AsSpan(0x78..510).Fill(bootCode);
        return sector;
    }

    private static byte[] AddEntry(byte[] sector, int index, uint start, uint size, byte status = 0x00, byte type = 0x0C)
    {
        var entry = sector.AsSpan(EntriesOffset + index * 16, 16);
        entry[0] = status;
        entry[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], start);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], size);
        return sector;
    }

    private static async Task WithDiskAsync(byte[] firstSector, Func<ImageFile, Task> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"duplicati-nopartitions-{Guid.NewGuid():N}.img");
        try
        {
            using var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw);
            Assert.That(await disk.InitializeAsync(true, CancellationToken.None), Is.Null);
            disk.ApplyGeometry(DiskSize, SectorSize);
            await disk.WriteBytesAsync(0, firstSector, CancellationToken.None);
            await action(disk);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<List<IPartition>> GetPartitionsAsync(ImageFile disk)
    {
        var partitions = new List<IPartition>();
        var provider = new SourceProvider($"diskimage://{disk.DevicePath}", string.Empty, new Dictionary<string, string?>());
        await foreach (var entry in new DiskSourceEntry(provider, disk, string.Empty).Enumerate(CancellationToken.None))
            if (entry is PartitionSourceEntry partition)
                partitions.Add(partition.Partition);
        return partitions;
    }

    private static Task AssertWholeDiskAsync(byte[] firstSector)
        => WithDiskAsync(firstSector, async disk =>
        {
            var partitions = await GetPartitionsAsync(disk);
            Assert.That(partitions, Has.Count.EqualTo(1));
            Assert.That(partitions[0].PartitionTable.TableType, Is.EqualTo(PartitionTableType.Unknown));
            Assert.That(partitions[0].StartOffset, Is.Zero);
            Assert.That(partitions[0].Size, Is.EqualTo(DiskSize));
        });

    private static async Task<PartitionTableType> DetectAsync(ImageFile disk)
    {
        using var table = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        return table!.TableType;
    }

    [TestCase(MkfsFat12, 0x36)]
    [TestCase(MkfsFat16, 0x36)]
    [TestCase(MkfsFat32, null)]
    public async Task AFatDiskIsBackedUpAsAWholeAsync(string start, int? nameOffset)
    {
        await AssertWholeDiskAsync(Sector(start));

        // The name of FAT12 and FAT16 is informational only
        if (nameOffset is { } offset)
        {
            var unnamed = Sector(start);
            unnamed.AsSpan(offset, 8).Fill((byte)' ');
            await AssertWholeDiskAsync(unnamed);
        }
    }

    [TestCase(0x00)]
    [TestCase(0x20)]
    [TestCase(0xF4)]
    public async Task AnNtfsOrExFatDiskIsBackedUpAsAWholeAsync(byte bootCode)
    {
        await AssertWholeDiskAsync(NtfsSector(bootCode));
        await AssertWholeDiskAsync(ExFatSector(bootCode));
    }

    /// <summary>
    /// Some boot tools copy the FAT header into the MBR of a disk with partitions
    /// </summary>
    [TestCase(MkfsFat16)]
    [TestCase(MkfsFat32)]
    [TestCase("")]
    public Task ValidEntriesAreUsedAsync(string start)
        => WithDiskAsync(AddEntry(AddEntry(Sector(start), 0, 2048, 4096, 0x80), 2, 6144, (uint)(DiskSize / SectorSize) - 6144), async disk =>
        {
            var partitions = await GetPartitionsAsync(disk);
            Assert.That(partitions.Select(x => x.PartitionTable.TableType), Is.All.EqualTo(PartitionTableType.MBR));
            Assert.That(partitions.Select(x => (x.StartOffset, x.Size)), Is.EqualTo(new[]
            {
                (2048L * SectorSize, 4096L * SectorSize),
                (6144L * SectorSize, DiskSize - 6144L * SectorSize)
            }));
        });

    [TestCase(2048u, 4096u, 0x20, 0x0C, TestName = "Invalid status")]
    [TestCase(2048u, 4096u, 0x20, 0x00, TestName = "Invalid status of an unused entry")]
    [TestCase(0u, 4096u, 0x00, 0x0C, TestName = "Starts at the MBR")]
    [TestCase(2048u, 0u, 0x00, 0x0C, TestName = "No size")]
    [TestCase(2048u, 32768u, 0x00, 0x0C, TestName = "Ends after the disk")]
    [TestCase(uint.MaxValue, uint.MaxValue, 0x00, 0x0C, TestName = "Ends after 32 bits")]
    [TestCase(8191u, 100u, 0x00, 0x0C, TestName = "Overlaps another entry")]
    public Task InvalidEntriesAreNotUsedAsync(uint start, uint size, byte status, byte type)
        => AssertWholeDiskAsync(AddEntry(AddEntry(Sector(), 0, 4096, 4096), 1, start, size, status, type));

    [Test]
    public Task AnEmptyMbrStaysAnMbrAsync()
        => WithDiskAsync(Sector(), async disk =>
        {
            Assert.That(await DetectAsync(disk), Is.EqualTo(PartitionTableType.MBR));
            Assert.That(await GetPartitionsAsync(disk), Is.Empty);

            // The name of a filesystem alone does not make it one
            var named = Sector();
            "FAT16   "u8.CopyTo(named.AsSpan(0x36));
            await disk.WriteBytesAsync(0, named, CancellationToken.None);
            Assert.That(await DetectAsync(disk), Is.EqualTo(PartitionTableType.MBR));
        });

    private sealed class LogSink : ILogDestination
    {
        public List<string?> Ids { get; } = [];

        public void WriteMessage(LogEntry entry)
            => Ids.Add(entry.Id);
    }

    [Test]
    public Task AnInvalidPartitionTableIsNotReplacedAsync()
        => WithDiskAsync(AddEntry(Sector(), 0, 2048, uint.MaxValue), disk =>
        {
            var ex = Assert.ThrowsAsync<UserInformationException>(() => PartitionCreator.AllocateAsync(disk, 1024 * 1024, null, PartitionType.Primary, FileSystemType.FAT32, null, null, [], CancellationToken.None));
            Assert.That(ex!.HelpID, Is.EqualTo("DiskRestoreInvalidPartitionTable"));
            return Task.CompletedTask;
        });

    /// <summary>
    /// A disk with a GPT whose header is damaged is only read as an MBR if the protective entry is valid
    /// </summary>
    [TestCase((uint)(DiskSize / SectorSize) - 1, PartitionTableType.MBR)]
    [TestCase(uint.MaxValue, PartitionTableType.Unknown)]
    public Task AProtectiveEntryWithoutAGptIsCheckedAsync(uint size, PartitionTableType expected)
        => WithDiskAsync(AddEntry(Sector(), 0, 1, size, type: 0xEE), async disk =>
            Assert.That(await DetectAsync(disk), Is.EqualTo(expected)));

    [TestCase(MkfsFat32, true, "TargetDiskHasFilesystem")]
    [TestCase("", true, null, TestName = "ANewPartitionTableOnAFilesystemIsReportedAsync(empty MBR)")]
    [TestCase("", false, null, TestName = "ANewPartitionTableOnAFilesystemIsReportedAsync(blank)")]
    public Task ANewPartitionTableOnAFilesystemIsReportedAsync(string start, bool hasSignature, string? expected)
        => WithDiskAsync(hasSignature ? Sector(start) : new byte[SectorSize], async disk =>
        {
            var sink = new LogSink();
            using (Log.StartScope(sink, LogMessageType.Warning))
            {
                var pending = new List<PartitionCreator.AllocatedPartition>();
                for (var i = 0; i < 2; i++)
                    pending.Add(await PartitionCreator.AllocateAsync(disk, 1024 * 1024, null, PartitionType.Primary, FileSystemType.FAT32, null, null, pending, CancellationToken.None));
            }

            Assert.That(sink.Ids, Is.EqualTo(expected == null ? [] : new[] { expected }));
        });
}
