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
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.SourceProvider.DiskImage.SourceItems;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.Fat32;

/// <summary>
/// Tests that a filesystem-parsed incremental backup of a FAT32 partition picks up the
/// changes that the newest timestamp in a block does not show.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class Fat32ChangeDetectionTests
{
    private const int MiB = 1024 * 1024;
    private const int ClusterSize = 32 * 1024;
    private const int FatSectors = 800;
    private const int DataStart = (32 + 2 * FatSectors) * 512;
    private const long PartitionStart = MiB;
    private const int PartitionSize = 100 * MiB;

    // The first block holds the FAT and is always read, so the directory and the files are in later blocks
    private static readonly uint BootDirectory = ClusterAt(5);
    private static readonly uint Loader = ClusterAt(10);
    private static readonly uint OtherFile = ClusterAt(10) + 20;
    private static readonly uint NewLoader = ClusterAt(20);
    private static readonly uint BoundaryFile = ClusterAt(30);

    // The data area is not aligned to the cluster size, so this cluster starts half a cluster before the block
    private static uint ClusterAt(int mebibyte) => (uint)(2 + (mebibyte * MiB - DataStart) / ClusterSize);

    /// <summary>
    /// Builds the content of a FAT32 partition.
    /// </summary>
    private sealed class Fat32Image
    {
        public byte[] Data { get; } = new byte[PartitionSize];

        public Fat32Image()
        {
            var sector = Data.AsSpan(0, 512);
            BinaryPrimitives.WriteUInt16LittleEndian(sector[0x0B..], 512);
            sector[0x0D] = ClusterSize / 512;
            BinaryPrimitives.WriteUInt16LittleEndian(sector[0x0E..], 32); // reserved sectors
            sector[0x10] = 2; // number of FATs
            BinaryPrimitives.WriteUInt32LittleEndian(sector[0x20..], PartitionSize / 512);
            BinaryPrimitives.WriteUInt32LittleEndian(sector[0x24..], FatSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(sector[0x2C..], 2); // root cluster
            BinaryPrimitives.WriteUInt16LittleEndian(sector[0x30..], 1); // FSInfo sector
            Encoding.ASCII.GetBytes("FAT32   ").CopyTo(sector[0x52..]);
            BinaryPrimitives.WriteUInt16LittleEndian(sector[510..], 0xAA55);
            SetFat(0, 0x0FFFFFF8);
            SetFat(1, 0x0FFFFFFF);
        }

        private void SetFat(uint cluster, uint value)
        {
            for (var fat = 0; fat < 2; fat++)
                BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan((32 + fat * FatSectors) * 512 + (int)cluster * 4), value);
        }

        public static int Offset(uint cluster) => DataStart + (int)(cluster - 2) * ClusterSize;

        public void Allocate(uint start, int clusters, byte content = 0)
        {
            for (uint i = 0; i < clusters; i++)
                SetFat(start + i, i == clusters - 1 ? 0x0FFFFFFF : start + i + 1);
            Data.AsSpan(Offset(start), clusters * ClusterSize).Fill(content);
        }

        public void Free(uint start, int clusters)
        {
            for (uint i = 0; i < clusters; i++)
                SetFat(start + i, 0);
        }

        public void WriteEntry(uint directory, int slot, string name, bool isDirectory, uint cluster, int size, DateTime modified)
        {
            var entry = Data.AsSpan(Offset(directory) + slot * 32, 32);
            Encoding.ASCII.GetBytes(name.PadRight(11)).CopyTo(entry);
            entry[0x0B] = (byte)(isDirectory ? 0x10 : 0x20);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[0x14..], (ushort)(cluster >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(entry[0x18..], (ushort)(((modified.Year - 1980) << 9) | (modified.Month << 5) | modified.Day));
            BinaryPrimitives.WriteUInt16LittleEndian(entry[0x1A..], (ushort)cluster);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[0x1C..], (uint)size);
        }
    }

    /// <summary>
    /// Builds a partition with \EFI\BOOT\BOOTX64.EFI and a newer file next to it in the same block.
    /// </summary>
    private static Fat32Image CreatePartition()
    {
        var image = new Fat32Image();
        image.Allocate(2, 1);
        image.Allocate(3, 1);
        image.Allocate(BootDirectory, 1);
        image.WriteEntry(2, 0, "EFI", true, 3, 0, new DateTime(2025, 1, 1));
        image.WriteEntry(3, 0, "BOOT", true, BootDirectory, 0, new DateTime(2025, 1, 1));
        image.Allocate(Loader, 10, 0x11);
        image.WriteEntry(BootDirectory, 0, "BOOTX64 EFI", false, Loader, 10 * ClusterSize, new DateTime(2025, 2, 1));
        image.Allocate(OtherFile, 5, 0x33);
        image.WriteEntry(BootDirectory, 1, "OTHER   EFI", false, OtherFile, 5 * ClusterSize, new DateTime(2026, 6, 1));
        return image;
    }

    /// <summary>
    /// Lists the blocks that a backup of a GPT disk with the partition sees, by address.
    /// </summary>
    private static async Task<Dictionary<long, (DateTime Modified, byte[] Content)>> ReadBlocksAsync(Fat32Image image, PartitionType partitionType)
    {
        var geometry = new GeometryMetadata
        {
            Disk = new DiskGeometry { Size = PartitionSize + 4 * MiB, SectorSize = 512 },
            PartitionTable = new PartitionTableGeometry { Type = PartitionTableType.GPT, SectorSize = 512 },
            Partitions =
            [
                new PartitionGeometry
                {
                    Number = 1,
                    Type = partitionType,
                    StartOffset = PartitionStart,
                    Size = PartitionSize,
                    TableType = PartitionTableType.GPT
                }
            ]
        };

        using var tempFile = new Library.Utility.TempFile();
        using (var stream = File.Create(tempFile))
        {
            stream.SetLength(geometry.Disk.Size);
            stream.Write(PartitionTableSynthesizer.SynthesizeGPT(geometry)!);
            stream.Position = PartitionStart;
            stream.Write(image.Data);
        }

        using var disk = new ImageFile(tempFile, tempFile, createNew: false, sparse: true, format: ImageFormat.Raw);
        Assert.IsNull(await disk.InitializeAsync(false, CancellationToken.None));
        var provider = new SourceProvider($"diskimage://{(string)tempFile}", "", new Dictionary<string, string?> { ["diskimage-filesystem-parsed"] = "true" });

        var blocks = new Dictionary<long, (DateTime, byte[])>();
        async Task Walk(ISourceProviderEntry entry)
        {
            if (entry is FileSourceEntry file)
            {
                NUnit.Framework.Legacy.StringAssert.Contains("fs_FAT32", file.Path, "The partition should be parsed as FAT32");
                using var stream = await file.OpenRead(CancellationToken.None);
                using var content = new MemoryStream();
                await stream.CopyToAsync(content);
                blocks[Convert.ToInt64(Path.GetFileName(file.Path), 16)] = (file.LastModificationUtc, content.ToArray());
            }
            else if (entry.IsFolder)
            {
                await foreach (var child in entry.Enumerate(CancellationToken.None))
                    await Walk(child);
            }
        }

        await Walk(new DiskSourceEntry(provider, disk, ""));
        Assert.AreEqual(PartitionSize / MiB, blocks.Count);
        return blocks;
    }

    /// <summary>
    /// Gets the blocks that changed between two backups but have the same timestamp. The
    /// backup does not read a block with the timestamp of the previous version again, so a
    /// restore would write the old content of these blocks.
    /// </summary>
    private static async Task<(long[] Missed, long[] Read)> CompareBackupsAsync(Fat32Image image, PartitionType partitionType, Action<Fat32Image> change)
    {
        var first = await ReadBlocksAsync(image, partitionType);
        await Task.Delay(50);
        change(image);
        var second = await ReadBlocksAsync(image, partitionType);

        var read = second.Keys.Where(address => second[address].Modified != first[address].Modified).Order().ToArray();
        var missed = second.Keys.Except(read).Where(address => !second[address].Content.AsSpan().SequenceEqual(first[address].Content)).Order().ToArray();
        return (missed, read);
    }

    [TestCase(PartitionType.EFI)]
    [TestCase(PartitionType.Primary)]
    public async Task Test_RewrittenFile_IsNotMissed_Async(PartitionType partitionType)
    {
        // FAT32 does not change the time of a directory when a file in it is rewritten,
        // so the block with the new size and start cluster keeps its timestamp
        var (missed, _) = await CompareBackupsAsync(CreatePartition(), partitionType, image =>
        {
            image.Free(Loader, 10);
            image.Allocate(NewLoader, 12, 0x22);
            image.WriteEntry(BootDirectory, 0, "BOOTX64 EFI", false, NewLoader, 12 * ClusterSize, new DateTime(2026, 12, 1));
        });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed, "Every changed block must get a new timestamp");
    }

    [TestCase(PartitionType.EFI)]
    [TestCase(PartitionType.Primary)]
    public async Task Test_FileReplacedByOlderCopy_IsNotMissed_Async(PartitionType partitionType)
    {
        // The copy keeps its own time, which is older than that of the other file in the block
        var (missed, _) = await CompareBackupsAsync(CreatePartition(), partitionType, image =>
        {
            image.Allocate(Loader, 10, 0x22);
            image.WriteEntry(BootDirectory, 0, "BOOTX64 EFI", false, Loader, 10 * ClusterSize, new DateTime(2025, 9, 1));
        });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed, "Every changed block must get a new timestamp");
    }

    [Test]
    public async Task Test_ChangeInClusterAcrossBlocks_IsNotMissed_Async()
    {
        // The cluster of the first file is in two blocks, and the second block also has a newer file
        var image = CreatePartition();
        image.Allocate(BoundaryFile, 1, 0x55);
        image.WriteEntry(BootDirectory, 2, "FIRST   TXT", false, BoundaryFile, ClusterSize, new DateTime(2025, 2, 1));
        image.Allocate(BoundaryFile + 1, 1, 0x66);
        image.WriteEntry(BootDirectory, 3, "SECOND  TXT", false, BoundaryFile + 1, ClusterSize, new DateTime(2026, 6, 1));

        var (missed, read) = await CompareBackupsAsync(image, PartitionType.Primary, image =>
        {
            image.Allocate(BoundaryFile, 1, 0x77);
            image.WriteEntry(BootDirectory, 2, "FIRST   TXT", false, BoundaryFile, ClusterSize, new DateTime(2025, 9, 1));
        });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed, "Every changed block must get a new timestamp");
        NUnit.Framework.Legacy.CollectionAssert.IsSubsetOf(new long[] { 29 * MiB, 30 * MiB }, read);
    }

    [Test]
    public async Task Test_OlderFileDeleted_IsNotMissed_Async()
    {
        // The newest file in the block stays, and the directory keeps its time
        var (missed, read) = await CompareBackupsAsync(CreatePartition(), PartitionType.Primary, image =>
        {
            image.Free(Loader, 10);
            image.Data[Fat32Image.Offset(BootDirectory)] = 0xE5;
        });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed, "Every changed block must get a new timestamp");
        NUnit.Framework.Legacy.CollectionAssert.Contains(read, 4L * MiB, "The block with the directory changed");
    }

    [Test]
    public async Task Test_EfiSystemPartition_AlwaysReadsBlocksInUse_Async()
    {
        var (missed, read) = await CompareBackupsAsync(CreatePartition(), PartitionType.EFI, _ => { });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed);
        NUnit.Framework.Legacy.CollectionAssert.AreEqual(new long[] { 0, 4 * MiB, 5 * MiB, 9 * MiB, 10 * MiB }, read, "Only the blocks in use are read again");
    }

    [Test]
    public async Task Test_DataPartition_SkipsUnchangedBlocks_Async()
    {
        var (missed, read) = await CompareBackupsAsync(CreatePartition(), PartitionType.Primary, image =>
        {
            // Change one file, which is alone in its block
            image.Allocate(NewLoader, 3, 0x44);
            image.WriteEntry(BootDirectory, 2, "NEW     TXT", false, NewLoader, 3 * ClusterSize, new DateTime(2024, 1, 1));
        });

        NUnit.Framework.Legacy.CollectionAssert.IsEmpty(missed);
        NUnit.Framework.Legacy.CollectionAssert.AreEqual(new long[] { 0, 4 * MiB, 5 * MiB, 19 * MiB, 20 * MiB }, read, "The block with the unchanged files is not read again");
    }

    [Test]
    public async Task Test_DataPartition_KeepsTimestampOfNewestFile_Async()
    {
        // FAT32 times have a resolution of two seconds, so the rest of the timestamp is free to
        // tell apart two states of the block with the same newest file
        var blocks = await ReadBlocksAsync(CreatePartition(), PartitionType.Primary);

        var modified = blocks[10 * MiB].Modified;
        Assert.GreaterOrEqual(modified, new DateTime(2026, 6, 1));
        Assert.Less(modified, new DateTime(2026, 6, 1).AddSeconds(2));
        Assert.AreEqual(DateTime.UnixEpoch, blocks[40 * MiB].Modified, "A free block has no timestamp");
    }
}
