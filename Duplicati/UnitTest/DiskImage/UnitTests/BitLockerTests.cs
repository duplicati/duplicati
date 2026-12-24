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
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests that partitions encrypted with BitLocker are recognized and reported.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class BitLockerTests
{
    private const int SectorSize = 512;
    private const int MiB = 1024 * 1024;

    /// <summary>
    /// A size that is large enough for FAT32 with small clusters.
    /// </summary>
    private const int PartitionSize = 34 * MiB;

    /// <summary>
    /// The start of the partitions on the disk.
    /// </summary>
    private static readonly int[] PartitionStarts = [MiB, MiB + PartitionSize];

    private static byte[] BootSector(string oemId)
    {
        var sector = new byte[SectorSize];
        Encoding.ASCII.GetBytes(oemId).CopyTo(sector, 0x03);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0B, 2), SectorSize);
        sector[0x0D] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(510, 2), 0xAA55);
        return sector;
    }

    /// <summary>
    /// The header of an encrypted fixed drive.
    /// </summary>
    private static byte[] BitLockerSector() => BootSector("-FVE-FS-");

    private static byte[] NtfsSector()
    {
        var sector = BootSector("NTFS    ");
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x28, 8), PartitionSize / SectorSize - 1);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x30, 8), 4);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x38, 8), 8);
        sector[0x40] = unchecked((byte)-10);
        sector[0x44] = unchecked((byte)-12);
        return sector;
    }

    /// <summary>
    /// A FAT32 boot sector as made by Windows, optionally with the BitLocker To Go identifier.
    /// </summary>
    private static byte[] Fat32Sector(string? bitLockerIdentifier = null)
    {
        const int totalSectors = PartitionSize / SectorSize;
        var sector = BootSector("MSWIN4.1");
        sector[0x0D] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0E, 2), 32);
        sector[0x10] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x20, 4), totalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x24, 4), totalSectors * 4 / SectorSize + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x2C, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x30, 2), 1);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(sector, 0x52);
        if (bitLockerIdentifier != null)
            new Guid(bitLockerIdentifier).ToByteArray().CopyTo(sector, 0x1A8);
        return sector;
    }

    /// <summary>
    /// Builds a disk with one partition for each boot sector.
    /// </summary>
    private static MemoryRawDisk CreateDisk(PartitionTableType tableType, FileSystemType filesystemType, params byte[][] bootSectors)
    {
        var data = new byte[MiB + PartitionStarts.Length * PartitionSize + MiB];
        var geometry = new GeometryMetadata
        {
            Disk = new DiskGeometry { SectorSize = SectorSize, Size = data.Length, Sectors = data.Length / SectorSize },
            PartitionTable = new PartitionTableGeometry { Type = tableType, SectorSize = SectorSize },
            Partitions = bootSectors.Select((_, i) => new PartitionGeometry
            {
                Number = i + 1,
                Type = PartitionType.Primary,
                FilesystemType = filesystemType,
                StartOffset = PartitionStarts[i],
                Size = PartitionSize,
                TableType = tableType
            }).ToList()
        };

        PartitionTableSynthesizer.SynthesizePartitionTable(geometry)!.CopyTo(data, 0);
        for (var i = 0; i < bootSectors.Length; i++)
            bootSectors[i].CopyTo(data, PartitionStarts[i]);
        return new MemoryRawDisk(data);
    }

    private static async Task<List<IPartition>> GetPartitionsAsync(IRawDisk disk)
    {
        using var table = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        return await table!.EnumeratePartitions(CancellationToken.None).ToListAsync();
    }

    /// <summary>
    /// Enumerates the disk like a backup does and returns the messages about BitLocker.
    /// </summary>
    private static async Task<List<LogEntry>> GetMessagesAsync(IRawDisk disk, string subpath = "", bool report = true, Func<ISourceProviderEntry, bool>? recurse = null)
    {
        var messages = new List<LogEntry>();
        using (Log.StartScope(e => { lock (messages) messages.Add(e); }))
        {
            // The content is read as raw blocks, as the disk has no real filesystems
            var entry = new DiskSourceEntry(new SourceProvider("diskimage://test", "", []), disk, subpath, report);
            await foreach (var child in entry.Enumerate(CancellationToken.None))
                if (child is PartitionSourceEntry && (recurse == null || recurse(child)))
                    await foreach (var _ in child.Enumerate(CancellationToken.None)) { }
        }

        return messages.Where(x => x.Id?.StartsWith("BitLocker", StringComparison.Ordinal) == true).ToList();
    }

    private static string Text(LogEntry entry) => string.Format(entry.Message, entry.Arguments ?? []);

    [TestCase(PartitionTableType.GPT)]
    [TestCase(PartitionTableType.MBR)]
    public async Task EncryptedPartitionIsReportedOnceAsync(PartitionTableType tableType)
    {
        using var disk = CreateDisk(tableType, FileSystemType.NTFS, NtfsSector(), BitLockerSector());

        var partitions = await GetPartitionsAsync(disk);
        Assert.AreEqual(FileSystemType.NTFS, partitions[0].FilesystemType);
        Assert.AreEqual(FileSystemType.Unknown, partitions[1].FilesystemType);

        var messages = await GetMessagesAsync(disk);
        Assert.AreEqual(1, messages.Count, "Only the encrypted partition is reported, and only once");
        Assert.AreEqual("BitLockerEncrypted", messages[0].Id);
        Assert.AreEqual(LogMessageType.Warning, messages[0].Level);
        StringAssert.Contains("Partition 2", Text(messages[0]));
        StringAssert.Contains("recovery key", Text(messages[0]));
    }

    [TestCase(PartitionTableType.GPT, "4967d63b-2e29-4ad8-8399-f6a339e3d001")]
    [TestCase(PartitionTableType.MBR, "4967d63b-2e29-4ad8-8399-f6a339e3d001")]
    [TestCase(PartitionTableType.GPT, "92a84d3b-dd80-4d0e-9e4e-b1e3284eaed8")]
    [TestCase(PartitionTableType.MBR, "92a84d3b-dd80-4d0e-9e4e-b1e3284eaed8")]
    public async Task EncryptedRemovableDriveIsNotReadAsFat32Async(PartitionTableType tableType, string identifier)
    {
        using var disk = CreateDisk(tableType, FileSystemType.FAT32, Fat32Sector(), Fat32Sector(identifier));

        var partitions = await GetPartitionsAsync(disk);
        Assert.AreEqual(FileSystemType.FAT32, partitions[0].FilesystemType, "A normal FAT32 volume is still detected");
        Assert.AreEqual(FileSystemType.Unknown, partitions[1].FilesystemType, "All of the encrypted partition must be read");

        var messages = await GetMessagesAsync(disk);
        Assert.AreEqual(1, messages.Count);
        StringAssert.Contains("Partition 2", Text(messages[0]));
    }

    [Test]
    public async Task OnlyPartitionsInTheBackupAreReportedAsync()
    {
        using var disk = CreateDisk(PartitionTableType.GPT, FileSystemType.NTFS, NtfsSector(), BitLockerSector());

        Assert.AreEqual(0, (await GetMessagesAsync(disk, subpath: "part_GPT_1")).Count, "Another partition was selected");
        Assert.AreEqual(1, (await GetMessagesAsync(disk, subpath: "part_GPT_2")).Count);
        Assert.AreEqual(0, (await GetMessagesAsync(disk, recurse: x => !x.Path.Contains("part_GPT_2"))).Count, "The partition was excluded");
        Assert.AreEqual(0, (await GetMessagesAsync(disk, report: false)).Count, "Browsing the disk gives no warning");
    }

    [Test]
    public async Task UnlockedVolumeInSnapshotIsNotAWarningAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        // The stored data is encrypted, but the snapshot of the unlocked volume is not
        var disk = CreateDisk(PartitionTableType.GPT, FileSystemType.NTFS, BitLockerSector(), BitLockerSector());
        var volume = new byte[PartitionSize];
        NtfsSector().CopyTo(volume, 0);
        using var vssDisk = new VssDiskWrapper(disk, [(PartitionStarts[0], PartitionStarts[0] + PartitionSize, new MemorySnapshotHandle(volume))]);

        var partitions = await GetPartitionsAsync(vssDisk);
        Assert.AreEqual(FileSystemType.NTFS, partitions[0].FilesystemType);
        Assert.AreEqual(FileSystemType.Unknown, partitions[1].FilesystemType);

        var messages = await GetMessagesAsync(vssDisk);
        Assert.AreEqual(2, messages.Count);
        Assert.AreEqual("BitLockerDecrypted", messages[0].Id);
        Assert.AreEqual(LogMessageType.Information, messages[0].Level);
        Assert.AreEqual("BitLockerEncrypted", messages[1].Id, "The locked volume has no snapshot");
    }

    private sealed class MemorySnapshotHandle(byte[] data) : VssDiskWrapper.ISnapshotHandle
    {
        private long m_position;

        public bool Seek(long offset)
        {
            m_position = offset;
            return true;
        }

        public bool Read(IntPtr buffer, uint length, out uint bytesRead)
        {
            bytesRead = (uint)Math.Min(length, Math.Max(0, data.Length - m_position));
            Marshal.Copy(data, (int)m_position, buffer, (int)bytesRead);
            return true;
        }

        public int GetLastError() => 0;
        public void Dispose() { }
    }

    private sealed class MemoryRawDisk(byte[] data) : IRawDisk
    {
        public static string Prefix => "memory";
        public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
            => AsyncEnumerable.Empty<PhysicalDriveInfo>();

        public string DevicePath => "memory";
        public long Size => data.Length;
        public int SectorSize => BitLockerTests.SectorSize;
        public long Sectors => data.Length / SectorSize;
        public bool IsWriteable => false;

        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(data, (int)offset, (int)Math.Min(length, data.Length - offset), writable: false));

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            var count = (int)Math.Min(destination.Length, data.Length - offset);
            data.AsSpan((int)offset, count).CopyTo(destination.Span);
            return Task.FromResult(count);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
