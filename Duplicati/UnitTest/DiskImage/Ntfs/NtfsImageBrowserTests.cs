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
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.Ntfs;

#nullable enable

/// <summary>
/// Tests listing and reading files from a backed up NTFS partition, using a
/// small synthetic volume that is served block by block.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class NtfsImageBrowserTests
{
    private const int ClusterSize = 4096;
    private const int RecordSize = 1024;
    private const int BlockSize = 64 * 1024;
    private const long MftCluster = 4;
    private const int MftRecords = 36;
    private const int VolumeSize = 1024 * 1024;

    private const long DocsFolder = 24;
    private const long SmallFile = 25;
    private const long SplitFile = 26;
    private const long SplitFileExtension = 27;
    private const long DeletedFile = 28;
    private const long ShortNameFile = 29;
    private const long SparseFile = 30;
    private const long CompressedFile = 31;
    private const long PartlyWrittenFile = 32;
    private const long SystemCompressedFile = 33;

    private static readonly DateTime Modified = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);

    private byte[] m_volume = null!;
    private MemoryBlockSource m_source = null!;

    /// <summary>
    /// Serves blocks of the volume and records how the browser asks for them.
    /// </summary>
    private sealed class MemoryBlockSource(byte[] volume) : IImageBlockSource
    {
        private readonly HashSet<long> m_available = new();
        public readonly List<long[]> FetchCalls = new();
        public int ReleaseCalls;

        public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
        {
            foreach (var address in blockAddresses)
                Assert.AreEqual(0, address % BlockSize, "Fetched address must be block aligned");
            FetchCalls.Add(blockAddresses.ToArray());
            m_available.UnionWith(blockAddresses);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
        {
            Assert.IsTrue(m_available.Contains(blockAddress), $"Block {blockAddress} was read before it was fetched");
            // Blocks past the end are not in the backup
            return Task.FromResult(blockAddress < volume.Length
                ? volume.AsSpan((int)blockAddress, BlockSize).ToArray()
                : null);
        }

        public void Release()
        {
            ReleaseCalls++;
            m_available.Clear();
        }
    }

    [SetUp]
    public void SetUp()
    {
        m_volume = BuildVolume();
        m_source = new MemoryBlockSource(m_volume);
    }

    private async Task<NtfsImageBrowser> LoadAsync()
    {
        var browser = new NtfsImageBrowser(m_source, BlockSize);
        await browser.LoadAsync(CancellationToken.None);
        return browser;
    }

    private static async Task<byte[]> ReadFileAsync(NtfsImageBrowser browser, long record)
    {
        using var ms = new MemoryStream();
        await browser.CopyFileAsync(record, ms, CancellationToken.None);
        return ms.ToArray();
    }

    [Test]
    public async Task Test_NtfsImageBrowser_ListsRootAndFolders_Async()
    {
        var browser = await LoadAsync();

        // The entire MFT (16–52 KiB) shares the 64 KiB boot sector block in this fixture.
        Assert.AreEqual(1, m_source.FetchCalls.Count);
        CollectionAssert.AreEqual(new long[] { 0 }, m_source.FetchCalls[0]);
        Assert.AreEqual(1, m_source.ReleaseCalls);

        var root = browser.ListFolder(browser.RootRecord);
        CollectionAssert.AreEqual(new[] { "Docs", "Short file name.txt", "sparse.bin", "zipped.bin" }, root.Select(x => x.Name).ToArray(),
            "Folders come first, metadata files and deleted files are hidden, the DOS alias is not listed");
        Assert.IsTrue(root[0].IsDirectory);

        var docs = browser.ListFolder(DocsFolder);
        CollectionAssert.AreEqual(new[] { "a.txt", "big.bin", "partial.bin", "system.exe" }, docs.Select(x => x.Name).ToArray());
        Assert.AreEqual(Modified, docs[0].LastModified);
        Assert.AreEqual(5, docs[0].Size);
        Assert.AreEqual(10000, docs[1].Size);
    }

    [Test]
    public async Task Test_NtfsImageBrowser_FindsByPathIgnoringCase_Async()
    {
        var browser = await LoadAsync();

        Assert.AreEqual(SplitFile, browser.Find("docs\\BIG.bin")?.RecordNumber);
        Assert.AreEqual(SmallFile, browser.Find("/Docs/a.txt")?.RecordNumber);
        Assert.IsNull(browser.Find("Docs/missing.txt"));
        Assert.IsNull(browser.Find("deleted.txt"));
    }

    [Test]
    public async Task Test_NtfsImageBrowser_ReadsResidentFile_Async()
    {
        var browser = await LoadAsync();
        Assert.AreEqual("hello", Encoding.ASCII.GetString(await ReadFileAsync(browser, SmallFile)));
    }

    [Test]
    public async Task Test_NtfsImageBrowser_ReadsFileSplitAcrossRecords_Async()
    {
        var browser = await LoadAsync();
        m_source.FetchCalls.Clear();

        var data = await ReadFileAsync(browser, SplitFile);

        var expected = new byte[10000];
        // VCN 0-1 are clusters 20-21, VCN 2 is cluster 40, held by the extension record
        Array.Copy(m_volume, 20 * ClusterSize, expected, 0, 2 * ClusterSize);
        Array.Copy(m_volume, 40 * ClusterSize, expected, 2 * ClusterSize, 10000 - 2 * ClusterSize);
        CollectionAssert.AreEqual(expected, data);

        // The blocks that hold the file, and only those, are fetched in one call
        Assert.AreEqual(1, m_source.FetchCalls.Count);
        CollectionAssert.AreEquivalent(new long[] { 20 * ClusterSize / BlockSize * BlockSize, 40 * ClusterSize / BlockSize * BlockSize }, m_source.FetchCalls[0]);
    }

    [Test]
    public async Task Test_NtfsImageBrowser_ReadsSparseRunAsZeros_Async()
    {
        var browser = await LoadAsync();
        var data = await ReadFileAsync(browser, SparseFile);

        Assert.AreEqual(3 * ClusterSize, data.Length);
        CollectionAssert.AreEqual(m_volume.AsSpan(50 * ClusterSize, ClusterSize).ToArray(), data.AsSpan(0, ClusterSize).ToArray());
        Assert.IsTrue(data.AsSpan(ClusterSize, ClusterSize).ToArray().All(x => x == 0));
        CollectionAssert.AreEqual(m_volume.AsSpan(51 * ClusterSize, ClusterSize).ToArray(), data.AsSpan(2 * ClusterSize, ClusterSize).ToArray());
    }

    [Test]
    public async Task Test_NtfsImageBrowser_ReadsPastInitializedSizeAsZeros_Async()
    {
        var browser = await LoadAsync();
        m_source.FetchCalls.Clear();
        var data = await ReadFileAsync(browser, PartlyWrittenFile);

        // Only the first 1000 bytes were written; Windows returns zeros for the rest,
        // whatever the clusters hold
        Assert.AreEqual(2 * ClusterSize, data.Length);
        CollectionAssert.AreEqual(m_volume.AsSpan(70 * ClusterSize, 1000).ToArray(), data.AsSpan(0, 1000).ToArray());
        Assert.IsTrue(data.AsSpan(1000).ToArray().All(x => x == 0), "The part past the initialized size reads as zeros");

        // The block of the second run holds no initialized data and is not fetched
        Assert.AreEqual(1, m_source.FetchCalls.Count);
        CollectionAssert.AreEquivalent(new long[] { 70 * ClusterSize / BlockSize * BlockSize }, m_source.FetchCalls[0]);
    }

    [Test]
    public async Task Test_NtfsImageBrowser_RefusesCompressedFileAndFolder_Async()
    {
        var browser = await LoadAsync();
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => ReadFileAsync(browser, CompressedFile));
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => ReadFileAsync(browser, SystemCompressedFile));
        NUnit.Framework.Assert.ThrowsAsync<InvalidOperationException>(() => ReadFileAsync(browser, DocsFolder));
        NUnit.Framework.Assert.ThrowsAsync<FileNotFoundException>(() => ReadFileAsync(browser, DeletedFile));
    }

    [Test]
    public void Test_NtfsImageBrowser_RequiresLoad()
    {
        var browser = new NtfsImageBrowser(m_source, BlockSize);
        NUnit.Framework.Assert.Throws<InvalidOperationException>(() => browser.ListFolder(browser.RootRecord));
    }

    [Test]
    public async Task Test_BackupBlockSource_DistinguishesAbsentAndFailedBlocks_Async()
    {
        var calls = 0;
        using var source = new BackupBlockSource(
            new Dictionary<long, string> { [0] = "partition/0000000000000000" },
            (_, _, _) => { calls++; return Task.CompletedTask; });

        await source.FetchAsync(new long[] { BlockSize }, CancellationToken.None);
        Assert.AreEqual(0, calls, "An uncataloged block does not trigger restore");
        Assert.IsNull(await source.ReadBlockAsync(BlockSize, CancellationToken.None));

        Assert.ThrowsAsync<InvalidDataException>(() => source.FetchAsync(new long[] { 0 }, CancellationToken.None));
        Assert.AreEqual(1, calls);
    }

    #region Volume builder

    internal static byte[] BuildVolume()
    {
        var volume = new byte[VolumeSize];
        new Random(42).NextBytes(volume.AsSpan(16 * ClusterSize));

        // Boot sector
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(volume, 0x03);
        BinaryPrimitives.WriteUInt16LittleEndian(volume.AsSpan(0x0B), 512);
        volume[0x0D] = ClusterSize / 512;
        BinaryPrimitives.WriteUInt64LittleEndian(volume.AsSpan(0x28), VolumeSize / 512);
        BinaryPrimitives.WriteUInt64LittleEndian(volume.AsSpan(0x30), (ulong)MftCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(volume.AsSpan(0x38), 2);
        volume[0x40] = unchecked((byte)-10);
        volume[0x44] = unchecked((byte)-12);
        BinaryPrimitives.WriteUInt16LittleEndian(volume.AsSpan(510), 0xAA55);

        var mftClusters = MftRecords * RecordSize / ClusterSize;
        var records = new Dictionary<long, byte[]>
        {
            [0] = Record(0, 0x01, StdInfo(), FileName(5, "$MFT"),
                NonResident(0x80, 0, mftClusters - 1, Runs((MftCluster, mftClusters)), MftRecords * RecordSize)),
            [5] = Record(0, 0x03, StdInfo(), FileName(5, ".")),
            [DocsFolder] = Record(0, 0x03, StdInfo(), FileName(5, "Docs")),
            [SmallFile] = Record(0, 0x01, StdInfo(), FileName(DocsFolder, "a.txt"), Resident(0x80, Encoding.ASCII.GetBytes("hello"))),
            [SplitFile] = Record(0, 0x01, StdInfo(), FileName(DocsFolder, "big.bin"),
                NonResident(0x80, 0, 1, Runs((20, 2)), 10000)),
            [SplitFileExtension] = Record(SplitFile, 0x01, NonResident(0x80, 2, 2, Runs((40, 1)), 0)),
            [DeletedFile] = Record(0, 0x00, StdInfo(), FileName(5, "deleted.txt"), Resident(0x80, [1, 2, 3])),
            [ShortNameFile] = Record(0, 0x01, StdInfo(), FileName(5, "SHORTF~1.TXT", 2), FileName(5, "Short file name.txt", 1), Resident(0x80, [9])),
            [SparseFile] = Record(0, 0x01, StdInfo(), FileName(5, "sparse.bin"),
                NonResident(0x80, 0, 2, Runs((50, 1), (0, 1), (51, 1)), 3 * ClusterSize)),
            [CompressedFile] = Record(0, 0x01, StdInfo(), FileName(5, "zipped.bin"),
                NonResident(0x80, 0, 0, Runs((60, 1)), ClusterSize, flags: 0x0001)),
            [PartlyWrittenFile] = Record(0, 0x01, StdInfo(), FileName(DocsFolder, "partial.bin"),
                NonResident(0x80, 0, 1, Runs((70, 1), (90, 1)), 2 * ClusterSize, initializedSize: 1000)),
            // Compressed with "compact /exe": the content is sparse, and the data is in the stream WofCompressedData
            [SystemCompressedFile] = Record(0, 0x01, StdInfo(), FileName(DocsFolder, "system.exe"),
                NonResident(0x80, 0, 1, Runs((0, 2)), 2 * ClusterSize, flags: 0x8000, initializedSize: 0),
                Resident(0xC0, [0x17, 0, 0, 0x80, 16, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0])),
        };

        // Unused records are left empty, as after formatting
        var mftOffset = (int)(MftCluster * ClusterSize);
        Array.Clear(volume, mftOffset, MftRecords * RecordSize);
        foreach (var (number, record) in records)
            record.CopyTo(volume, mftOffset + number * RecordSize);

        return volume;
    }

    private static byte[] StdInfo()
    {
        var value = new byte[0x30];
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(0x08), Modified.ToFileTimeUtc());
        return Resident(0x10, value);
    }

    private static byte[] FileName(long parent, string name, byte nameSpace = 1)
    {
        var nameBytes = Encoding.Unicode.GetBytes(name);
        var value = new byte[0x42 + nameBytes.Length];
        // The sequence number in the high bits must be ignored
        BinaryPrimitives.WriteUInt64LittleEndian(value, (ulong)parent | (7UL << 48));
        value[0x40] = (byte)name.Length;
        value[0x41] = nameSpace;
        nameBytes.CopyTo(value, 0x42);
        return Resident(0x30, value);
    }

    private static byte[] Resident(uint type, byte[] value)
    {
        var length = Align8(0x18 + value.Length);
        var attribute = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, type);
        BinaryPrimitives.WriteInt32LittleEndian(attribute.AsSpan(0x04), length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x0A), 0x18);
        BinaryPrimitives.WriteInt32LittleEndian(attribute.AsSpan(0x10), value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x14), 0x18);
        value.CopyTo(attribute, 0x18);
        return attribute;
    }

    private static byte[] NonResident(uint type, long startVcn, long endVcn, byte[] runs, long realSize, ushort flags = 0, long? initializedSize = null)
    {
        var length = Align8(0x40 + runs.Length);
        var attribute = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, type);
        BinaryPrimitives.WriteInt32LittleEndian(attribute.AsSpan(0x04), length);
        attribute[0x08] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x0A), 0x40);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x0C), flags);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x10), startVcn);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x18), endVcn);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x20), 0x40);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x28), (endVcn + 1) * ClusterSize);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x30), realSize);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x38), initializedSize ?? realSize);
        runs.CopyTo(attribute, 0x40);
        return attribute;
    }

    /// <summary>
    /// Encodes data runs; a start cluster of 0 is a sparse run.
    /// </summary>
    private static byte[] Runs(params (long startCluster, long clusterCount)[] runs)
    {
        var result = new List<byte>();
        long previous = 0;
        foreach (var (start, count) in runs)
        {
            if (start == 0)
            {
                result.Add(0x01);
                result.Add((byte)count);
                continue;
            }

            var delta = start - previous;
            previous = start;
            result.Add(0x11);
            result.Add((byte)count);
            result.Add((byte)(sbyte)delta);
        }
        result.Add(0);
        return result.ToArray();
    }

    /// <summary>
    /// Builds an MFT record with an update sequence array, as written by NTFS.
    /// </summary>
    private static byte[] Record(long baseRecord, ushort flags, params byte[][] attributes)
    {
        const int usaOffset = 0x30;
        const int firstAttribute = 0x38;
        const ushort sequence = 0x0001;

        var record = new byte[RecordSize];
        Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x04), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x06), RecordSize / 512 + 1);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x14), firstAttribute);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x16), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x1C), RecordSize);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x20), baseRecord == 0 ? 0 : (ulong)baseRecord | (1UL << 48));

        var offset = firstAttribute;
        foreach (var attribute in attributes)
        {
            attribute.CopyTo(record, offset);
            offset += attribute.Length;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x18), (uint)(offset + 8));

        // Move the last two bytes of each sector to the update sequence array
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset), sequence);
        for (var i = 1; i <= RecordSize / 512; i++)
        {
            var end = i * 512 - 2;
            record.AsSpan(end, 2).CopyTo(record.AsSpan(usaOffset + i * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(end), sequence);
        }

        return record;
    }

    private static int Align8(int value) => (value + 7) & ~7;

    #endregion
}
