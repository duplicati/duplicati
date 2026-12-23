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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.Ntfs;

/// <summary>
/// Tests that the <see cref="NtfsMftWalker"/> gives a changed cluster a changed timestamp,
/// so an incremental backup in filesystem-parsed mode re-reads it.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class NtfsMftWalkerChangeDetectionTests
{
    private const int RecordSize = 1024;
    private const int ClusterSize = 4096;
    private const long MftStartCluster = 4;

    private static readonly DateTime OldTime = new(2023, 6, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NewTime = new(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    /// <summary>
    /// Builds a resident $STANDARD_INFORMATION attribute.
    /// </summary>
    private static byte[] StandardInformation(DateTime modified, DateTime changed)
    {
        var value = new byte[48];
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(0x00, 8), modified.ToFileTimeUtc());
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(0x08, 8), modified.ToFileTimeUtc());
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(0x10, 8), changed.ToFileTimeUtc());
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(0x18, 8), modified.ToFileTimeUtc());
        return Resident(0x10, value);
    }

    /// <summary>
    /// Builds a resident $FILE_NAME attribute pointing at the given parent directory.
    /// </summary>
    private static byte[] FileName(long parentRecord, string name = "x")
    {
        var value = new byte[0x42 + name.Length * 2];
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(0, 8), (ulong)parentRecord | (1UL << 48));
        value[0x40] = (byte)name.Length; // Name length in characters
        System.Text.Encoding.Unicode.GetBytes(name).CopyTo(value, 0x42);
        return Resident(0x30, value);
    }

    /// <summary>
    /// Builds a resident attribute with the given value.
    /// </summary>
    private static byte[] Resident(uint type, byte[] value)
    {
        var length = (0x18 + value.Length + 7) & ~7;
        var attribute = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(0, 4), type);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(4, 4), (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(0x10, 4), (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x14, 2), 0x18);
        value.CopyTo(attribute, 0x18);
        return attribute;
    }

    /// <summary>
    /// Builds a non-resident attribute of the given type with the given runs.
    /// </summary>
    private static byte[] NonResident(uint type, params (long offset, long length)[] runs)
    {
        var runBytes = NtfsMftWalkerTests.CreateDataRunBytes([.. runs]);
        var length = (0x40 + runBytes.Length + 7) & ~7;
        var attribute = new byte[length];
        var clusters = runs.Sum(r => r.length);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(0, 4), type);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(4, 4), (uint)length);
        attribute[8] = 0x01; // Non-resident
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x18, 8), clusters - 1); // Ending VCN
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x20, 2), 0x40); // Run offset
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x28, 8), clusters * ClusterSize);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x30, 8), clusters * ClusterSize);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x38, 8), clusters * ClusterSize);
        runBytes.CopyTo(attribute, 0x40);
        return attribute;
    }

    /// <summary>
    /// Builds an in-use MFT record with a valid fixup array.
    /// </summary>
    private static byte[] Record(long baseRecord, params byte[][] attributes)
    {
        var record = new byte[RecordSize];
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0, 4), 0x454C4946); // "FILE"
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x04, 2), 0x30); // Fixup offset
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x06, 2), 3); // Fixup count
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x14, 2), 0x38); // First attribute
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x16, 2), 0x01); // In use
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x20, 8), baseRecord == 0 ? 0 : (ulong)baseRecord | (1UL << 48));

        // Fixup array: the sequence number is stored at the end of each sector
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x30, 2), 0x1234);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(510, 2), 0x1234);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(1022, 2), 0x1234);

        var offset = 0x38;
        foreach (var attribute in attributes)
        {
            attribute.CopyTo(record, offset);
            offset += attribute.Length;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0xFFFFFFFF);
        return record;
    }

    /// <summary>
    /// Walks the given records (keyed by record number) and returns the walker.
    /// Record 0 ($MFT) is added automatically with 10 clusters (40 records).
    /// </summary>
    private static async Task<NtfsMftWalker> WalkAsync(Dictionary<long, byte[]> records, bool collectSkippedSystemFiles = false)
    {
        var bootSector = new NtfsBootSector(NtfsMftWalkerTests.CreateValidBootSector());
        var bitmap = new NtfsBitmap(bootSector, NtfsMftWalkerTests.CreateBitmapData([.. Enumerable.Repeat(true, (int)bootSector.TotalClusters)]));

        records.TryAdd(0, Record(0, StandardInformation(OldTime, OldTime), NonResident(0x80, (MftStartCluster, 10))));

        var walker = new NtfsMftWalker(bootSector, bitmap, n => records.TryGetValue(n, out var r) ? r : null) { CollectSkippedSystemFiles = collectSkippedSystemFiles };
        await walker.WalkAsync();
        return walker;
    }

    /// <summary>
    /// Gets the state of the run that starts at the given cluster
    /// </summary>
    private static ulong State(NtfsMftWalker walker, long start)
        => walker.ClusterRuns.Single(x => x.Start == start).State;

    [Test]
    public async Task Test_State_ChangesWithTheContent_Async()
    {
        Dictionary<long, byte[]> Files(DateTime firstTime, long firstStart = 600, long secondStart = 610) => new()
        {
            [30] = Record(0, StandardInformation(firstTime, firstTime), FileName(5), NonResident(0x80, (firstStart, 2))),
            [31] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0x80, (secondStart, 2))),
        };
        var before = await WalkAsync(Files(OldTime));

        Assert.AreEqual(State(before, 600), State(await WalkAsync(Files(OldTime)), 600), "Nothing was changed");
        Assert.AreNotEqual(State(before, 600), State(await WalkAsync(Files(NewTime)), 600), "The file was changed");
        Assert.AreNotEqual(State(before, 600), State(await WalkAsync(Files(OldTime, 610, 600)), 600), "The files were swapped");
    }

    [Test]
    public async Task Test_State_ChangesWithThePositionInTheFile_Async()
    {
        async Task<ulong> StateOf(params (long, long)[] runs)
            => State(await WalkAsync(new() { [30] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0x80, runs)) }), 600);

        Assert.AreNotEqual(await StateOf((600, 2), (610, 2)), await StateOf((610, 2), (600, 2)));
    }

    [Test]
    public async Task Test_State_OfADirectoryIndexChangesWithEachChild_Async()
    {
        async Task<ulong> StateOf(DateTime childTime)
            => State(await WalkAsync(new()
            {
                [30] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0xA0, (600, 2))),
                [31] = Record(0, StandardInformation(NewTime.AddYears(1), NewTime.AddYears(1)), FileName(30)),
                [32] = Record(0, StandardInformation(childTime, childTime), FileName(30)),
            }), 600);

        Assert.AreNotEqual(await StateOf(OldTime), await StateOf(NewTime));
    }

    private static void AssertClusters(NtfsMftWalker walker, long start, long count, DateTime expected, string what)
    {
        for (var cluster = start; cluster < start + count; cluster++)
        {
            Assert.IsTrue(walker.ClusterToTimestampMap().TryGetValue(cluster, out var actual), $"{what}: cluster {cluster} should be mapped");
            Assert.AreEqual(expected, actual, $"{what}: cluster {cluster}");
        }
    }

    private static void AssertClustersAreCurrent(NtfsMftWalker walker, long start, long count, DateTime before, string what)
    {
        for (var cluster = start; cluster < start + count; cluster++)
        {
            Assert.IsTrue(walker.ClusterToTimestampMap().TryGetValue(cluster, out var actual), $"{what}: cluster {cluster} should be mapped");
            Assert.GreaterOrEqual(actual, before, $"{what}: cluster {cluster} should be treated as changed");
        }
    }

    [Test]
    public async Task Test_ExtensionRecord_UsesBaseRecordTimestamp_Async()
    {
        // A fragmented file: the base record holds the timestamps, an extension record
        // (no $STANDARD_INFORMATION) holds the second half of the data runs.
        var walker = await WalkAsync(new()
        {
            [30] = Record(0, StandardInformation(NewTime, NewTime), FileName(5), NonResident(0x80, (600, 2))),
            [31] = Record(30, NonResident(0x80, (700, 3))),
        });

        AssertClusters(walker, 600, 2, NewTime, "base record runs");
        AssertClusters(walker, 700, 3, NewTime, "extension record runs");
    }

    [Test]
    public async Task Test_ChangeTime_NewerThanModificationTime_IsUsed_Async()
    {
        // Copying a file keeps the source's modification time, but the MFT change time is updated
        var walker = await WalkAsync(new()
        {
            [30] = Record(0, StandardInformation(OldTime, NewTime), FileName(5), NonResident(0x80, (600, 2))),
        });

        AssertClusters(walker, 600, 2, NewTime, "copied file");
    }

    [Test]
    public async Task Test_DirectoryIndex_UsesNewestChildTimestamp_Async()
    {
        // The index of a directory holds copies of the children's times and sizes
        var walker = await WalkAsync(new()
        {
            [30] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0xA0, (600, 2))),
            [31] = Record(0, StandardInformation(NewTime, NewTime), FileName(30), NonResident(0x80, (610, 1))),
        });

        AssertClusters(walker, 600, 2, NewTime, "directory index");
        AssertClusters(walker, 610, 1, NewTime, "child data");
    }

    [Test]
    public async Task Test_NamedStream_IsMapped_Async()
    {
        var walker = await WalkAsync(new()
        {
            [30] = Record(0, StandardInformation(NewTime, NewTime), FileName(5), NonResident(0x80, (600, 1)), NonResident(0x80, (620, 2))),
        });

        AssertClusters(walker, 620, 2, NewTime, "second $DATA stream");
    }

    [Test]
    public async Task Test_SystemMetafileData_IsAlwaysChanged_Async()
    {
        // $Bitmap (record 6) changes on every allocation but keeps its timestamps
        var before = DateTime.UtcNow.AddSeconds(-1);
        var walker = await WalkAsync(new()
        {
            [6] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0x80, (800, 2))),
        });

        AssertClustersAreCurrent(walker, 800, 2, before, "$Bitmap");
        AssertClustersAreCurrent(walker, MftStartCluster, 10, before, "$MFT");
    }

    [Test]
    public async Task Test_RecordsBelowExtend_AreAlwaysChanged_Async()
    {
        // $Extend\$UsnJrnl and $Extend\$RmMetadata\$Txf keep their timestamps while changing
        var before = DateTime.UtcNow.AddSeconds(-1);
        var walker = await WalkAsync(new()
        {
            [11] = Record(0, StandardInformation(OldTime, OldTime), FileName(5)),
            [30] = Record(0, StandardInformation(OldTime, OldTime), FileName(11), NonResident(0x80, (820, 2))),
            [31] = Record(0, StandardInformation(OldTime, OldTime), FileName(30), NonResident(0x80, (830, 1))),
            [32] = Record(0, StandardInformation(OldTime, OldTime), FileName(5), NonResident(0x80, (840, 1))),
        });

        AssertClustersAreCurrent(walker, 820, 2, before, "$Extend child");
        AssertClustersAreCurrent(walker, 830, 1, before, "$Extend grandchild");
        AssertClusters(walker, 840, 1, OldTime, "regular file");
    }

    /// <summary>
    /// A volume with a page file, a shadow copy storage file and the VSS catalog in their usual
    /// places, and files with the same names elsewhere.
    /// </summary>
    private static Dictionary<long, byte[]> SystemFileRecords()
    {
        const string shadowStorage = "{a1b2c3d4-0000-0000-0000-000000000001}{3808876b-c176-4e48-b7ae-04046e6cc752}";
        return new()
        {
            [30] = Record(0, StandardInformation(OldTime, OldTime), FileName(5, "pagefile.sys"), NonResident(0x80, (600, 4))),
            [31] = Record(0, StandardInformation(OldTime, OldTime), FileName(5, "System Volume Information"), NonResident(0xA0, (620, 1))),
            [32] = Record(0, StandardInformation(NewTime, NewTime), FileName(31, shadowStorage), NonResident(0x80, (640, 4))),
            [33] = Record(32, NonResident(0x80, (660, 2))), // Extension record of the shadow storage file
            [34] = Record(0, StandardInformation(OldTime, OldTime), FileName(5, "data")),
            [35] = Record(0, StandardInformation(OldTime, OldTime), FileName(34, "PAGEFILE.SYS"), NonResident(0x80, (680, 1))),
            [36] = Record(0, StandardInformation(OldTime, OldTime), FileName(34, shadowStorage), NonResident(0x80, (690, 1))),
            [37] = Record(0, StandardInformation(NewTime, NewTime), FileName(31, "{3808876b-c176-4e48-b7ae-04046e6cc752}"), NonResident(0x80, (700, 2))),
        };
    }

    [Test]
    public async Task Test_SkipSystemFiles_SkipsPageFileAndShadowStorage_Async()
    {
        var walker = await WalkAsync(SystemFileRecords(), collectSkippedSystemFiles: true);

        foreach (var (start, count, what) in new[] { (600L, 4L, "pagefile.sys"), (640L, 4L, "shadow storage"), (660L, 2L, "shadow storage extension record") })
            for (var cluster = start; cluster < start + count; cluster++)
            {
                Assert.IsTrue(walker.IsClusterSkipped(cluster), $"{what}: cluster {cluster} should be skipped");
                Assert.IsFalse(walker.ClusterToTimestampMap().ContainsKey(cluster), $"{what}: cluster {cluster} should not be mapped");
            }

        Assert.IsFalse(walker.IsClusterSkipped(599));
        Assert.IsFalse(walker.IsClusterSkipped(604));
        Assert.IsFalse(walker.IsClusterSkipped(620), "System Volume Information index");
        AssertClusters(walker, 680, 1, OldTime, "pagefile.sys outside the root");
        AssertClusters(walker, 690, 1, OldTime, "shadow storage name outside System Volume Information");
        Assert.IsFalse(walker.IsClusterSkipped(700), "VSS catalog");
        AssertClusters(walker, 700, 2, NewTime, "VSS catalog");
    }

    [Test]
    public async Task Test_SkipSystemFiles_DisabledByDefault_Async()
    {
        var walker = await WalkAsync(SystemFileRecords());

        for (var cluster = 0L; cluster < 1250; cluster++)
            Assert.IsFalse(walker.IsClusterSkipped(cluster), $"cluster {cluster}");
        AssertClusters(walker, 600, 4, OldTime, "pagefile.sys");
        AssertClusters(walker, 640, 4, NewTime, "shadow storage");
    }

    [Test]
    public async Task Test_FragmentedMft_ReadsRecordsFromAllRuns_Async()
    {
        // The MFT has two runs: clusters 4-10 (records 0-27) and 200-201 (records 28-35).
        // Record 30 lives in the second run, not at MftByteOffset + 30 * RecordSize.
        var bootSectorBytes = NtfsMftWalkerTests.CreateValidBootSector();
        var bootSector = new NtfsBootSector(bootSectorBytes);
        var bitmap = new NtfsBitmap(bootSector, NtfsMftWalkerTests.CreateBitmapData([.. Enumerable.Repeat(true, (int)bootSector.TotalClusters)]));

        var image = new byte[bootSector.TotalClusters * ClusterSize];
        Record(0, StandardInformation(OldTime, OldTime), NonResident(0x80, (MftStartCluster, 7), (200, 2)))
            .CopyTo(image, MftStartCluster * ClusterSize);
        Record(0, StandardInformation(NewTime, NewTime), FileName(5), NonResident(0x80, (600, 3)))
            .CopyTo(image, 200 * ClusterSize + (30 - 28) * RecordSize);

        using var partition = new MemoryPartition(image);
        var walker = new NtfsMftWalker(partition, bootSector, bitmap);
        await walker.WalkAsync();

        AssertClusters(walker, 600, 3, NewTime, "record in the second MFT run");
    }

    /// <summary>
    /// A partition backed by a byte array.
    /// </summary>
    private sealed class MemoryPartition(byte[] data) : IPartition
    {
        public IPartitionTable PartitionTable => throw new NotSupportedException();
        public int PartitionNumber => 1;
        public PartitionType Type => PartitionType.Primary;
        public long StartOffset => 0;
        public long Size => data.Length;
        public string? Name => null;
        public FileSystemType FilesystemType => FileSystemType.NTFS;
        public Guid? VolumeGuid => null;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(data, writable: false));

        public Task<Stream> OpenWriteAsync(CancellationToken cancellationToken)
            => Task.FromException<Stream>(new NotSupportedException());

        public void Dispose() { }
    }
}
