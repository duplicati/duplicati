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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.UnitTest.DiskImage.Fat32;
using Duplicati.UnitTest.DiskImage.Ntfs;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests finding and browsing the logical partitions in a backed up extended partition.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class LogicalPartitionReaderTests
{
    private const int SectorSize = 512;
    internal const int BlockSize = 64 * 1024;

    /// <summary>
    /// The distance from a boot record to its partition, as old partitioning tools leave it.
    /// It is not a multiple of the block size, so the blocks of the partition and of the backup do not match.
    /// </summary>
    internal const int Gap = 63 * SectorSize;

    /// <summary>
    /// Serves the blocks of a partition; the last block can be short. Blocks that are not allocated are missing, as in a backup.
    /// </summary>
    internal sealed class MemoryBlockSource(byte[] data, bool[]? allocated = null) : IImageBlockSource
    {
        private readonly HashSet<long> m_available = new();

        public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
        {
            Assert.That(blockAddresses, Has.All.Matches<long>(x => x % BlockSize == 0), "Fetched address must be block aligned");
            m_available.UnionWith(blockAddresses);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
        {
            Assert.That(m_available, Does.Contain(blockAddress), "A block was read before it was fetched");
            return Task.FromResult(blockAddress < data.Length && allocated?[(int)(blockAddress / BlockSize)] != false
                ? data.AsSpan((int)blockAddress, (int)Math.Min(BlockSize, data.Length - blockAddress)).ToArray()
                : null);
        }

        public void Release() => m_available.Clear();
    }

    /// <summary>
    /// Builds an extended partition with an NTFS (5), an unformatted (6) and a FAT32 (7) logical partition.
    /// </summary>
    internal static byte[] BuildExtendedPartition()
    {
        byte[][] volumes = [NtfsImageBrowserTests.BuildVolume(), Enumerable.Repeat((byte)0x5A, 10 * SectorSize).ToArray(), FatImageBrowserTests.BuildVolume()];
        byte[] types = [0x07, 0x83, 0x0C];
        var result = new byte[volumes.Sum(x => Gap + x.Length)];
        var record = 0;
        for (var i = 0; i < volumes.Length; i++)
        {
            var next = record + Gap + volumes[i].Length;
            WriteRecord(result, record, types[i], Gap, volumes[i].Length, i + 1 < volumes.Length ? next : 0, i + 1 < volumes.Length ? Gap + volumes[i + 1].Length : 0);
            volumes[i].CopyTo(result, record + Gap);
            record = next;
        }
        return result;
    }

    internal static void WriteRecord(byte[] data, int record, byte type, int start, int length, int next, int nextLength)
    {
        void Entry(int index, byte entryType, int entryStart, int entryLength)
        {
            var entry = data.AsSpan(record + 446 + index * 16, 16);
            entry[4] = entryType;
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)(entryStart / SectorSize));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)(entryLength / SectorSize));
        }

        Entry(0, type, start, length);
        if (nextLength > 0)
            Entry(1, 0x05, next, nextLength);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(record + 510), 0xAA55);
    }

    private static Task<IReadOnlyList<LogicalPartition>> ReadAsync(byte[] data)
        => LogicalPartitionReader.ReadAsync(new MemoryBlockSource(data), BlockSize, data.Length, CancellationToken.None);

    private static async Task<IImageBrowser> LoadAsync(byte[] data, LogicalPartition partition)
    {
        var slice = new PartitionSliceBlockSource(new MemoryBlockSource(data), BlockSize, [new PartitionRange(partition.Offset, partition.Size)]);
        IImageBrowser browser = partition.FilesystemType == FileSystemType.FAT32 ? new FatImageBrowser(slice, BlockSize) : new NtfsImageBrowser(slice, BlockSize);
        await browser.LoadAsync(CancellationToken.None);
        return browser;
    }

    private static async Task<byte[]> ReadFileAsync(IImageBrowser browser, ImageBrowseEntry entry)
    {
        using var target = new MemoryStream();
        await browser.CopyFileAsync(entry.RecordNumber, target, CancellationToken.None);
        return target.ToArray();
    }

    [Test]
    public async Task Test_LogicalPartitions_AreFoundWithTheirFileSystem_Async()
    {
        var data = BuildExtendedPartition();
        var partitions = await ReadAsync(data);

        Assert.That(partitions.Select(x => x.Number), Is.EqualTo(new[] { 5, 6, 7 }));
        Assert.That(partitions.Select(x => x.FilesystemType), Is.EqualTo(new[] { FileSystemType.NTFS, FileSystemType.Unknown, FileSystemType.FAT32 }));
        Assert.That(partitions[0].Offset, Is.EqualTo(Gap));
        Assert.That(partitions[1].Offset, Is.EqualTo(partitions[0].Offset + partitions[0].Size + Gap));
        Assert.That(partitions[2].Offset + partitions[2].Size, Is.EqualTo(data.Length));
    }

    [Test]
    public async Task Test_LogicalPartitions_FilesAreRead_Async()
    {
        var data = BuildExtendedPartition();
        var partitions = await ReadAsync(data);

        var ntfs = await LoadAsync(data, partitions[0]);
        var docs = (await ntfs.ListFolderAsync(ntfs.RootRecord, CancellationToken.None)).Single(x => x.Name == "Docs");
        var big = await ReadFileAsync(ntfs, (await ntfs.ListFolderAsync(docs.RecordNumber, CancellationToken.None)).Single(x => x.Name == "big.bin"));
        var volume = NtfsImageBrowserTests.BuildVolume();
        Assert.That(big, Is.EqualTo(volume.AsSpan(20 * 4096, 8192).ToArray().Concat(volume.AsSpan(40 * 4096, 10000 - 8192).ToArray())));

        var fat = await LoadAsync(data, partitions[2]);
        var readme = await ReadFileAsync(fat, (await fat.ListFolderAsync(fat.RootRecord, CancellationToken.None)).Single(x => x.Name == "readme.txt"));
        Assert.That(Encoding.ASCII.GetString(readme), Is.EqualTo("hello"));
    }

    [Test]
    public async Task Test_LogicalPartitions_SliceReturnsTheExactBytes_Async()
    {
        var data = new byte[3 * BlockSize + 100];
        new Random(7).NextBytes(data);
        const int offset = 1000;
        const int size = 2 * BlockSize + 500;
        var slice = new PartitionSliceBlockSource(new MemoryBlockSource(data), BlockSize, [new PartitionRange(offset, size)]);
        await slice.FetchAsync([0, BlockSize, 2 * BlockSize, 3 * BlockSize], CancellationToken.None);

        var read = new List<byte>();
        for (var address = 0; address < size; address += BlockSize)
            read.AddRange((await slice.ReadBlockAsync(address, CancellationToken.None))!);
        Assert.That(read, Is.EqualTo(data.AsSpan(offset, size).ToArray()), "The last block ends where the partition ends");
        Assert.That(await slice.ReadBlockAsync(3 * BlockSize, CancellationToken.None), Is.Null, "There is nothing past the end");
    }

    [Test]
    public async Task Test_LogicalPartitions_SliceJoinsRangesInTheirOrder_Async()
    {
        var data = new byte[5 * BlockSize];
        new Random(8).NextBytes(data);
        PartitionRange[] ranges = [new(3 * BlockSize + 512, BlockSize + 1024), new(1000, 300), new(1500, 200), new(BlockSize - 100, 2 * BlockSize)];
        var expected = ranges.SelectMany(x => data.AsSpan((int)x.Offset, (int)x.Length).ToArray()).ToArray();

        var slice = new PartitionSliceBlockSource(new MemoryBlockSource(data), BlockSize, ranges);
        var read = new List<byte>();
        for (var address = 0; address < expected.Length; address += BlockSize)
        {
            await slice.FetchAsync([address], CancellationToken.None);
            read.AddRange((await slice.ReadBlockAsync(address, CancellationToken.None))!);
            slice.Release();
        }
        Assert.That(read, Is.EqualTo(expected));
    }

    [Test]
    [TestCase("signature")]
    [TestCase("loop")]
    [TestCase("next outside")]
    [TestCase("partition outside")]
    public async Task Test_LogicalPartitions_DamagedChainKeepsTheOnesBefore_Async(string damage)
    {
        var data = BuildExtendedPartition();
        var second = (int)(await ReadAsync(data))[1].Offset - Gap;
        switch (damage)
        {
            case "signature":
                data[second + 510] = 0;
                break;
            case "loop":
                WriteRecord(data, second, 0x83, Gap, 10 * SectorSize, 0, SectorSize);
                break;
            case "next outside":
                WriteRecord(data, second, 0x83, Gap, 10 * SectorSize, data.Length, SectorSize);
                break;
            case "partition outside":
                WriteRecord(data, second, 0x83, Gap, data.Length, 0, SectorSize);
                break;
        }

        var partitions = await ReadAsync(data);
        Assert.That(partitions.Select(x => x.Number), Is.EqualTo(damage is "loop" or "next outside" ? new[] { 5, 6 } : new[] { 5 }));
        Assert.That(partitions[0].FilesystemType, Is.EqualTo(FileSystemType.NTFS));
    }
}
