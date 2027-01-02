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
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests listing and reading files from an XFS filesystem without mounting it.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class XfsImageBrowserTests
{
    private const int MiB = 1024 * 1024;
    /// <summary>The smallest size that mkfs.xfs accepts is 300 MiB.</summary>
    internal const long FilesystemSize = 320L * MiB;

    private string m_folder = null!;

    private string ImagePath => Path.Combine(m_folder, "fs.img");
    private string SourcePath => Path.Combine(m_folder, "source");

    internal static bool ToolsExist => OperatingSystem.IsLinux() && ExtFilesystemTests.FindTool("mkfs.xfs") != null;

    [SetUp]
    public void SetUp()
    {
        if (!ToolsExist)
            Assert.Ignore("The test needs mkfs.xfs");

        m_folder = Path.Combine(Path.GetTempPath(), "duplicati-xfsbrowse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(SourcePath);
    }

    [TearDown]
    public void TearDown()
    {
        if (m_folder != null && Directory.Exists(m_folder))
            Directory.Delete(m_folder, true);
    }

    /// <summary>
    /// Makes a filesystem from a folder. The names cannot have spaces.
    /// </summary>
    internal static void CreateFilesystem(string imagePath, string sourcePath, string options)
    {
        var description = new StringBuilder("/boot\n0 0\nd--755 0 0\n");
        void Add(string folder)
        {
            foreach (var path in Directory.GetDirectories(folder))
            {
                description.Append($"{Path.GetFileName(path)} d--755 0 0\n");
                Add(path);
            }
            foreach (var path in Directory.GetFiles(folder))
                description.Append($"{Path.GetFileName(path)} ---644 0 0 {path}\n");
            description.Append("$\n");
        }
        Add(sourcePath);

        using var prototype = new Library.Utility.TempFile();
        File.WriteAllText(prototype, description.ToString());
        using (var image = File.Create(imagePath))
            image.SetLength(FilesystemSize);
        ExtFilesystemTests.RunChecked("mkfs.xfs", ["-q", "-f", "-p", prototype, .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries), imagePath]);
    }

    private void Write(string name, byte[] data)
    {
        var path = Path.Combine(SourcePath, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    private static byte[] Data(int size)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        return data;
    }

    private async Task<XfsImageBrowser> OpenAsync(int blockSize = MiB)
    {
        var browser = new XfsImageBrowser(new ExtImageBrowserTests.FileBlockSource(ImagePath, blockSize), new ExtImageBrowserTests.FileBlockSource(ImagePath, blockSize), blockSize);
        await browser.LoadAsync(CancellationToken.None);
        return browser;
    }

    private void Patch(long position, params byte[] data)
    {
        using var image = File.OpenWrite(ImagePath);
        image.Position = position;
        image.Write(data);
    }

    private byte[] ReadImage(long position, int length)
    {
        using var image = File.OpenRead(ImagePath);
        image.Position = position;
        var data = new byte[length];
        image.ReadExactly(data);
        return data;
    }

    private XfsSuperblock ReadSuperblock() => XfsSuperblock.TryParse(ReadImage(0, XfsSuperblock.Size))!;

    [TestCase("", MiB)]
    [TestCase("", 64 * 1024)]
    [TestCase("-b size=1024", MiB)]
    [TestCase("-n size=16384", MiB)]
    [TestCase("-i size=2048", MiB)]
    [TestCase("-d agcount=3", MiB)]
    [TestCase("-m bigtime=0,reflink=0 -i nrext64=0", MiB)]
    [TestCase("-i nrext64=1", MiB)]
    [TestCase("-m crc=0", MiB)]
    [TestCase("-m crc=0 -n ftype=0 -i size=256", MiB)]
    public async Task AllFilesAreListedAndReadAsync(string options, int blockSize)
    {
        Write("empty", []);
        foreach (var size in new[] { 1, 100, 511, 512, 4095, 4096, 4097 })
            Write($"small/{size}", Data(size));
        Write("large", Data(9 * MiB + 17));
        // Folders in the inode, in one block, and in several blocks with an index of one or more levels
        foreach (var count in new[] { 3, 40, 600, 3000 })
            for (var i = 0; i < count; i++)
                Write($"folder{count}/a-file-with-a-longer-name-{i}", Encoding.UTF8.GetBytes(i.ToString()));
        Write("names/Привет,世界😀", Data(10));
        Write("names/" + new string('n', 255), Data(10));
        Write("deep/1/2/3/4/5/6/file", Data(10));
        Directory.CreateDirectory(Path.Combine(SourcePath, "empty-folder"));
        CreateFilesystem(ImagePath, SourcePath, options);

        var browser = await OpenAsync(blockSize);
        Assert.IsFalse(browser.WasInUse, "The log of a new filesystem ends with a record of an unmount");
        Assert.Greater(await ExtImageBrowserTests.CompareAsync(browser, browser.RootRecord, SourcePath, false), 3650);
        var large = await ExtImageBrowserTests.FindAsync(browser, "large");
        Assert.Less(Math.Abs((DateTime.UtcNow - large.LastModified).TotalMinutes), 10);

        Assert.AreEqual((FileSystemType.XFS, false), await RawFilesystemDetector.DetectAsync(new ExtImageBrowserTests.FileBlockSource(ImagePath, blockSize), blockSize, FilesystemSize, CancellationToken.None));
        Assert.AreEqual((FileSystemType.Unknown, false), await RawFilesystemDetector.DetectAsync(new ExtImageBrowserTests.FileBlockSource(ImagePath, blockSize), blockSize, FilesystemSize / 2, CancellationToken.None), "A part of the filesystem is not the filesystem");
    }

    /// <summary>
    /// A file with many parts has its block list in a tree. The tools make no such file without mounting, so the inode is changed.
    /// </summary>
    [TestCase("")]
    [TestCase("-m crc=0")]
    public async Task FileWithATreeOfExtentsIsReadAsync(string options)
    {
        const int blocks = 150;
        const int blockSize = 4096;
        var expected = Data(blocks * blockSize - 5);
        Write("file", expected);
        Write("node", Data(blockSize));
        CreateFilesystem(ImagePath, SourcePath, options);

        var superblock = ReadSuperblock();
        var browser = await OpenAsync();
        var inodePosition = superblock.GetInodePosition((await ExtImageBrowserTests.FindAsync(browser, "file")).RecordNumber);
        var fork = inodePosition + (superblock.IsVersion5 ? 176 : 100);
        var forkSize = superblock.InodeSize - (superblock.IsVersion5 ? 176 : 100);
        UInt128 ReadExtent(long position) => BinaryPrimitives.ReadUInt128BigEndian(ReadImage(position, 16));
        long Start(UInt128 extent) => (long)(ulong)(extent >> 21) & ((1L << 52) - 1);
        var first = ReadExtent(fork);
        Assert.AreEqual(blocks, (int)(uint)first & 0x1FFFFF, "The file has one extent");
        var nodeBlock = Start(ReadExtent(superblock.GetInodePosition((await ExtImageBrowserTests.FindAsync(browser, "node")).RecordNumber) + (fork - inodePosition)));

        // One extent for each block, where one is missing and one is not written
        var headerSize = superblock.IsVersion5 ? 72 : 24;
        var node = new byte[blockSize];
        (superblock.IsVersion5 ? "BMA3"u8 : "BMAP"u8).CopyTo(node);
        var count = 0;
        for (var i = 0; i < blocks; i++)
        {
            if (i is 20 or 30)
                expected.AsSpan(i * blockSize, blockSize).Clear();
            if (i != 20)
                BinaryPrimitives.WriteUInt128BigEndian(node.AsSpan(headerSize + count++ * 16), (UInt128)(i == 30 ? 1u : 0u) << 127 | (UInt128)(uint)i << 73 | (UInt128)(ulong)(Start(first) + i) << 21 | 1u);
        }
        BinaryPrimitives.WriteUInt16BigEndian(node.AsSpan(6), (ushort)count);
        Patch(superblock.GetBlockPosition(nodeBlock) * blockSize, node);

        var root = new byte[forkSize];
        root[1] = 1;
        root[3] = 1;
        BinaryPrimitives.WriteInt64BigEndian(root.AsSpan(4 + (forkSize - 4) / 16 * 8), nodeBlock);
        Patch(inodePosition + 5, 3);
        Patch(fork, root);

        browser = await OpenAsync();
        var file = await ExtImageBrowserTests.FindAsync(browser, "file");
        Assert.IsTrue((await ExtImageBrowserTests.ReadAsync(browser, file.RecordNumber)).AsSpan().SequenceEqual(expected));

        // The level of the node does not match the root
        Patch(superblock.GetBlockPosition(nodeBlock) * blockSize + 5, 1);
        browser = await OpenAsync();
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => ExtImageBrowserTests.ReadAsync(browser, file.RecordNumber));
    }

    [Test]
    public async Task FilesystemInUseIsReportedAsync()
    {
        Write("file", [1]);
        CreateFilesystem(ImagePath, SourcePath, "");
        var superblock = ReadSuperblock();
        var log = superblock.GetBlockPosition(superblock.LogStart) * superblock.BlockSize;
        Assert.AreEqual(0xFEEDBABE, BinaryPrimitives.ReadUInt32BigEndian(ReadImage(log, 4)));
        Assert.IsFalse((await OpenAsync()).WasInUse);

        // The record is not the one of an unmount
        Patch(log + 512 + 9, 0);
        var browser = await OpenAsync();
        Assert.IsTrue(browser.WasInUse);
        Assert.AreEqual(1, (await browser.ListFolderAsync(browser.RootRecord, CancellationToken.None)).Count);
    }

    [Test]
    public async Task DeletedFilesAndOtherNumbersAreNotFoundAsync()
    {
        Write("kept", [1]);
        Write("deleted", [2]);
        CreateFilesystem(ImagePath, SourcePath, "");
        var browser = await OpenAsync();
        var deleted = (await ExtImageBrowserTests.FindAsync(browser, "deleted")).RecordNumber;
        // The number of names of the inode
        Patch(ReadSuperblock().GetInodePosition(deleted) + 16, 0, 0, 0, 0);

        browser = await OpenAsync();
        Assert.IsNull(await ExtImageBrowserTests.TryFindAsync(browser, "deleted"));
        foreach (var number in new[] { deleted, 0, -1, long.MaxValue })
        {
            NUnit.Framework.Assert.ThrowsAsync<FileNotFoundException>(() => ExtImageBrowserTests.ReadAsync(browser, number));
            Assert.IsEmpty(await browser.ListFolderAsync(number, CancellationToken.None));
        }
    }

    [Test]
    public async Task RealtimeFilesAreRefusedAsync()
    {
        Write("file", [1]);
        CreateFilesystem(ImagePath, SourcePath, "");
        var record = (await ExtImageBrowserTests.FindAsync(await OpenAsync(), "file")).RecordNumber;
        Patch(ReadSuperblock().GetInodePosition(record) + 91, 1);
        var browser = await OpenAsync();
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => ExtImageBrowserTests.ReadAsync(browser, record));
    }

    [Test]
    public void OtherDataIsRefused()
    {
        CreateFilesystem(ImagePath, SourcePath, "");
        // An unknown feature, and then a size of the groups that is not possible
        Patch(216, 0x40);
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => OpenAsync());
        Patch(84, 0, 0, 0, 0);
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync());
        File.WriteAllBytes(ImagePath, new byte[4 * MiB]);
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync());
        NUnit.Framework.Assert.ThrowsAsync<InvalidOperationException>(() => new XfsImageBrowser(new ExtImageBrowserTests.FileBlockSource(ImagePath, MiB), new ExtImageBrowserTests.FileBlockSource(ImagePath, MiB), MiB).ListFolderAsync(128, CancellationToken.None));
    }
}
