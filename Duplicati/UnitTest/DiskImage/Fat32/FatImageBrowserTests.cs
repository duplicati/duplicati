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
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.Fat32;

/// <summary>
/// Tests listing and reading files from a backed up FAT32 partition, using a
/// small synthetic volume that is served block by block.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class FatImageBrowserTests
{
    private const int SectorSize = 512;
    private const int ClusterSize = SectorSize;
    private const int ReservedSectors = 32;
    private const int FatSectors = 16;
    private const int TotalSectors = 2048;
    private const int VolumeSize = TotalSectors * SectorSize;
    private const int DataStart = (ReservedSectors + 2 * FatSectors) * SectorSize;
    private const int BlockSize = 4096;

    private static readonly DateTime Modified = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);
    private const ushort ModifiedDate = (2026 - 1980) << 9 | 12 << 5 | 1;
    private const ushort ModifiedTime = 10 << 11 | 30 << 5;

    private const uint RootCluster = 2;
    private const uint RootSecondCluster = 40;
    private const uint EfiCluster = 4;
    private const uint BootCluster = 5;
    private const uint LongFileCluster = 10;
    private const uint ReadmeCluster = 12;
    private const uint SpanningCluster = 14;
    private const uint BootLoaderCluster = 20;
    private const uint BrokenCluster = 22;

    private const int LongFileSize = 1300;
    private const int BootLoaderSize = 1024;

    private byte[] m_volume = null!;
    private MemoryBlockSource m_source = null!;

    /// <summary>
    /// Serves blocks of the volume and records how the browser asks for them.
    /// </summary>
    private sealed class MemoryBlockSource(byte[] volume) : IImageBlockSource
    {
        private readonly HashSet<long> m_available = new();
        public readonly List<long[]> FetchCalls = new();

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
            return Task.FromResult<byte[]?>(volume.AsSpan((int)blockAddress, BlockSize).ToArray());
        }

        public void Release() => m_available.Clear();
    }

    [SetUp]
    public void SetUp()
    {
        m_volume = BuildVolume();
        m_source = new MemoryBlockSource(m_volume);
    }

    private async Task<FatImageBrowser> LoadAsync()
    {
        var browser = new FatImageBrowser(m_source, BlockSize);
        await browser.LoadAsync(CancellationToken.None);
        return browser;
    }

    private static async Task<byte[]> ReadFileAsync(FatImageBrowser browser, long record)
    {
        using var ms = new MemoryStream();
        await browser.CopyFileAsync(record, ms, CancellationToken.None);
        return ms.ToArray();
    }

    private static long ClusterOffset(uint cluster) => DataStart + (cluster - 2) * (long)ClusterSize;

    [Test]
    public async Task Test_FatImageBrowser_ListsRootWithLongAndShortNames_Async()
    {
        var browser = await LoadAsync();

        var root = browser.ListFolder(browser.RootRecord);
        CollectionAssert.AreEqual(
            new[] { "EFI", "BADSUM~1.TXT", "empty.txt", "Long file name.txt", "readme.txt", "Spanning name.txt" },
            root.Select(x => x.Name).ToArray(),
            "Folders come first; the volume label and deleted entries are hidden; a long name with a wrong checksum falls back to the short name; the lowercase flags apply to short names");
        Assert.IsTrue(root[0].IsDirectory);
        Assert.AreEqual(0, root[0].Size);

        var longFile = root.Single(x => x.Name == "Long file name.txt");
        Assert.AreEqual(LongFileSize, longFile.Size);
        Assert.AreEqual(Modified, longFile.LastModified);
        Assert.AreEqual(FatImageBrowser.RootDirectoryRecord, longFile.ParentRecord);
        Assert.AreEqual(ClusterOffset(RootCluster) + 4 * 32, longFile.RecordNumber, "An entry is numbered by the offset of its short directory entry");

        // The entry after the cluster boundary of the root folder has its long name in the cluster before
        Assert.AreEqual(ClusterOffset(RootSecondCluster), root.Single(x => x.Name == "Spanning name.txt").RecordNumber);
    }

    [Test]
    public async Task Test_FatImageBrowser_ListsNestedFoldersAndStopsAtLoops_Async()
    {
        var browser = await LoadAsync();

        var efi = browser.Find("efi");
        Assert.IsNotNull(efi);
        var boot = browser.ListFolder(efi!.RecordNumber);
        CollectionAssert.AreEqual(new[] { "BOOT" }, boot.Select(x => x.Name).ToArray(), "The . and .. entries are hidden");

        var loader = browser.Find("EFI/Boot/bootx64.efi");
        Assert.IsNotNull(loader);
        Assert.AreEqual(BootLoaderSize, loader!.Size);
        Assert.AreEqual(boot[0].RecordNumber, loader.ParentRecord);

        // LOOP points back to the EFI folder; it is listed, but its content is not read twice
        var loop = browser.Find("EFI/BOOT/LOOP");
        Assert.IsNotNull(loop);
        Assert.IsTrue(loop!.IsDirectory);
        Assert.AreEqual(0, browser.ListFolder(loop.RecordNumber).Count);
        Assert.IsNull(browser.Find("EFI/BOOT/missing.efi"));
    }

    [Test]
    public async Task Test_FatImageBrowser_ReadsFragmentedFileInOneFetch_Async()
    {
        var browser = await LoadAsync();
        m_source.FetchCalls.Clear();

        var data = await ReadFileAsync(browser, browser.Find("Long file name.txt")!.RecordNumber);

        // Clusters 10 and 11 are consecutive, cluster 30 holds the rest
        var expected = new byte[LongFileSize];
        Array.Copy(m_volume, ClusterOffset(LongFileCluster), expected, 0, 2 * ClusterSize);
        Array.Copy(m_volume, ClusterOffset(30), expected, 2 * ClusterSize, LongFileSize - 2 * ClusterSize);
        CollectionAssert.AreEqual(expected, data);

        Assert.AreEqual(1, m_source.FetchCalls.Count, "The blocks of the file are fetched in one call");
        CollectionAssert.AreEquivalent(new[] { ClusterOffset(LongFileCluster) / BlockSize * BlockSize, ClusterOffset(30) / BlockSize * BlockSize }, m_source.FetchCalls[0]);
    }

    [Test]
    public async Task Test_FatImageBrowser_ReadsSmallNestedAndEmptyFiles_Async()
    {
        var browser = await LoadAsync();

        Assert.AreEqual("hello", Encoding.ASCII.GetString(await ReadFileAsync(browser, browser.Find("readme.txt")!.RecordNumber)));
        CollectionAssert.AreEqual(m_volume.AsSpan((int)ClusterOffset(BootLoaderCluster), BootLoaderSize).ToArray(),
            await ReadFileAsync(browser, browser.Find("EFI/BOOT/BOOTX64.EFI")!.RecordNumber));

        m_source.FetchCalls.Clear();
        Assert.AreEqual(0, (await ReadFileAsync(browser, browser.Find("empty.txt")!.RecordNumber)).Length);
        Assert.AreEqual(0, m_source.FetchCalls.Count, "An empty file has no clusters to fetch");
    }

    [Test]
    public async Task Test_FatImageBrowser_RefusesBrokenFileFolderAndUnknownEntry_Async()
    {
        var browser = await LoadAsync();
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => ReadFileAsync(browser, browser.Find("EFI/BOOT/BROKEN.BIN")!.RecordNumber),
            "A file whose cluster chain is shorter than its size is not returned cut short");
        NUnit.Framework.Assert.ThrowsAsync<InvalidOperationException>(() => ReadFileAsync(browser, browser.Find("EFI")!.RecordNumber));
        NUnit.Framework.Assert.ThrowsAsync<FileNotFoundException>(() => ReadFileAsync(browser, ClusterOffset(RootCluster) + 5 * 32));
    }

    [Test]
    public void Test_FatImageBrowser_RejectsOtherFileSystems()
    {
        var browser = new FatImageBrowser(new MemoryBlockSource(new byte[VolumeSize]), BlockSize);
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => browser.LoadAsync(CancellationToken.None));
    }

    [Test]
    public void Test_FatImageBrowser_RequiresLoad()
    {
        var browser = new FatImageBrowser(m_source, BlockSize);
        NUnit.Framework.Assert.Throws<InvalidOperationException>(() => browser.ListFolder(browser.RootRecord));
    }

    #region Volume builder

    /// <summary>
    /// Builds a 1 MiB FAT32 volume with 512 byte clusters:
    /// <code>
    /// /                     root folder in clusters 2 and 40
    ///   EFI/BOOT/BOOTX64.EFI 1024 bytes in clusters 20-21
    ///   EFI/BOOT/LOOP        a folder entry that points back to EFI
    ///   EFI/BOOT/BROKEN.BIN  2000 bytes, but only cluster 22 in its chain
    ///   Long file name.txt   1300 bytes in clusters 10, 11 and 30
    ///   readme.txt           "hello", a short name with the lowercase flags
    ///   empty.txt            no clusters
    ///   BADSUM~1.TXT         a long name with a wrong checksum
    ///   Spanning name.txt    its long name ends in cluster 2, its short entry is in cluster 40
    /// </code>
    /// </summary>
    internal static byte[] BuildVolume()
    {
        var volume = new byte[VolumeSize];
        // Content that differs per byte, so a wrong offset shows
        for (var i = DataStart; i < volume.Length; i++)
            volume[i] = (byte)(i * 7 + i / 512);

        var boot = volume.AsSpan(0, SectorSize);
        boot[0] = 0xEB;
        boot[1] = 0x58;
        boot[2] = 0x90;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[0x0B..], SectorSize);
        boot[0x0D] = ClusterSize / SectorSize;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[0x0E..], ReservedSectors);
        boot[0x10] = 2;
        boot[0x15] = 0xF8;
        BinaryPrimitives.WriteUInt32LittleEndian(boot[0x20..], TotalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[0x24..], FatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[0x2C..], RootCluster);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[0x30..], 1);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(boot[0x52..]);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[510..], 0xAA55);

        var fat = new Dictionary<uint, uint>
        {
            [0] = 0x0FFFFFF8, [1] = 0x0FFFFFFF,
            [RootCluster] = RootSecondCluster, [RootSecondCluster] = 0x0FFFFFFF,
            [EfiCluster] = 0x0FFFFFFF, [BootCluster] = 0x0FFFFFFF,
            [LongFileCluster] = 11, [11] = 30, [30] = 0x0FFFFFFF,
            [ReadmeCluster] = 0x0FFFFFFF, [SpanningCluster] = 0x0FFFFFFF,
            [BootLoaderCluster] = 21, [21] = 0x0FFFFFFF,
            [BrokenCluster] = 0x0FFFFFFF,
        };
        for (var copy = 0; copy < 2; copy++)
        {
            var start = (ReservedSectors + copy * FatSectors) * SectorSize;
            Array.Clear(volume, start, FatSectors * SectorSize);
            foreach (var (cluster, next) in fat)
                BinaryPrimitives.WriteUInt32LittleEndian(volume.AsSpan(start + (int)cluster * 4), next);
        }

        Encoding.ASCII.GetBytes("hello").CopyTo(volume, ClusterOffset(ReadmeCluster));

        // Root folder: first cluster
        var root = new List<byte[]>
        {
            Entry("MYDISK     ", 0x08, 0, 0),
            Entry("EFI        ", 0x10, EfiCluster, 0),
        };
        root.AddRange(LongName("Long file name.txt", "LONGFI~1TXT"));
        root.Add(Entry("LONGFI~1TXT", 0x20, LongFileCluster, LongFileSize));
        root.Add(Deleted(Entry("GONE    TXT", 0x20, 50, 10)));
        root.Add(Entry("README  TXT", 0x20, ReadmeCluster, 5, caseFlags: 0x18));
        root.Add(Entry("EMPTY   TXT", 0x20, 0, 0, caseFlags: 0x18));
        var badChecksum = LongName("Wrong name.txt", "BADSUM~1TXT");
        foreach (var part in badChecksum)
            part[0x0D] ^= 0xFF;
        root.AddRange(badChecksum);
        root.Add(Entry("BADSUM~1TXT", 0x20, ReadmeCluster, 5));
        while (root.Count < ClusterSize / 32 - 2)
            root.Add(Deleted(Entry("PADDING BIN", 0x20, 0, 0)));
        var spanning = LongName("Spanning name.txt", "SPANNI~1TXT");
        Assert.AreEqual(2, spanning.Count);
        root.AddRange(spanning);
        WriteFolder(volume, RootCluster, root);
        // Root folder: second cluster, then the end of the folder
        WriteFolder(volume, RootSecondCluster, [Entry("SPANNI~1TXT", 0x20, SpanningCluster, 2), new byte[32]]);

        WriteFolder(volume, EfiCluster, [Entry(".          ", 0x10, EfiCluster, 0), Entry("..         ", 0x10, 0, 0), Entry("BOOT       ", 0x10, BootCluster, 0), new byte[32]]);
        WriteFolder(volume, BootCluster,
        [
            Entry(".          ", 0x10, BootCluster, 0),
            Entry("..         ", 0x10, EfiCluster, 0),
            Entry("BOOTX64 EFI", 0x20, BootLoaderCluster, BootLoaderSize),
            Entry("LOOP       ", 0x10, EfiCluster, 0),
            Entry("BROKEN  BIN", 0x20, BrokenCluster, 2000),
            new byte[32],
        ]);
        return volume;
    }

    private static void WriteFolder(byte[] volume, uint cluster, IReadOnlyList<byte[]> entries)
    {
        Assert.LessOrEqual(entries.Count * 32, ClusterSize);
        for (var i = 0; i < entries.Count; i++)
            entries[i].CopyTo(volume, ClusterOffset(cluster) + i * 32);
    }

    private static byte[] Entry(string shortName, byte attributes, uint cluster, uint size, byte caseFlags = 0)
    {
        var entry = new byte[32];
        Encoding.ASCII.GetBytes(shortName).CopyTo(entry, 0);
        entry[0x0B] = attributes;
        entry[0x0C] = caseFlags;
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x14), (ushort)(cluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x16), ModifiedTime);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x18), ModifiedDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x1A), (ushort)cluster);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x1C), size);
        return entry;
    }

    private static byte[] Deleted(byte[] entry)
    {
        entry[0] = 0xE5;
        return entry;
    }

    /// <summary>
    /// Builds the long name entries for a name, in the order they are stored: the last part first.
    /// </summary>
    private static List<byte[]> LongName(string name, string shortName)
    {
        byte checksum = 0;
        foreach (var b in Encoding.ASCII.GetBytes(shortName))
            checksum = (byte)(((checksum & 1) << 7) + (checksum >> 1) + b);

        var count = (name.Length + 12) / 13;
        var chars = new ushort[count * 13];
        Array.Fill(chars, (ushort)0xFFFF);
        for (var i = 0; i < name.Length; i++)
            chars[i] = name[i];
        if (name.Length < chars.Length)
            chars[name.Length] = 0;

        var entries = new List<byte[]>();
        for (var sequence = count; sequence >= 1; sequence--)
        {
            var entry = new byte[32];
            entry[0] = (byte)(sequence | (sequence == count ? 0x40 : 0));
            entry[0x0B] = 0x0F;
            entry[0x0D] = checksum;
            var position = (sequence - 1) * 13;
            foreach (var (from, length) in new[] { (1, 5), (14, 6), (28, 2) })
                for (var c = 0; c < length; c++)
                    BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(from + c * 2), chars[position++]);
            entries.Add(entry);
        }
        return entries;
    }

    #endregion
}
