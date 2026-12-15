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
using System.Reflection;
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
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// A restore writes synthesized partition table entries, so the partition types, the
/// GPT partition attributes and the boot code in the protective MBR must come from
/// the backup. These tests use image files, so they do not need a disk or
/// administrator privileges.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class PartitionTableEntryTests
{
    private const long MiB = 1024 * 1024;
    private const int SectorSize = 512;
    private const int EntrySize = PartitionConstants.GptPartitionEntrySize;
    private const int EntriesOffset = 2 * SectorSize;
    private const int EntriesSize = PartitionConstants.GptNumPartitionEntries * EntrySize;

    /// <summary>Linux root (x86-64), which has no <see cref="PartitionType"/> of its own.</summary>
    private static readonly Guid LinuxRootGuid = Guid.Parse("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");
    private static readonly Guid WindowsRecoveryGuid = Guid.Parse("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
    private static readonly Guid BasicDataGuid = Guid.Parse("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");

    /// <summary>Required partition and no drive letter, as on a Windows recovery partition.</summary>
    private const long RecoveryAttributes = unchecked((long)0x8000000000000001);

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-gptentry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
        => Directory.Delete(_folder, true);

    private static GeometryMetadata CreateMetadata(PartitionTableType tableType = PartitionTableType.GPT)
        => new()
        {
            Disk = new DiskGeometry { SectorSize = SectorSize, Size = 100 * MiB, Sectors = 100 * MiB / SectorSize, TableType = tableType },
            PartitionTable = new PartitionTableGeometry { Type = tableType, SectorSize = SectorSize },
            Partitions =
            [
                new PartitionGeometry { Number = 1, Type = PartitionType.Primary, StartOffset = 1 * MiB, Size = 20 * MiB, TableType = tableType },
                new PartitionGeometry { Number = 2, Type = PartitionType.Primary, StartOffset = 21 * MiB, Size = 20 * MiB, TableType = tableType }
            ]
        };

    private static Guid ReadTypeGuid(ReadOnlySpan<byte> entries, int entry)
        => new(entries.Slice(entry * EntrySize, 16));

    private static long ReadAttributes(ReadOnlySpan<byte> entries, int entry)
        => BinaryPrimitives.ReadInt64LittleEndian(entries.Slice(entry * EntrySize + 48, 8));

    /// <summary>
    /// Creates the table of a source disk: boot code in the protective MBR, a Linux
    /// root partition and a Windows recovery partition. The values are written to the
    /// table directly, so they do not depend on the code that restores them.
    /// </summary>
    private static (byte[] Table, byte[] BootCode) CreateSourceTable(GeometryMetadata metadata)
    {
        var table = PartitionTableSynthesizer.SynthesizeGPT(metadata);

        var bootCode = new byte[PartitionTableSynthesizer.MbrBootCodeSize];
        new Random(42).NextBytes(bootCode);
        bootCode.CopyTo(table, 0);

        var entries = table.AsSpan(EntriesOffset, EntriesSize);
        LinuxRootGuid.ToByteArray().CopyTo(entries);
        WindowsRecoveryGuid.ToByteArray().CopyTo(entries[EntrySize..]);
        BinaryPrimitives.WriteInt64LittleEndian(entries.Slice(EntrySize + 48, 8), RecoveryAttributes);
        PartitionCreator.PatchGptHeader(table.AsSpan(SectorSize, SectorSize), entries.ToArray(), EntriesSize);

        return (table, bootCode);
    }

    private async Task<ImageFile> CreateImageAsync(string name, GeometryMetadata metadata, byte[]? table)
    {
        var path = Path.Combine(_folder, name);
        using (var disk = new ImageFile(path, path, createNew: true, sparse: true, format: ImageFormat.Raw))
        {
            Assert.IsNull(await disk.InitializeAsync(true, CancellationToken.None), "The image should be created.");
            disk.ApplyGeometry(metadata.Disk!.Size, metadata.Disk.SectorSize);
            if (table != null)
            {
                await disk.WriteBytesAsync(0, table, CancellationToken.None);
                if (metadata.PartitionTable!.Type == PartitionTableType.GPT)
                    await PartitionTableSynthesizer.WriteSecondaryGPTAsync(disk, metadata, table, CancellationToken.None);
            }
        }

        var image = new ImageFile(path, path, createNew: false, sparse: true, format: null);
        Assert.IsNull(await image.InitializeAsync(true, CancellationToken.None), "The image should open.");
        return image;
    }

    /// <summary>
    /// Backs up the image as a full disk backup does, and returns the geometry and the
    /// partition info files of the backup.
    /// </summary>
    private static async Task<(GeometryMetadata Geometry, List<PartitionGeometry> PartitionInfos)> BackUpAsync(ImageFile image)
    {
        GeometryMetadata? geometry = null;
        var infos = new List<PartitionGeometry>();
        var provider = new SourceProvider($"diskimage://{image.DevicePath}", string.Empty, new Dictionary<string, string?>());

        await foreach (var entry in new DiskSourceEntry(provider, image, string.Empty).Enumerate(CancellationToken.None))
        {
            if (entry is GeometrySourceEntry)
                geometry = GeometryMetadata.FromJson(await ReadTextAsync(entry));
            else if (entry is PartitionSourceEntry)
                await foreach (var child in entry.Enumerate(CancellationToken.None))
                    if (child is PartitionInfoSourceEntry)
                        infos.Add(PartitionInfoMetadata.FromJson(await ReadTextAsync(child))!.Partition!);
        }

        Assert.IsNotNull(geometry, "The backup should emit geometry.json.");
        return (geometry!, infos);

        static async Task<string> ReadTextAsync(ISourceProviderEntry entry)
        {
            using var reader = new StreamReader(await entry.OpenRead(CancellationToken.None));
            return await reader.ReadToEndAsync();
        }
    }

    private static async Task<byte[]> ReadAsync(IRawDisk disk, long offset, int length)
    {
        var buffer = new byte[length];
        using var stream = await disk.ReadBytesAsync(offset, length, CancellationToken.None);
        await stream.ReadExactlyAsync(buffer);
        return buffer;
    }

    [Test]
    public async Task Test_Gpt_BackupAndRestore_KeepsTypesAttributesAndBootCode_Async()
    {
        var metadata = CreateMetadata();
        var (table, bootCode) = CreateSourceTable(metadata);
        using var image = await CreateImageAsync("source.img", metadata, table);

        var (geometry, _) = await BackUpAsync(image);
        var restored = PartitionTableSynthesizer.SynthesizeGPT(geometry);

        CollectionAssert.AreEqual(bootCode, restored[..PartitionTableSynthesizer.MbrBootCodeSize], "The boot code in the protective MBR should be restored.");
        CollectionAssert.AreEqual(table[PartitionTableSynthesizer.MbrBootCodeSize..SectorSize], restored[PartitionTableSynthesizer.MbrBootCodeSize..SectorSize], "The protective partition entry should not change.");
        CollectionAssert.AreEqual(table[EntriesOffset..], restored[EntriesOffset..], "The partition entries should be the same as on the source disk.");
    }

    [Test]
    public void Test_Gpt_WithoutRecordedValues_RestoresAsBefore()
    {
        var restored = PartitionTableSynthesizer.SynthesizeGPT(GeometryMetadata.FromJson(CreateMetadata().ToJson())!);
        var entries = restored.AsSpan(EntriesOffset, EntriesSize);

        Assert.AreEqual(BasicDataGuid, ReadTypeGuid(entries, 0));
        Assert.AreEqual(0, ReadAttributes(entries, 0));
        Assert.IsTrue(restored.AsSpan(0, PartitionTableSynthesizer.MbrBootCodeSize).IndexOfAnyExcept((byte)0) < 0, "The boot code area should be zero.");
    }

    [Test]
    public async Task Test_Mbr_Backup_RecordsNoGptValues_Async()
    {
        var metadata = CreateMetadata(PartitionTableType.MBR);
        using var image = await CreateImageAsync("mbr.img", metadata, PartitionTableSynthesizer.SynthesizeMBR(metadata));

        var (geometry, infos) = await BackUpAsync(image);

        Assert.AreEqual(2, geometry.Partitions!.Count);
        Assert.AreEqual(2, infos.Count);
        foreach (var partition in geometry.Partitions.Concat(infos))
        {
            Assert.IsNull(partition.GptTypeGuid);
            Assert.IsNull(partition.GptAttributes);
        }
    }

    /// <summary>
    /// Offset of the type byte of the given MBR partition entry.
    /// </summary>
    private static int MbrTypeByteOffset(int entry)
        => PartitionTableSynthesizer.MbrBootCodeSize + entry * PartitionConstants.MbrPartitionEntrySize + 4;

    /// <summary>
    /// Restores the info file and the first block of each partition, as the restore of
    /// single-partition backups to a whole disk does.
    /// </summary>
    private static async Task RestorePartitionsAsync(IRestoreDestinationProvider provider, IEnumerable<PartitionGeometry> partitions)
    {
        const int blockSize = (int)MiB;
        foreach (var partition in partitions)
        {
            var info = new PartitionInfoMetadata
            {
                Partition = partition,
                Filesystem = new FilesystemGeometry { Type = FileSystemType.Unknown, PartitionNumber = partition.Number, PartitionStartOffset = partition.StartOffset, BlockSize = blockSize }
            };
            var folder = Path.Combine(provider.TargetDestination, $"part_{partition.TableType}_{partition.Number}");
            await WriteAsync(Path.Combine(folder, PartitionInfoMetadata.FileName), Encoding.UTF8.GetBytes(info.ToJson()));
            await WriteAsync(Path.Combine(folder, "fs_Unknown", 0L.ToString("X16")), new byte[blockSize]);
        }
        await provider.Finalize(null, true, CancellationToken.None);

        async Task WriteAsync(string path, byte[] data)
        {
            await using var stream = await provider.OpenWrite(path, CancellationToken.None);
            await stream.WriteAsync(data);
        }
    }

    private static async Task AssertRestoredEntriesAsync(IRawDisk disk)
    {
        var primary = await ReadAsync(disk, EntriesOffset, EntriesSize);
        var secondary = await ReadAsync(disk, disk.Size - SectorSize - EntriesSize, EntriesSize);
        CollectionAssert.AreEqual(primary, secondary, "Both copies of the partition entries should be the same.");
        Assert.AreEqual(LinuxRootGuid, ReadTypeGuid(primary, 0));
        Assert.AreEqual(0, ReadAttributes(primary, 0));
        Assert.AreEqual(WindowsRecoveryGuid, ReadTypeGuid(primary, 1));
        Assert.AreEqual(RecoveryAttributes, ReadAttributes(primary, 1));
    }

    private async Task<List<PartitionGeometry>> BackUpSourcePartitionsAsync()
    {
        var metadata = CreateMetadata();
        using var source = await CreateImageAsync("source.img", metadata, CreateSourceTable(metadata).Table);
        var (_, infos) = await BackUpAsync(source);
        Assert.AreEqual(2, infos.Count, "Each partition should have an info file.");
        return infos;
    }

    [Test]
    public async Task Test_Gpt_PartitionsRestoredToNewDisk_KeepTypesAndAttributes_Async()
    {
        var infos = await BackUpSourcePartitionsAsync();
        var path = Path.Combine(_folder, "target.img");

        using (var provider = new ImageFileRestoreProvider($"diskimage-file://{path}", new Dictionary<string, string?>()))
        {
            await provider.Initialize(CancellationToken.None);
            await RestorePartitionsAsync(provider, infos);
        }

        using var target = new ImageFile(path, path, createNew: false, sparse: true, format: null);
        Assert.IsNull(await target.InitializeAsync(false, CancellationToken.None), "The image should open.");
        await AssertRestoredEntriesAsync(target);
    }

    [Test]
    public async Task Test_Gpt_PartitionsAddedToExistingTable_KeepTypesAndAttributes_Async()
    {
        var infos = await BackUpSourcePartitionsAsync();
        var empty = CreateMetadata();
        empty.Partitions!.Clear();
        using var target = await CreateImageAsync("target.img", empty, PartitionTableSynthesizer.SynthesizeGPT(empty));

        var pending = infos
            .Select((p, i) => new PartitionCreator.AllocatedPartition(PartitionTableType.GPT, i + 1, p.StartOffset, p.Size, p.Type, p.FilesystemType, p.Name, p.VolumeGuid, p.GptTypeGuid, p.GptAttributes))
            .ToList();
        await PartitionCreator.WritePartitionsAsync(target, pending, CancellationToken.None);

        await AssertRestoredEntriesAsync(target);
    }

    [Test]
    public async Task Test_Mbr_PartitionsRestoredToMbrDisk_KeepTypeBytes_Async()
    {
        // A hidden Windows recovery partition and a Linux partition
        var metadata = CreateMetadata(PartitionTableType.MBR);
        var table = PartitionTableSynthesizer.SynthesizeMBR(metadata);
        table[MbrTypeByteOffset(0)] = 0x27;
        table[MbrTypeByteOffset(1)] = 0x83;
        using var source = await CreateImageAsync("source.img", metadata, table);
        var (_, infos) = await BackUpAsync(source);
        CollectionAssert.AreEqual(new byte?[] { 0x27, 0x83 }, infos.Select(p => p.MbrTypeByte), "The backup should record the type bytes.");

        var empty = CreateMetadata(PartitionTableType.MBR);
        empty.Partitions!.Clear();
        using var target = await CreateImageAsync("target.img", empty, PartitionTableSynthesizer.SynthesizeMBR(empty));

        // An image file target is always written anew, so the image stands in for a disk device
        using var provider = new RestoreProvider($"diskimage://{target.DevicePath}", new Dictionary<string, string?>());
        typeof(RestoreProvider).GetField("_targetDisk", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(provider, target);
        await RestorePartitionsAsync(provider, infos);

        var restored = await ReadAsync(target, 0, SectorSize);
        Assert.AreEqual(0x27, restored[MbrTypeByteOffset(0)]);
        Assert.AreEqual(0x83, restored[MbrTypeByteOffset(1)]);
    }

    // Not recorded, an unused entry, and the GPT protective type get the derived type
    [TestCase(null)]
    [TestCase((byte)0x00)]
    [TestCase((byte)0xEE)]
    public void Test_Mbr_UnusableTypeByte_WritesDerivedType(byte? typeByte)
    {
        var mbr = new byte[SectorSize];

        Assert.IsTrue(PartitionCreator.TryWriteMbrEntry(mbr, SectorSize, 1, 1 * MiB, 10 * MiB, FileSystemType.FAT32, PartitionType.Primary, typeByte));
        Assert.AreEqual(0x0C, mbr[MbrTypeByteOffset(0)]);
    }
}
