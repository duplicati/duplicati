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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests that the content of Linux swap partitions is skipped, and that everything else is read.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class SwapFilesystemTests
{
    private const int MiB = 1024 * 1024;
    private const int PartitionStart = MiB;
    private const int SwapSize = 16 * MiB;

    /// <summary>The fill of the swapped memory.</summary>
    private const byte Junk = 0xA5;

    /// <summary>
    /// Makes a swap area that is filled with junk, with the same header as mkswap.
    /// </summary>
    internal static byte[] CreateSwap(int pageSize = 4096, int space = SwapSize)
    {
        var data = new byte[space];
        Array.Fill(data, Junk);
        data.AsSpan(0, pageSize).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1024), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1028), (uint)(SwapSize / pageSize - 1));
        "SWAPSPACE2"u8.CopyTo(data.AsSpan(pageSize - 10));
        return data;
    }

    private static BasePartition CreatePartition(IRawDisk disk, long size, PartitionType type = PartitionType.LinuxSwap, byte? mbrTypeByte = null) => new()
    {
        PartitionNumber = 1,
        Type = type,
        PartitionTable = new UnknownPartitionTable(disk),
        StartOffset = PartitionStart,
        Size = size,
        FilesystemType = FileSystemType.Unknown,
        RawDisk = disk,
        MbrTypeByte = mbrTypeByte
    };

    private static MemoryRawDisk CreateDisk(byte[] partition, byte[]? table = null)
    {
        var data = new byte[PartitionStart + partition.Length + MiB];
        table?.CopyTo(data, 0);
        partition.CopyTo(data, PartitionStart);
        return new MemoryRawDisk(data);
    }

    /// <summary>
    /// Reads all blocks of a filesystem.
    /// </summary>
    private static async Task<(byte[] Content, List<bool> Allocated)> ReadAsync(IFilesystem filesystem)
    {
        using var content = new MemoryStream();
        var allocated = new List<bool>();
        await foreach (var file in filesystem.ListFilesAsync(CancellationToken.None))
        {
            Assert.AreEqual(content.Length, file.Address);
            allocated.Add(((RawBlockFile)file).IsAllocated);
            Assert.AreEqual(allocated[^1], file.LastModified > DateTime.UnixEpoch, "Only skipped blocks are treated as unchanged");
            await using var stream = await filesystem.OpenReadStreamAsync(file, CancellationToken.None);
            await stream.CopyToAsync(content);
        }
        return (content.ToArray(), allocated);
    }

    [TestCase(4096)]
    [TestCase(8192)]
    [TestCase(16384)]
    [TestCase(32768)]
    [TestCase(65536)]
    public async Task OnlyTheHeaderIsReadAsync(int pageSize)
    {
        var data = CreateSwap(pageSize);
        using var disk = CreateDisk(data);
        using var filesystem = await SwapFilesystem.TryCreateAsync(CreatePartition(disk, data.Length), CancellationToken.None);
        Assert.IsNotNull(filesystem);
        Assert.AreEqual(FileSystemType.Unknown, filesystem!.Type, "The paths in the backup stay the same");
        Assert.IsInstanceOf<UnkownFilesystemMetadata>(await filesystem.GetFilesystemMetadataAsync(CancellationToken.None));

        disk.ReadRanges.Clear();
        var (content, allocated) = await ReadAsync(filesystem);
        Assert.AreEqual(data.Length, content.Length);
        Assert.AreEqual(1, allocated.Count(x => x));
        Assert.IsTrue(content.AsSpan(0, MiB).SequenceEqual(data.AsSpan(0, MiB)), "The header is kept");
        Assert.IsFalse(content.AsSpan(MiB).ContainsAnyExcept((byte)0), "The swapped memory is not kept");
        Assert.IsTrue(disk.ReadRanges.All(x => x.Offset + x.Length <= PartitionStart + MiB), "The swapped memory is not read from the disk");
    }

    [TestCase(3 * MiB)]
    [TestCase(4096)]
    [TestCase(MiB + 512)]
    public async Task SpaceAfterTheSwapAreaIsReadAsync(int extra)
    {
        var data = CreateSwap(space: SwapSize + extra);
        using var disk = CreateDisk(data);
        using var filesystem = await SwapFilesystem.TryCreateAsync(CreatePartition(disk, data.Length), CancellationToken.None);
        var (content, allocated) = await ReadAsync(filesystem!);
        Assert.IsTrue(content.AsSpan(SwapSize).SequenceEqual(data.AsSpan(SwapSize)), "The header tells nothing about this space");
        Assert.IsTrue(allocated.Skip(1).Take(SwapSize / MiB - 1).All(x => !x));
    }

    /// <summary>
    /// The changes that make a swap partition one that must be read.
    /// </summary>
    private static readonly Dictionary<string, Action<byte[]>> Changes = new()
    {
        ["Hibernated"] = x => "S1SUSPEND\0"u8.CopyTo(x.AsSpan(4086)),
        ["HibernatedUserSpace"] = x => "ULSUSPEND\0"u8.CopyTo(x.AsSpan(4086)),
        ["NoSignature"] = x => x.AsSpan(4086, 10).Clear(),
        ["OldVersion"] = x => "SWAP-SPACE"u8.CopyTo(x.AsSpan(4086)),
        ["UnknownVersion"] = x => x[1024] = 2,
        ["NoPages"] = x => x.AsSpan(1028, 4).Clear(),
        ["LargerThanThePartition"] = x => BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(1028), SwapSize / 4096),
        ["BootArea"] = x => x[1023] = 1,
        ["Lvm"] = x => "LABELONE"u8.CopyTo(x.AsSpan(512)),
        ["Luks"] = x => "LUKS"u8.CopyTo(x),
        ["Raid"] = x => BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(4096), 0xA92B4EFC),
        ["Bcache"] = x => new byte[] { 0xC6, 0x85, 0x73, 0xF6 }.CopyTo(x, 4096 + 24),
        ["Zfs"] = x => new byte[] { 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 }.CopyTo(x, 16384),
        ["Btrfs"] = x => "_BHRfS_M"u8.CopyTo(x.AsSpan(0x10040))
    };

    private static IEnumerable<string> ChangeNames => Changes.Keys;

    [TestCaseSource(nameof(ChangeNames))]
    public async Task OtherContentIsNotSkippedAsync(string change)
    {
        var data = CreateSwap();
        Changes[change](data);
        using var disk = CreateDisk(data);

        var messages = new List<LogEntry>();
        using (Log.StartScope(messages.Add))
            Assert.IsNull(await SwapFilesystem.TryCreateAsync(CreatePartition(disk, data.Length), CancellationToken.None));
        Assert.AreEqual(1, messages.Count(x => x.Id == "SwapNotSkipped"));
    }

    [TestCase(PartitionType.LinuxSwap, null, true)]
    [TestCase(PartitionType.Unknown, (byte)0x82, true)]
    [TestCase(PartitionType.LinuxFilesystem, null, false)]
    [TestCase(PartitionType.LinuxLVM, null, false)]
    [TestCase(PartitionType.Unknown, (byte)0x83, false)]
    public async Task OnlySwapPartitionsAreSkippedAsync(PartitionType type, byte? mbrTypeByte, bool expected)
    {
        var data = CreateSwap();
        using var disk = CreateDisk(data);
        using var filesystem = await SwapFilesystem.TryCreateAsync(CreatePartition(disk, data.Length, type, mbrTypeByte), CancellationToken.None);
        Assert.AreEqual(expected, filesystem != null);
    }

    [Test]
    public async Task SmallPartitionIsReadAsync()
    {
        using var disk = CreateDisk(new byte[8192]);
        Assert.IsNull(await SwapFilesystem.TryCreateAsync(CreatePartition(disk, 8192), CancellationToken.None));
    }

    [TestCase(PartitionTableType.GPT, false)]
    [TestCase(PartitionTableType.MBR, false)]
    [TestCase(PartitionTableType.GPT, true)]
    [TestCase(PartitionTableType.MBR, true)]
    public async Task PartitionTableSelectsTheSwapPartitionAsync(PartitionTableType tableType, bool treatAsUnknown)
    {
        var data = CreateSwap();
        var diskSize = PartitionStart + data.Length + MiB;
        var table = PartitionTableSynthesizer.SynthesizePartitionTable(new GeometryMetadata
        {
            Disk = new DiskGeometry { SectorSize = 512, Size = diskSize, Sectors = diskSize / 512 },
            PartitionTable = new PartitionTableGeometry { Type = tableType, SectorSize = 512 },
            Partitions =
            [
                new PartitionGeometry
                {
                    Number = 1,
                    Type = tableType == PartitionTableType.GPT ? PartitionType.LinuxSwap : PartitionType.Unknown,
                    FilesystemType = FileSystemType.Unknown,
                    StartOffset = PartitionStart,
                    Size = data.Length,
                    TableType = tableType,
                    MbrTypeByte = tableType == PartitionTableType.MBR ? 0x82 : null
                }
            ]
        })!;

        using var disk = CreateDisk(data, table);
        using var parsed = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        var partition = (await parsed!.EnumeratePartitions(CancellationToken.None).ToListAsync()).Single();

        var entries = await new PartitionSourceEntry("root", partition, treatAsUnknown, false, null, false).Enumerate(CancellationToken.None).ToListAsync();
        var filesystem = entries.OfType<FilesystemSourceEntry>().Single();
        Assert.AreEqual("fs_Unknown", Path.GetFileName(Path.TrimEndingDirectorySeparator(filesystem.Path)));
        Assert.AreEqual(!treatAsUnknown, filesystem.Filesystem is SwapFilesystem);
    }

    [TestCase(4096)]
    [TestCase(65536)]
    public async Task HeaderFromMkswapIsUsedAsync(int pageSize)
    {
        var tool = new[] { "/usr/sbin/mkswap", "/sbin/mkswap" }.FirstOrDefault(File.Exists);
        if (!OperatingSystem.IsLinux() || tool == null)
            Assert.Ignore("The test needs mkswap");

        var path = Path.Combine(Path.GetTempPath(), "duplicati-swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var junk = new byte[SwapSize];
            Array.Fill(junk, Junk);
            await File.WriteAllBytesAsync(path, junk);
            var info = new ProcessStartInfo(tool!) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-p", pageSize.ToString(), "-L", "test", path })
                info.ArgumentList.Add(arg);
            using (var process = Process.Start(info)!)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.AreEqual(0, process.ExitCode, await output + error);
            }

            var data = await File.ReadAllBytesAsync(path);
            using var disk = CreateDisk(data);
            using var filesystem = await SwapFilesystem.TryCreateAsync(CreatePartition(disk, data.Length), CancellationToken.None);
            Assert.IsNotNull(filesystem);
            var (content, allocated) = await ReadAsync(filesystem!);
            Assert.AreEqual(1, allocated.Count(x => x));
            Assert.IsTrue(content.AsSpan(0, MiB).SequenceEqual(data.AsSpan(0, MiB)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A disk in memory that records what was read.
    /// </summary>
    internal sealed class MemoryRawDisk(byte[] content) : IRawDisk
    {
        public List<(long Offset, int Length)> ReadRanges { get; } = [];

        public static string Prefix => "memory";
        public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
            => AsyncEnumerable.Empty<PhysicalDriveInfo>();

        public string DevicePath => "memory";
        public long Size => content.Length;
        public int SectorSize => 512;
        public long Sectors => Size / SectorSize;
        public bool IsWriteable => false;

        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
        {
            ReadRanges.Add((offset, length));
            return Task.FromResult<Stream>(new MemoryStream(content, (int)offset, (int)Math.Min(length, content.Length - offset), false));
        }

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            var length = (int)Math.Min(destination.Length, content.Length - offset);
            ReadRanges.Add((offset, length));
            content.AsMemory((int)offset, length).CopyTo(destination);
            return Task.FromResult(length);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
