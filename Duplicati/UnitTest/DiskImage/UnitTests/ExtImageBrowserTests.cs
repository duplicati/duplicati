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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests listing and reading files from ext2, ext3 and ext4 filesystems, which are made
/// from a folder with the tools from e2fsprogs. These need no root access on a file.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class ExtImageBrowserTests
{
    private const int MiB = 1024 * 1024;
    private const long FilesystemSize = 64L * MiB;
    private const int LargeFolderFiles = 600;

    private string m_folder = null!;

    private string ImagePath => Path.Combine(m_folder, "fs.img");
    private string SourcePath => Path.Combine(m_folder, "source");

    [SetUp]
    public void SetUp()
    {
        if (!ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        m_folder = Path.Combine(Path.GetTempPath(), "duplicati-extbrowse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(SourcePath);
    }

    [TearDown]
    public void TearDown()
    {
        if (m_folder != null && Directory.Exists(m_folder))
            Directory.Delete(m_folder, true);
    }

    internal static bool ToolsExist => OperatingSystem.IsLinux() && ExtFilesystemTests.FindTool("mke2fs") != null && ExtFilesystemTests.FindTool("debugfs") != null;

    /// <summary>
    /// Makes a filesystem from a folder. The unused space is filled with junk, so it cannot pass for zeros.
    /// </summary>
    internal static void CreateFilesystem(string imagePath, string sourcePath, string options, long size)
    {
        using (var image = File.Create(imagePath))
        {
            var junk = new byte[MiB];
            Array.Fill(junk, (byte)0xA5);
            for (var i = 0; i < size / MiB; i++)
                image.Write(junk);
        }
        ExtFilesystemTests.RunChecked("mke2fs", [.. options.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-q", "-F", "-d", sourcePath, imagePath]);
    }

    /// <summary>
    /// Reads blocks from an image file, and checks that they are fetched first.
    /// </summary>
    internal sealed class FileBlockSource(string path, int blockSize) : IImageBlockSource
    {
        private readonly HashSet<long> m_available = new();
        public int FetchCount;
        /// <summary>A fetch does not end before this task.</summary>
        public Task Gate = Task.CompletedTask;
        /// <summary>Completes when the first fetch starts.</summary>
        public readonly TaskCompletionSource FetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
        {
            Assert.IsTrue(blockAddresses.All(x => x % blockSize == 0), "The addresses must be aligned");
            FetchCount++;
            m_available.UnionWith(blockAddresses);
            FetchStarted.TrySetResult();
            return Gate;
        }

        public async Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
        {
            Assert.IsTrue(m_available.Contains(blockAddress), $"Block {blockAddress} was read before it was fetched");
            await using var stream = File.OpenRead(path);
            stream.Position = blockAddress;
            var data = new byte[Math.Min(blockSize, stream.Length - blockAddress)];
            await stream.ReadExactlyAsync(data, cancellationToken);
            return data;
        }

        public void Release() => m_available.Clear();
    }

    private async Task<(ExtImageBrowser Browser, FileBlockSource Source)> OpenAsync(int blockSize)
    {
        var source = new FileBlockSource(ImagePath, blockSize);
        var browser = new ExtImageBrowser(source, new FileBlockSource(ImagePath, blockSize), blockSize);
        await browser.LoadAsync(CancellationToken.None);
        return (browser, source);
    }

    internal static async Task<byte[]> ReadAsync(IImageBrowser browser, long record)
    {
        using var stream = new MemoryStream();
        await browser.CopyFileAsync(record, stream, CancellationToken.None);
        return stream.ToArray();
    }

    /// <summary>
    /// Finds an entry by its path, such as "etc/fstab".
    /// </summary>
    /// <returns>The entry, or null if it is not found.</returns>
    internal static async Task<ImageBrowseEntry?> TryFindAsync(IImageBrowser browser, string path)
    {
        var current = new ImageBrowseEntry(browser.RootRecord, browser.RootRecord, "", true, 0, DateTime.UnixEpoch);
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = current.IsDirectory
                ? (await browser.ListFolderAsync(current.RecordNumber, CancellationToken.None)).FirstOrDefault(x => x.Name == part)
                : null;
            if (entry == null)
                return null;
            current = entry;
        }

        return current;
    }

    internal static async Task<ImageBrowseEntry> FindAsync(IImageBrowser browser, string path)
        => await TryFindAsync(browser, path) ?? throw new FileNotFoundException(path);

    /// <summary>
    /// Compares all files and folders with the folder the filesystem was made from.
    /// </summary>
    /// <returns>The number of files and folders.</returns>
    internal static async Task<int> CompareAsync(IImageBrowser browser, long record, string folder, bool compareTimes = true)
    {
        var count = 0;
        var entries = await browser.ListFolderAsync(record, CancellationToken.None);
        var expected = new DirectoryInfo(folder).EnumerateFileSystemInfos().Where(x => x.LinkTarget == null && x.Name != "lost+found").ToDictionary(x => x.Name);
        CollectionAssert.AreEquivalent(expected.Keys, entries.Select(x => x.Name).Where(x => x != "lost+found"), folder);

        foreach (var entry in entries.Where(x => x.Name != "lost+found"))
        {
            count++;
            var info = expected[entry.Name];
            Assert.AreEqual(info is DirectoryInfo, entry.IsDirectory, info.FullName);
            Assert.AreEqual(record, entry.ParentRecord);
            // Older versions of mke2fs store whole seconds
            if (compareTimes)
                Assert.Less(Math.Abs((info.LastWriteTimeUtc - entry.LastModified).TotalSeconds), 1.0, info.FullName);
            if (entry.IsDirectory)
                count += await CompareAsync(browser, entry.RecordNumber, info.FullName, compareTimes);
            else
            {
                Assert.AreEqual(((FileInfo)info).Length, entry.Size, info.FullName);
                var content = await ReadAsync(browser, entry.RecordNumber);
                Assert.IsTrue(content.AsSpan().SequenceEqual(File.ReadAllBytes(info.FullName)), $"The content of {info.FullName} is not the same");
            }
        }
        return count;
    }

    private void Write(string name, byte[] data)
    {
        var path = Path.Combine(SourcePath, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    /// <summary>
    /// Makes files that are stored in different ways.
    /// </summary>
    /// <param name="endWithHole">True to make a file that ends with a hole.</param>
    private void CreateSource(bool endWithHole)
    {
        var random = new Random(4711);
        byte[] Data(int size)
        {
            var data = new byte[size];
            random.NextBytes(data);
            return data;
        }

        Write("empty", []);
        Write("one", Data(1));
        // Around the size that fits in the inode
        foreach (var size in new[] { 59, 60, 61, 100, 150, 1023, 1024, 1025, 4096, 4097 })
            Write($"small/{size}", Data(size));
        // Past the blocks that are listed in the inode, and in the first and the second level of the block map
        Write("large/direct", Data(12 * 1024));
        Write("large/first", Data(200 * 1024 + 1));
        Write("large/second", Data(9 * MiB + 17));
        for (var i = 0; i < LargeFolderFiles; i++)
            Write($"many/a file with a longer name, number {i}", Encoding.UTF8.GetBytes(i.ToString()));
        Write("names/Привет, 世界 😀", Data(10));
        Write("names/dev\\x2ddisk", Data(10));
        Write("names/line\nbreak", Data(10));
        Write("names/" + new string('n', 255), Data(10));
        Write("deep/1/2/3/4/5/6/file", Data(10));
        Directory.CreateDirectory(Path.Combine(SourcePath, "empty folder"));

        // Holes, with so many parts that the list does not fit in the inode
        using (var stream = File.Create(Path.Combine(SourcePath, "holes")))
        {
            for (var i = 0; i < 1500; i++)
            {
                stream.Position = i * 8192L;
                stream.Write(Data(4096));
            }
            if (endWithHole)
                stream.SetLength(stream.Length + 3 * MiB + 5);
        }

        File.CreateSymbolicLink(Path.Combine(SourcePath, "link"), "one");
        File.SetLastWriteTimeUtc(Path.Combine(SourcePath, "one"), new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(Path.Combine(SourcePath, "small", "60"), new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    // The features are given one by one, as their defaults depend on the version of mke2fs
    [TestCase("-t ext4", MiB)]
    [TestCase("-t ext4", 64 * 1024)]
    [TestCase("-t ext4 -b 1024 -I 128", MiB)]
    [TestCase("-t ext4 -b 1024 -O inline_data -I 256", MiB)]
    [TestCase("-t ext4 -b 4096 -O inline_data -I 1024", MiB)]
    [TestCase("-t ext4 -b 1024 -O 64bit,meta_bg,^resize_inode,^flex_bg", MiB)]
    [TestCase("-t ext4 -b 1024 -O ^64bit,^metadata_csum", MiB)]
    [TestCase("-t ext4 -b 4096 -O bigalloc -C 16384", MiB)]
    [TestCase("-t ext3 -b 1024", MiB)]
    [TestCase("-t ext3 -b 4096", MiB)]
    [TestCase("-t ext2 -b 1024 -I 128 -O ^filetype", MiB)]
    [TestCase("-t ext2 -b 4096", MiB)]
    public async Task AllFilesAreListedAndReadAsync(string options, int blockSize)
    {
        // With inline_data, mke2fs stores a size without the hole at the end
        CreateSource(!options.Contains("inline_data"));
        CreateFilesystem(ImagePath, SourcePath, options + " -N 2048", FilesystemSize);

        var (browser, _) = await OpenAsync(blockSize);
        // The large folder and its files, 34 others
        Assert.Greater(await CompareAsync(browser, browser.RootRecord, SourcePath), LargeFolderFiles + 30);
        Assert.IsNull(await TryFindAsync(browser, "link"), "Symbolic links are not listed");
        Assert.AreEqual(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), (await FindAsync(browser, "one")).LastModified);
    }

    [Test]
    public async Task ListingReadsOnlyTheFolderAsync()
    {
        CreateSource(true);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4 -N 2048", FilesystemSize);

        var (browser, source) = await OpenAsync(MiB);
        Assert.AreEqual(1, source.FetchCount, "The superblock and the group descriptors are in the first block of the backup");

        source.FetchCount = 0;
        var root = await browser.ListFolderAsync(browser.RootRecord, CancellationToken.None);
        // Blocks of the backup that were read before are kept, so there can be nothing to fetch
        Assert.That(source.FetchCount, Is.InRange(0, 3));

        source.FetchCount = 0;
        Assert.AreSame(root, await browser.ListFolderAsync(browser.RootRecord, CancellationToken.None));
        Assert.AreEqual(0, source.FetchCount, "A folder is read once");
        CollectionAssert.AreEqual(root.OrderByDescending(x => x.IsDirectory).Select(x => x.Name), root.Select(x => x.Name), "Folders come first");
    }

    [Test]
    public async Task FoldersAreListedWhileAFileIsCopiedAsync()
    {
        CreateSource(true);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4 -N 2048", FilesystemSize);

        var gate = new TaskCompletionSource();
        var content = new FileBlockSource(ImagePath, MiB) { Gate = gate.Task };
        var browser = new ExtImageBrowser(new FileBlockSource(ImagePath, MiB), content, MiB);
        await browser.LoadAsync(CancellationToken.None);
        var file = await FindAsync(browser, "large/second");

        var copy = ReadAsync(browser, file.RecordNumber);
        try
        {
            await content.FetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // This folder was not listed before, so it is read from the backup
            var many = await FindAsync(browser, "many").WaitAsync(TimeSpan.FromSeconds(30));
            var entries = await browser.ListFolderAsync(many.RecordNumber, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(LargeFolderFiles, entries.Count);
            Assert.AreEqual(1, content.FetchCount, "The file is still being fetched");
            Assert.IsFalse(copy.IsCompleted);
        }
        finally
        {
            gate.SetResult();
        }
        Assert.IsTrue((await copy).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(SourcePath, "large", "second"))));
    }

    [Test]
    public async Task AllocatedBlocksThatWereNotWrittenAreZerosAsync()
    {
        Write("file", [1, 2, 3]);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4 -b 4096", FilesystemSize);
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "fallocate /file 1 9", ImagePath);
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "set_inode_field /file size 40000", ImagePath);

        var (browser, _) = await OpenAsync(MiB);
        var expected = new byte[40000];
        new byte[] { 1, 2, 3 }.CopyTo(expected, 0);
        CollectionAssert.AreEqual(expected, await ReadAsync(browser, (await FindAsync(browser, "file")).RecordNumber));
    }

    [Test]
    public async Task DeletedFilesAndOtherNumbersAreNotFoundAsync()
    {
        Write("kept", [1]);
        Write("deleted", [2]);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4", FilesystemSize);
        var (before, _) = await OpenAsync(MiB);
        var deleted = (await FindAsync(before, "deleted")).RecordNumber;
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "rm /deleted", ImagePath);

        var (browser, _) = await OpenAsync(MiB);
        Assert.IsNull(await TryFindAsync(browser, "deleted"));
        foreach (var number in new[] { deleted, 0, -1, long.MaxValue })
        {
            NUnit.Framework.Assert.ThrowsAsync<FileNotFoundException>(() => ReadAsync(browser, number));
            Assert.IsEmpty(await browser.ListFolderAsync(number, CancellationToken.None));
        }
        Assert.IsEmpty(await browser.ListFolderAsync((await FindAsync(browser, "kept")).RecordNumber, CancellationToken.None), "A file is not a folder");
        NUnit.Framework.Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(browser, browser.RootRecord));
    }

    [Test]
    public async Task EncryptedEntriesAreRefusedAsync()
    {
        Write("sub/file", [1]);
        Write("file", [2]);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4", FilesystemSize);
        // The flags of extents and encryption
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "set_inode_field /sub flags 0x80800", ImagePath);
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "set_inode_field /file flags 0x80800", ImagePath);

        var (browser, _) = await OpenAsync(MiB);
        var folder = await FindAsync(browser, "sub");
        var file = await FindAsync(browser, "file");
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => browser.ListFolderAsync(folder.RecordNumber, CancellationToken.None));
        NUnit.Framework.Assert.ThrowsAsync<NotSupportedException>(() => ReadAsync(browser, file.RecordNumber));
    }

    [Test]
    public async Task DamagedBlockListsAreRefusedAsync([Values("block[0] 0", "block[2] 99999999", "block[5] 99999999")] string change)
    {
        // The numbers in the inode are the header of the extents (0 to 2), and the first extent
        // Zeros would be stored as a hole
        Write("file", Enumerable.Repeat((byte)1, 5000).ToArray());
        CreateFilesystem(ImagePath, SourcePath, "-t ext4 -b 1024", FilesystemSize);
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "set_inode_field /file " + change, ImagePath);

        var (browser, _) = await OpenAsync(MiB);
        var file = await FindAsync(browser, "file");
        if (change.StartsWith("block[2]", StringComparison.Ordinal))
            // The generation of the tree has no meaning for reading
            Assert.AreEqual(5000, (await ReadAsync(browser, file.RecordNumber)).Length);
        else
            NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(browser, file.RecordNumber));
    }

    [Test]
    public async Task FilesystemInUseIsReportedAsync()
    {
        Write("file", [1]);
        CreateFilesystem(ImagePath, SourcePath, "-t ext4", FilesystemSize);
        Assert.IsFalse((await OpenAsync(MiB)).Browser.WasInUse);

        // The flag that the journal needs recovery
        ExtFilesystemTests.RunChecked("debugfs", "-w", "-R", "feature needs_recovery", ImagePath);
        Assert.IsTrue((await OpenAsync(MiB)).Browser.WasInUse);
    }

    [Test]
    public void OtherDataIsRefused()
    {
        File.WriteAllBytes(ImagePath, new byte[4 * MiB]);
        NUnit.Framework.Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(MiB));
        NUnit.Framework.Assert.ThrowsAsync<InvalidOperationException>(() => new ExtImageBrowser(new FileBlockSource(ImagePath, MiB), new FileBlockSource(ImagePath, MiB), MiB).ListFolderAsync(2, CancellationToken.None));
    }
}
