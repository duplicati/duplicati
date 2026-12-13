using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

public partial class DiskImageUnitTests : BasicSetupHelper
{

    [Test]
    public async Task Test_GPT_ParseFromRealDisk_ReturnsCorrectPartitions_Async()
    {
        var sectorSize = s_gptRawDisk!.SectorSize;

        // Read enough sectors to include protective MBR, GPT header, and partition entries
        var sectorsToRead = 34;
        using var stream = await s_gptRawDisk.ReadSectorsAsync(0, sectorsToRead, CancellationToken.None);
        var diskBytes = new byte[sectorSize * sectorsToRead];
        await stream.ReadAtLeastAsync(diskBytes, diskBytes.Length, cancellationToken: CancellationToken.None);

        // Parse the GPT from bytes
        var gpt = new GPT(null);
        var parsed = await gpt.ParseAsync(diskBytes, sectorSize, CancellationToken.None);

        Assert.IsTrue(parsed, "GPT should parse successfully from real disk bytes.");

        // Verify partition count - we created 2 partitions
        var partitions = new List<IPartition>();
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
        {
            partitions.Add(partition);
        }

        Assert.AreEqual(2, partitions.Count, "Should have 2 partitions.");

        // Verify partition properties
        var firstPartition = partitions[0];
        Assert.IsNotNull(firstPartition, "First partition should exist.");
        Assert.AreEqual(1, firstPartition.PartitionNumber, "Partition number should be 1.");
        Assert.Greater(firstPartition.StartOffset, 0, "StartOffset should be greater than 0.");
        Assert.Greater(firstPartition.Size, 0, "Size should be greater than 0.");

        // Verify sector alignment
        Assert.AreEqual(0, firstPartition.StartOffset % sectorSize,
            "StartOffset should be sector-aligned.");
        Assert.AreEqual(0, firstPartition.Size % sectorSize,
            "Size should be sector-aligned.");

        gpt.Dispose();
    }

    [Test]
    public async Task Test_MBR_ParseFromRealDisk_ReturnsCorrectPartitions_Async()
    {
        var sectorSize = s_mbrRawDisk!.SectorSize;

        // Read the MBR sector (first 512 bytes)
        using var stream = await s_mbrRawDisk.ReadSectorsAsync(0, 1, CancellationToken.None);
        var mbrBytes = new byte[sectorSize];
        await stream.ReadAtLeastAsync(mbrBytes, mbrBytes.Length, cancellationToken: CancellationToken.None);

        // Parse the MBR from bytes
        var mbr = new MBR(null);
        var parsed = await mbr.ParseAsync(mbrBytes, sectorSize, CancellationToken.None);

        Assert.IsTrue(parsed, "MBR should parse successfully from real disk bytes.");

        // Verify partition entries - we created 2 partitions
        Assert.AreEqual(2, mbr.NumPartitionEntries, "Should have 2 partition entries.");

        // Verify via EnumeratePartitions
        var partitions = new List<IPartition>();
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
        {
            partitions.Add(partition);
        }

        Assert.AreEqual(2, partitions.Count, "Should enumerate 2 partitions.");

        // Verify partition properties
        var firstPartition = partitions[0];
        Assert.IsNotNull(firstPartition, "First partition should exist.");
        Assert.AreEqual(1, firstPartition.PartitionNumber, "Partition number should be 1.");
        Assert.Greater(firstPartition.StartOffset, 0, "StartOffset should be greater than 0.");
        Assert.Greater(firstPartition.Size, 0, "Size should be greater than 0.");

        // Verify sector alignment
        Assert.AreEqual(0, firstPartition.StartOffset % sectorSize,
            "StartOffset should be sector-aligned.");
        Assert.AreEqual(0, firstPartition.Size % sectorSize,
            "Size should be sector-aligned.");

        mbr.Dispose();
    }

    [Test]
    public async Task Test_GPT_EnumeratePartitions_ReturnsCorrectCount_Async()
    {
        var sectorSize = s_gptRawDisk!.SectorSize;

        using var stream = await s_gptRawDisk.ReadSectorsAsync(0, 34, CancellationToken.None);
        var diskBytes = new byte[sectorSize * 34];
        await stream.ReadAtLeastAsync(diskBytes, diskBytes.Length, cancellationToken: CancellationToken.None);

        var gpt = new GPT(null);
        await gpt.ParseAsync(diskBytes, sectorSize, CancellationToken.None);

        var count = 0;
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
        {
            count++;
            Assert.IsNotNull(partition, "Partition should not be null.");
            Assert.Greater(partition.PartitionNumber, 0, "Partition number should be positive.");
        }

        Assert.AreEqual(2, count, "Should enumerate exactly 2 partitions.");

        gpt.Dispose();
    }

    [Test]
    public async Task Test_MBR_EnumeratePartitions_ReturnsCorrectCount_Async()
    {
        var sectorSize = s_mbrRawDisk!.SectorSize;

        using var stream = await s_mbrRawDisk.ReadSectorsAsync(0, 1, CancellationToken.None);
        var mbrBytes = new byte[sectorSize];
        await stream.ReadAtLeastAsync(mbrBytes, mbrBytes.Length, cancellationToken: CancellationToken.None);

        var mbr = new MBR(null);
        await mbr.ParseAsync(mbrBytes, sectorSize, CancellationToken.None);

        var count = 0;
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
        {
            count++;
            Assert.IsNotNull(partition, "Partition should not be null.");
            Assert.Greater(partition.PartitionNumber, 0, "Partition number should be positive.");
        }

        Assert.AreEqual(2, count, "Should enumerate exactly 2 partitions.");

        mbr.Dispose();
    }

    [Test]
    public async Task Test_GPT_GetPartitionAsync_ReturnsCorrectPartition_Async()
    {
        var sectorSize = s_gptRawDisk!.SectorSize;

        using var stream = await s_gptRawDisk.ReadSectorsAsync(0, 34, CancellationToken.None);
        var diskBytes = new byte[sectorSize * 34];
        await stream.ReadAtLeastAsync(diskBytes, diskBytes.Length, cancellationToken: CancellationToken.None);

        var gpt = new GPT(null);
        await gpt.ParseAsync(diskBytes, sectorSize, CancellationToken.None);

        // Test GetPartitionAsync for partition 1 (should exist)
        var partition1 = await gpt.GetPartitionAsync(1, CancellationToken.None);
        Assert.IsNotNull(partition1, "Partition 1 should exist.");
        Assert.AreEqual(1, partition1!.PartitionNumber, "Partition number should be 1.");

        // Test GetPartitionAsync for partition 2 (should exist)
        var partition2 = await gpt.GetPartitionAsync(2, CancellationToken.None);
        Assert.IsNotNull(partition2, "Partition 2 should exist.");
        Assert.AreEqual(2, partition2!.PartitionNumber, "Partition number should be 2.");

        // Test GetPartitionAsync for partition 3 (should not exist)
        var partition3 = await gpt.GetPartitionAsync(3, CancellationToken.None);
        Assert.IsNull(partition3, "Partition 3 should not exist.");

        // Test GetPartitionAsync for invalid partition number 0
        var partition0 = await gpt.GetPartitionAsync(0, CancellationToken.None);
        Assert.IsNull(partition0, "Partition 0 should not exist (invalid number).");

        gpt.Dispose();
    }

    [Test]
    public async Task Test_MBR_GetPartitionAsync_ReturnsCorrectPartition_Async()
    {
        var sectorSize = s_mbrRawDisk!.SectorSize;

        using var stream = await s_mbrRawDisk.ReadSectorsAsync(0, 1, CancellationToken.None);
        var mbrBytes = new byte[sectorSize];
        await stream.ReadAtLeastAsync(mbrBytes, mbrBytes.Length, cancellationToken: CancellationToken.None);

        var mbr = new MBR(null);
        await mbr.ParseAsync(mbrBytes, sectorSize, CancellationToken.None);

        // Test GetPartitionAsync for partition 1 (should exist)
        var partition1 = await mbr.GetPartitionAsync(1, CancellationToken.None);
        Assert.IsNotNull(partition1, "Partition 1 should exist.");
        Assert.AreEqual(1, partition1!.PartitionNumber, "Partition number should be 1.");

        // Test GetPartitionAsync for partition 2 (should exist)
        var partition2 = await mbr.GetPartitionAsync(2, CancellationToken.None);
        Assert.IsNotNull(partition2, "Partition 2 should exist.");
        Assert.AreEqual(2, partition2!.PartitionNumber, "Partition number should be 2.");

        // Test GetPartitionAsync for partition 3 (should not exist)
        var partition3 = await mbr.GetPartitionAsync(3, CancellationToken.None);
        Assert.IsNull(partition3, "Partition 3 should not exist.");

        // Test GetPartitionAsync for invalid partition number 0
        var partition0 = await mbr.GetPartitionAsync(0, CancellationToken.None);
        Assert.IsNull(partition0, "Partition 0 should not exist (invalid number).");

        mbr.Dispose();
    }

    [Test]
    public async Task Test_GPT_PartitionAlignment_IsSectorAligned_Async()
    {
        var sectorSize = s_gptRawDisk!.SectorSize;

        using var stream = await s_gptRawDisk.ReadSectorsAsync(0, 34, CancellationToken.None);
        var diskBytes = new byte[sectorSize * 34];
        await stream.ReadAtLeastAsync(diskBytes, diskBytes.Length, cancellationToken: CancellationToken.None);

        var gpt = new GPT(null);
        await gpt.ParseAsync(diskBytes, sectorSize, CancellationToken.None);

        // Verify all partitions are sector-aligned
        await foreach (var partition in gpt.EnumeratePartitions(CancellationToken.None))
        {
            Assert.AreEqual(0, partition.StartOffset % sectorSize,
                $"Partition {partition.PartitionNumber} StartOffset ({partition.StartOffset}) should be sector-aligned (sector size: {sectorSize}).");
            Assert.AreEqual(0, partition.Size % sectorSize,
                $"Partition {partition.PartitionNumber} Size ({partition.Size}) should be sector-aligned (sector size: {sectorSize}).");
        }

        gpt.Dispose();
    }

    [Test]
    public async Task Test_MBR_PartitionAlignment_IsSectorAligned_Async()
    {
        var sectorSize = s_mbrRawDisk!.SectorSize;

        using var stream = await s_mbrRawDisk.ReadSectorsAsync(0, 1, CancellationToken.None);
        var mbrBytes = new byte[sectorSize];
        await stream.ReadAtLeastAsync(mbrBytes, mbrBytes.Length, cancellationToken: CancellationToken.None);

        var mbr = new MBR(null);
        await mbr.ParseAsync(mbrBytes, sectorSize, CancellationToken.None);

        // Verify all partitions are sector-aligned
        await foreach (var partition in mbr.EnumeratePartitions(CancellationToken.None))
        {
            Assert.AreEqual(0, partition.StartOffset % sectorSize,
                $"Partition {partition.PartitionNumber} StartOffset ({partition.StartOffset}) should be sector-aligned (sector size: {sectorSize}).");
            Assert.AreEqual(0, partition.Size % sectorSize,
                $"Partition {partition.PartitionNumber} Size ({partition.Size}) should be sector-aligned (sector size: {sectorSize}).");
        }

        mbr.Dispose();
    }

}

[TestFixture]
[Category("DiskImageUnit")]
public class PartitionTableSparseLookupTests
{
    private const int SectorSize = 512;
    private const long MiB = 1024 * 1024;
    private const int GptEntrySize = PartitionConstants.GptPartitionEntrySize;
    private const int GptEntriesOffset = 2 * SectorSize;
    private const int GptEntriesSize = PartitionConstants.GptNumPartitionEntries * GptEntrySize;

    private string _tempFolder = null!;

    [SetUp]
    public void SetUp()
    {
        _tempFolder = Path.Combine(Path.GetTempPath(), $"duplicati-sparse-pt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempFolder);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempFolder))
            Directory.Delete(_tempFolder, true);
    }

    private static byte[] CreateGptBytes(params (int Slot, long StartOffset, long Size)[] slots)
    {
        var metadata = new GeometryMetadata
        {
            Disk = new DiskGeometry
            {
                SectorSize = SectorSize,
                Size = 100 * MiB,
                Sectors = (100 * MiB) / SectorSize,
                TableType = PartitionTableType.GPT
            },
            PartitionTable = new PartitionTableGeometry
            {
                Type = PartitionTableType.GPT,
                SectorSize = SectorSize,
                HasProtectiveMbr = true
            },
            Partitions = []
        };

        var maxSlot = 0;
        foreach (var (slot, _, _) in slots)
            if (slot > maxSlot)
                maxSlot = slot;

        for (var i = 1; i <= maxSlot; i++)
        {
            metadata.Partitions.Add(new PartitionGeometry
            {
                Number = i,
                Type = PartitionType.Primary,
                StartOffset = i * 4 * MiB,
                Size = 2 * MiB,
                TableType = PartitionTableType.GPT,
                Name = $"Slot {i}"
            });
        }

        var table = PartitionTableSynthesizer.SynthesizeGPT(metadata);
        var entries = table.AsSpan(GptEntriesOffset, GptEntriesSize);
        var activeSlots = new Dictionary<int, (long StartOffset, long Size)>();
        foreach (var (slot, startOffset, size) in slots)
            activeSlots[slot] = (startOffset, size);

        for (var i = 1; i <= maxSlot; i++)
        {
            var entrySpan = entries.Slice((i - 1) * GptEntrySize, GptEntrySize);
            if (!activeSlots.TryGetValue(i, out var geom))
            {
                entrySpan.Clear();
            }
            else
            {
                var startLba = geom.StartOffset / SectorSize;
                var endLba = (geom.StartOffset + geom.Size) / SectorSize - 1;
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(entrySpan.Slice(32, 8), startLba);
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(entrySpan.Slice(40, 8), endLba);
            }
        }

        PartitionCreator.PatchGptHeader(table.AsSpan(SectorSize, SectorSize), entries.ToArray(), GptEntriesSize);
        return table;
    }

    private static byte[] CreateMbrBytes(params (int Slot, long StartOffset, long Size)[] slots)
    {
        var metadata = new GeometryMetadata
        {
            Disk = new DiskGeometry
            {
                SectorSize = SectorSize,
                Size = 100 * MiB,
                Sectors = (100 * MiB) / SectorSize,
                TableType = PartitionTableType.MBR
            },
            PartitionTable = new PartitionTableGeometry
            {
                Type = PartitionTableType.MBR,
                SectorSize = SectorSize
            },
            Partitions = []
        };

        var maxSlot = 0;
        foreach (var (slot, _, _) in slots)
            if (slot > maxSlot)
                maxSlot = slot;

        for (var i = 1; i <= maxSlot; i++)
        {
            metadata.Partitions.Add(new PartitionGeometry
            {
                Number = i,
                Type = PartitionType.Primary,
                StartOffset = i * 4 * MiB,
                Size = 2 * MiB,
                TableType = PartitionTableType.MBR
            });
        }

        var mbr = PartitionTableSynthesizer.SynthesizeMBR(metadata);
        var activeSlots = new Dictionary<int, (long StartOffset, long Size)>();
        foreach (var (slot, startOffset, size) in slots)
            activeSlots[slot] = (startOffset, size);

        for (var i = 1; i <= maxSlot; i++)
        {
            var entryOffset = 446 + (i - 1) * 16;
            if (!activeSlots.TryGetValue(i, out var geom))
            {
                mbr.AsSpan(entryOffset, 16).Clear();
            }
            else
            {
                var startLba = (uint)(geom.StartOffset / SectorSize);
                var sectorCount = (uint)(geom.Size / SectorSize);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(entryOffset + 8, 4), startLba);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(entryOffset + 12, 4), sectorCount);
            }
        }

        return mbr;
    }

    [Test]
    public async Task GPT_GetPartitionAsync_WithMiddleGap_LooksUpByPartitionNumber()
    {
        var tableBytes = CreateGptBytes((1, 2 * MiB, 4 * MiB), (3, 12 * MiB, 6 * MiB));
        using var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(tableBytes, SectorSize, CancellationToken.None));

        var p1 = await gpt.GetPartitionAsync(1, CancellationToken.None);
        Assert.IsNotNull(p1);
        Assert.AreEqual(1, p1!.PartitionNumber);
        Assert.AreEqual(2 * MiB, p1.StartOffset);

        Assert.IsNull(await gpt.GetPartitionAsync(2, CancellationToken.None), "Empty slot 2 must return null.");

        var p3 = await gpt.GetPartitionAsync(3, CancellationToken.None);
        Assert.IsNotNull(p3, "Slot 3 must be returned when requested by partition number.");
        Assert.AreEqual(3, p3!.PartitionNumber);
        Assert.AreEqual(12 * MiB, p3.StartOffset);

        Assert.IsNull(await gpt.GetPartitionAsync(0, CancellationToken.None));
        Assert.IsNull(await gpt.GetPartitionAsync(-1, CancellationToken.None));
        Assert.IsNull(await gpt.GetPartitionAsync(4, CancellationToken.None));
    }

    [Test]
    public async Task GPT_GetPartitionAsync_WithLeadingGap_LooksUpByPartitionNumber()
    {
        var tableBytes = CreateGptBytes((2, 8 * MiB, 4 * MiB), (4, 20 * MiB, 4 * MiB));
        using var gpt = new GPT(null);
        Assert.IsTrue(await gpt.ParseAsync(tableBytes, SectorSize, CancellationToken.None));

        Assert.IsNull(await gpt.GetPartitionAsync(1, CancellationToken.None));

        var p2 = await gpt.GetPartitionAsync(2, CancellationToken.None);
        Assert.IsNotNull(p2);
        Assert.AreEqual(2, p2!.PartitionNumber);
        Assert.AreEqual(8 * MiB, p2.StartOffset);

        Assert.IsNull(await gpt.GetPartitionAsync(3, CancellationToken.None));

        var p4 = await gpt.GetPartitionAsync(4, CancellationToken.None);
        Assert.IsNotNull(p4);
        Assert.AreEqual(4, p4!.PartitionNumber);
        Assert.AreEqual(20 * MiB, p4.StartOffset);
    }

    [Test]
    public async Task MBR_GetPartitionAsync_WithMiddleGap_LooksUpByPartitionNumber()
    {
        var mbrBytes = CreateMbrBytes((1, 2 * MiB, 4 * MiB), (3, 12 * MiB, 6 * MiB));
        using var mbr = new MBR(null);
        Assert.IsTrue(await mbr.ParseAsync(mbrBytes, SectorSize, CancellationToken.None));

        var p1 = await mbr.GetPartitionAsync(1, CancellationToken.None);
        Assert.IsNotNull(p1);
        Assert.AreEqual(1, p1!.PartitionNumber);
        Assert.AreEqual(2 * MiB, p1.StartOffset);

        Assert.IsNull(await mbr.GetPartitionAsync(2, CancellationToken.None), "Empty slot 2 must return null.");

        var p3 = await mbr.GetPartitionAsync(3, CancellationToken.None);
        Assert.IsNotNull(p3, "Slot 3 must be returned when requested by partition number.");
        Assert.AreEqual(3, p3!.PartitionNumber);
        Assert.AreEqual(12 * MiB, p3.StartOffset);

        Assert.IsNull(await mbr.GetPartitionAsync(0, CancellationToken.None));
        Assert.IsNull(await mbr.GetPartitionAsync(-1, CancellationToken.None));
        Assert.IsNull(await mbr.GetPartitionAsync(5, CancellationToken.None));
    }

    [Test]
    public async Task MBR_GetPartitionAsync_WithLeadingGap_LooksUpByPartitionNumber()
    {
        var mbrBytes = CreateMbrBytes((3, 16 * MiB, 4 * MiB));
        using var mbr = new MBR(null);
        Assert.IsTrue(await mbr.ParseAsync(mbrBytes, SectorSize, CancellationToken.None));

        Assert.IsNull(await mbr.GetPartitionAsync(1, CancellationToken.None));
        Assert.IsNull(await mbr.GetPartitionAsync(2, CancellationToken.None));

        var p3 = await mbr.GetPartitionAsync(3, CancellationToken.None);
        Assert.IsNotNull(p3);
        Assert.AreEqual(3, p3!.PartitionNumber);
        Assert.AreEqual(16 * MiB, p3.StartOffset);
    }

    [Test]
    public async Task ContiguousTables_GPTAndMBR_StillReturnMatchingPartitions()
    {
        var gptBytes = CreateGptBytes((1, 2 * MiB, 4 * MiB), (2, 8 * MiB, 4 * MiB));
        using (var gpt = new GPT(null))
        {
            Assert.IsTrue(await gpt.ParseAsync(gptBytes, SectorSize, CancellationToken.None));
            Assert.AreEqual(1, (await gpt.GetPartitionAsync(1, CancellationToken.None))!.PartitionNumber);
            Assert.AreEqual(2, (await gpt.GetPartitionAsync(2, CancellationToken.None))!.PartitionNumber);
            Assert.IsNull(await gpt.GetPartitionAsync(3, CancellationToken.None));
        }

        var mbrBytes = CreateMbrBytes((1, 2 * MiB, 4 * MiB), (2, 8 * MiB, 4 * MiB));
        using (var mbr = new MBR(null))
        {
            Assert.IsTrue(await mbr.ParseAsync(mbrBytes, SectorSize, CancellationToken.None));
            Assert.AreEqual(1, (await mbr.GetPartitionAsync(1, CancellationToken.None))!.PartitionNumber);
            Assert.AreEqual(2, (await mbr.GetPartitionAsync(2, CancellationToken.None))!.PartitionNumber);
            Assert.IsNull(await mbr.GetPartitionAsync(3, CancellationToken.None));
        }
    }

    [Test]
    public async Task RestoreProvider_SparseGptEmptySlot_ThrowsDiskRestorePartitionNotFoundBeforeWriting()
    {
        var imagePath = Path.Combine(_tempFolder, "sparse.raw");
        var tableBytes = CreateGptBytes((1, 2 * MiB, 4 * MiB), (3, 12 * MiB, 4 * MiB));
        var sentinel = new byte[SectorSize];
        Array.Fill(sentinel, (byte)0xA5);

        using (var image = new ImageFile(imagePath, imagePath, createNew: true, sparse: true, format: ImageFormat.Raw))
        {
            Assert.IsNull(await image.InitializeAsync(true, CancellationToken.None));
            image.ApplyGeometry(100 * MiB, SectorSize);
            await image.WriteBytesAsync(0, tableBytes, CancellationToken.None);
            await image.WriteBytesAsync(12 * MiB, sentinel, CancellationToken.None);
        }

        var url = $"diskimage://{imagePath}/part_gpt_2";
        using (var provider = new RestoreProvider(url, new Dictionary<string, string?> { ["overwrite"] = "true" }, RestoreTargetKind.ImageFile))
        {
            var ex = Assert.ThrowsAsync<UserInformationException>(async () => await provider.Initialize(CancellationToken.None));
            Assert.AreEqual("DiskRestorePartitionNotFound", ex!.HelpID);
        }

        // Verify slot 3 resolves properly and its data was untouched
        var validUrl = $"diskimage://{imagePath}/part_gpt_3";
        using (var provider = new RestoreProvider(validUrl, new Dictionary<string, string?> { ["overwrite"] = "true" }, RestoreTargetKind.ImageFile))
        {
            await provider.Initialize(CancellationToken.None);
        }

        using (var verifyDisk = new ImageFile(imagePath, imagePath, createNew: false, sparse: true, format: ImageFormat.Raw))
        {
            Assert.IsNull(await verifyDisk.InitializeAsync(false, CancellationToken.None));
            var actual = new byte[SectorSize];
            await verifyDisk.ReadBytesAsync(12 * MiB, actual, CancellationToken.None);
            Assert.AreEqual(sentinel, actual);
        }
    }
}