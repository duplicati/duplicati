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
using System.Linq;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.Ntfs;

/// <summary>
/// Tests which blocks of an NTFS partition are backed up in filesystem-parsed mode.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class NtfsBlockMetadataTests
{
    private const int BlockSize = 1024 * 1024;
    private const int SectorSize = 512;

    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FileTime = new(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    /// <summary>
    /// Creates a boot sector for a volume with the given number of sectors.
    /// </summary>
    private static NtfsBootSector BootSector(ulong totalSectors)
    {
        var data = NtfsMftWalkerTests.CreateValidBootSector();
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x28, 8), totalSectors);
        return new NtfsBootSector(data);
    }

    private static NtfsFilesystem.BlockMetadata[] Build(NtfsBootSector bootSector, long partitionSize, ISet<long> usedClusters, IEnumerable<NtfsMftWalker.ClusterRun>? runs = null)
        => NtfsFilesystem.BuildBlockMetadata(
            bootSector,
            partitionSize,
            BlockSize,
            usedClusters.Contains,
            runs ?? [],
            Now);

    private static long[] AllocatedBlocks(NtfsFilesystem.BlockMetadata[] metadata)
        => [.. Enumerable.Range(0, metadata.Length).Where(i => metadata[i].IsAllocated).Select(i => (long)i)];

    [Test]
    public void Test_BackupBootSector_InFreeLastBlock_IsBackedUp()
    {
        // 10000 sectors of volume, followed by the backup boot sector in sector 10000.
        // The last block (4 MiB - 5 MB) holds only free clusters and the backup boot sector.
        var bootSector = BootSector(10000);
        var metadata = Build(bootSector, 10001L * SectorSize, new HashSet<long> { 0 });

        Assert.AreEqual(5, metadata.Length);
        CollectionAssert.AreEqual(new long[] { 0, 4 }, AllocatedBlocks(metadata));
        Assert.AreEqual(Now, metadata[4].LastModified, "The backup boot sector must always be read again");
    }

    [Test]
    public void Test_BackupBootSector_AtStartOfBlock_IsBackedUp()
    {
        // The volume ends exactly at 4 MiB, so the backup boot sector is the only
        // sector of the last block, which lies entirely beyond the volume.
        var bootSector = BootSector(4L * BlockSize / SectorSize);
        var metadata = Build(bootSector, 4L * BlockSize + SectorSize, new HashSet<long> { 0 });

        Assert.AreEqual(5, metadata.Length);
        CollectionAssert.AreEqual(new long[] { 0, 4 }, AllocatedBlocks(metadata));
    }

    [Test]
    public void Test_BackupBootSector_OutsidePartition_IsIgnored()
    {
        // The partition is not larger than the volume, so there is no backup boot sector to keep.
        var bootSector = BootSector(10000);
        var metadata = Build(bootSector, 10000L * SectorSize, new HashSet<long> { 0 });

        CollectionAssert.AreEqual(new long[] { 0 }, AllocatedBlocks(metadata));
    }

    [Test]
    public void Test_SpaceAfterBackupBootSector_IsNotBackedUp()
    {
        // The partition is two blocks larger than the volume. Only the block with the
        // backup boot sector is kept; the unused space after it is not.
        var bootSector = BootSector(4L * BlockSize / SectorSize);
        var metadata = Build(bootSector, 6L * BlockSize, new HashSet<long> { 0 });

        Assert.AreEqual(6, metadata.Length);
        CollectionAssert.AreEqual(new long[] { 0, 4 }, AllocatedBlocks(metadata));
        Assert.AreEqual(DateTime.UnixEpoch, metadata[5].LastModified);
    }

    [Test]
    public void Test_UsedClusters_AreBackedUp_WithTheirTimestamp()
    {
        // Cluster 300 is in block 1 (each 1 MiB block holds 256 clusters of 4 KiB).
        var bootSector = BootSector(10000);
        var metadata = Build(bootSector, 10001L * SectorSize, new HashSet<long> { 0, 300 }, [new(300, 1, FileTime, 0)]);

        CollectionAssert.AreEqual(new long[] { 0, 1, 4 }, AllocatedBlocks(metadata));
        Assert.That(metadata[1].LastModified, Is.InRange(FileTime, FileTime.AddSeconds(2)));
        Assert.IsFalse(metadata[2].IsAllocated);
        Assert.IsFalse(metadata[3].IsAllocated);
    }

    /// <summary>
    /// Gets the timestamp of block 1 when it only holds the clusters of the given runs
    /// </summary>
    private static DateTime BlockTime(params NtfsMftWalker.ClusterRun[] runs)
        => Build(BootSector(10000), 10001L * SectorSize, runs.SelectMany(x => Enumerable.Range((int)x.Start, (int)x.Count)).Select(x => (long)x).ToHashSet(), runs)[1].LastModified;

    [Test]
    public void Test_ChangeNextToANewerFile_ChangesTheTimestamp()
    {
        var newer = new NtfsMftWalker.ClusterRun(300, 4, FileTime.AddYears(1), 1);
        var before = BlockTime(newer, new(310, 2, FileTime, 2));

        Assert.AreEqual(before, BlockTime(newer, new(310, 2, FileTime, 2)), "An unchanged block is not read again");
        Assert.AreEqual(before, BlockTime(new(310, 2, FileTime, 2), newer), "The order of the runs does not matter");
        Assert.AreNotEqual(before, BlockTime(newer, new(310, 2, FileTime.AddDays(1), 3)), "The file was changed");
        Assert.AreNotEqual(before, BlockTime(newer), "The file was deleted");
        Assert.AreNotEqual(before, BlockTime(newer, new(311, 2, FileTime, 2)), "The file was moved");
    }

    [Test]
    public void Test_OverlappingRuns_UseTheNewestTimestamp()
    {
        var time = BlockTime(new(300, 4, FileTime, 1), new(302, 4, FileTime.AddDays(1), 2));

        Assert.That(time, Is.InRange(FileTime.AddDays(1), FileTime.AddDays(1).AddSeconds(2)));
    }

    [Test]
    public void Test_LastPossibleTimestamp_IsAccepted()
    {
        var last = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

        Assert.AreNotEqual(BlockTime(new NtfsMftWalker.ClusterRun(300, 1, last, 1)), BlockTime(new NtfsMftWalker.ClusterRun(300, 1, last, 2)));
    }

    [Test]
    public void Test_ClusterWithoutARun_IsAlwaysRead()
    {
        var metadata = Build(BootSector(10000), 10001L * SectorSize, new HashSet<long> { 0, 300, 301 }, [new(300, 1, FileTime, 0)]);

        Assert.AreEqual(Now, metadata[1].LastModified);
    }

    [Test]
    public void Test_RunOutsideTheVolume_IsIgnored()
    {
        // 10000 sectors are 1250 clusters
        var metadata = Build(BootSector(10000), 10001L * SectorSize, new HashSet<long> { 0, 300 }, [new(300, 1, FileTime, 0), new(1240, long.MaxValue / 2, FileTime, 0), new(-5, 3, FileTime, 0)]);

        CollectionAssert.AreEqual(new long[] { 0, 1, 4 }, AllocatedBlocks(metadata));
    }
}
