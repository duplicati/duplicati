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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests that the free space of ext2, ext3 and ext4 filesystems is skipped, and nothing else.
/// The filesystems are made and checked with the tools from e2fsprogs, which need no root access on a file.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class ExtFilesystemTests
{
    private const int SectorSize = 512;
    private const int MiB = 1024 * 1024;
    private const long PartitionStart = MiB;
    private const long FilesystemSize = 160L * MiB;

    /// <summary>The fill of the space that the filesystem does not use.</summary>
    private const byte Junk = 0xA5;

    private string m_folder = null!;

    private string ImagePath => Path.Combine(m_folder, "fs.img");

    [SetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux() || FindTool("mke2fs") == null || FindTool("e2fsck") == null || FindTool("debugfs") == null)
            Assert.Ignore("The test needs mke2fs, e2fsck and debugfs");

        m_folder = Path.Combine(Path.GetTempPath(), "duplicati-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(m_folder);
    }

    [TearDown]
    public void TearDown()
    {
        if (m_folder != null && Directory.Exists(m_folder))
            Directory.Delete(m_folder, true);
    }

    internal static string? FindTool(string name)
        => new[] { "/usr/sbin", "/sbin", "/usr/bin", "/bin" }.Select(x => Path.Combine(x, name)).FirstOrDefault(File.Exists);

    private static (int ExitCode, string Output) Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(FindTool(tool)!) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    internal static void RunChecked(string tool, params string[] args)
    {
        var (exitCode, output) = Run(tool, args);
        Assert.AreEqual(0, exitCode, $"{tool} {string.Join(' ', args)}: {output}");
    }

    /// <summary>
    /// Makes a filesystem with some files, where others were deleted. The unused space is filled with junk.
    /// </summary>
    /// <returns>The content of the files.</returns>
    private Dictionary<string, byte[]> CreateFilesystem(string options)
    {
        using (var image = File.Create(ImagePath))
        {
            var junk = new byte[MiB];
            Array.Fill(junk, Junk);
            for (var i = 0; i < FilesystemSize / MiB; i++)
                image.Write(junk);
        }

        var source = Path.Combine(m_folder, "source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        var random = new Random(4711);
        var files = new Dictionary<string, byte[]>();
        foreach (var (name, size) in new[] { ("a", 3 * MiB + 17), ("b", 9 * MiB), ("sub/c", 5000), ("d", 6 * MiB + 1), ("sub/e", 1) })
        {
            var data = new byte[size];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(source, name), data);
            files[name] = data;
        }

        RunChecked("mke2fs", [.. options.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-q", "-F", "-d", source, ImagePath]);
        RunChecked("debugfs", "-w", "-R", "rm /b", ImagePath);
        files.Remove("b");
        CheckFilesystem(ImagePath, files);
        return files;
    }

    /// <summary>
    /// Checks that a filesystem has no errors and holds the files.
    /// </summary>
    private void CheckFilesystem(string path, Dictionary<string, byte[]> files)
    {
        RunChecked("e2fsck", "-f", "-n", path);

        var target = Path.Combine(m_folder, "target");
        Directory.CreateDirectory(target);
        foreach (var (name, data) in files)
        {
            var file = Path.Combine(target, "file");
            RunChecked("debugfs", "-R", $"dump /{name} {file}", path);
            Assert.IsTrue(data.AsSpan().SequenceEqual(File.ReadAllBytes(file)), $"The content of {name} is not the same");
            File.Delete(file);
        }
    }

    private static BasePartition CreatePartition(IRawDisk disk, long size, FileSystemType type = FileSystemType.Ext4) => new()
    {
        PartitionNumber = 1,
        Type = PartitionType.LinuxFilesystem,
        PartitionTable = new UnknownPartitionTable(disk),
        StartOffset = PartitionStart,
        Size = size,
        Name = null,
        FilesystemType = type,
        VolumeGuid = null,
        RawDisk = disk,
        StartingLba = 0,
        EndingLba = 0,
        Attributes = 0
    };

    /// <summary>
    /// Lists the blocks of the filesystem, and the messages that were logged.
    /// </summary>
    private static async Task<(ExtFilesystem Filesystem, List<RawBlockFile> Blocks, List<LogEntry> Messages)> ListBlocksAsync(IPartition partition)
    {
        var messages = new List<LogEntry>();
        using (Log.StartScope(e => { lock (messages) messages.Add(e); }))
        {
            var filesystem = await ExtFilesystem.CreateAsync(partition, CancellationToken.None);
            var blocks = new List<RawBlockFile>();
            await foreach (var file in filesystem.ListFilesAsync(CancellationToken.None))
                blocks.Add((RawBlockFile)file);
            return (filesystem, blocks, messages);
        }
    }

    // The features are given one by one, as their defaults depend on the version of mke2fs
    [TestCase("-t ext4", FileSystemType.Ext4)]
    [TestCase("-t ext4 -E lazy_itable_init=1", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 2048 -I 256", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 4096 -g 4096", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 4096 -g 4096 -O ^flex_bg", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O ^64bit", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O 64bit,meta_bg,^resize_inode", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O 64bit,meta_bg,^resize_inode,^flex_bg", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 4096 -O bigalloc -C 65536", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O bigalloc -C 16384", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O sparse_super2,^resize_inode", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O ^sparse_super,^resize_inode,^flex_bg", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O ^metadata_csum,uninit_bg", FileSystemType.Ext4)]
    [TestCase("-t ext4 -b 1024 -O ^metadata_csum,^uninit_bg", FileSystemType.Ext4)]
    [TestCase("-t ext3", FileSystemType.Ext3)]
    [TestCase("-t ext2", FileSystemType.Ext2)]
    [TestCase("-t ext2 -b 1024 -O none", FileSystemType.Ext2)]
    [TestCase("-t ext2 -b 1024 -I 128 -O none", FileSystemType.Ext2, true)]
    public async Task OnlyFreeSpaceIsSkippedAsync(string options, FileSystemType expectedType, bool revisionZero = false)
    {
        var files = CreateFilesystem(options);
        if (revisionZero)
        {
            // The option for this is not the same in all versions of mke2fs
            PatchSuperblock(0x4C, _ => 0);
            CheckFilesystem(ImagePath, files);
        }

        using var disk = new FileRawDisk(ImagePath, PartitionStart, PartitionStart + FilesystemSize);

        Assert.AreEqual(expectedType, await ExtFilesystem.DetectAsync(disk, PartitionStart, FilesystemSize, CancellationToken.None));
        var (filesystem, blocks, messages) = await ListBlocksAsync(CreatePartition(disk, FilesystemSize, expectedType));
        Assert.AreEqual(expectedType, filesystem.Type);
        Assert.AreEqual(0, messages.Count(x => x.Id?.StartsWith("Ext", StringComparison.Ordinal) == true), "All of the block bitmaps can be used");
        Assert.AreEqual(FilesystemSize / MiB, blocks.Count);

        // The files take 9 MiB and the journal at most 16 MiB; the inode tables and the bitmaps are the rest
        var usedBlocks = blocks.Count(x => x.IsAllocated);
        Assert.Less(usedBlocks, 80, "Most of the free space is skipped");
        TestContext.Out.WriteLine($"{options}: {usedBlocks} of {blocks.Count} MiB in use");

        // Without the skipped blocks, the filesystem must still be complete
        var restored = Path.Combine(m_folder, "restored.img");
        var buffer = new byte[MiB];
        await using (var target = File.Create(restored))
            foreach (var block in blocks)
            {
                Assert.AreEqual(block.IsAllocated, block.LastModified > DateTime.UnixEpoch, "Only free blocks are treated as unchanged");
                await using var stream = await filesystem.OpenReadStreamAsync(block, CancellationToken.None);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, (int)block.Size));
                if (!block.IsAllocated)
                    Assert.IsFalse(buffer.AsSpan(0, (int)block.Size).ContainsAnyExcept((byte)0), "Free blocks are read as zeros");
                target.Position = block.Address!.Value;
                target.Write(buffer.AsSpan(0, (int)block.Size));
            }

        Assert.AreEqual(FilesystemSize, new FileInfo(restored).Length);
        CheckFilesystem(restored, files);
    }

    /// <summary>
    /// Changes a 16 bit value in the superblock.
    /// </summary>
    private void PatchSuperblock(int offset, Func<ushort, ushort> change)
    {
        using var image = File.Open(ImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var data = new byte[2];
        image.Position = ExtSuperblock.Offset + offset;
        image.ReadExactly(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data, change(BinaryPrimitives.ReadUInt16LittleEndian(data)));
        image.Position -= 2;
        image.Write(data);
    }

    [TestCase(0x60, 0x4, true, TestName = "MountedFilesystemIsReadCompletely")]
    [TestCase(0x3A, 0x1, false, TestName = "MountedFilesystemWithoutJournalIsReadCompletely")]
    [TestCase(0x3A, 0x2, true, TestName = "FilesystemWithErrorsIsReadCompletely")]
    [TestCase(0x62, 0x8000, true, TestName = "FilesystemWithUnknownFeatureIsReadCompletely")]
    public async Task UnusableBitmapsAreNotUsedAsync(int offset, int flag, bool set)
    {
        CreateFilesystem("-t ext4");
        PatchSuperblock(offset, x => (ushort)(set ? x | flag : x & ~flag));

        using var disk = new FileRawDisk(ImagePath, PartitionStart, PartitionStart + FilesystemSize);
        var (filesystem, blocks, messages) = await ListBlocksAsync(CreatePartition(disk, FilesystemSize));
        Assert.AreEqual(FileSystemType.Ext4, filesystem.Type, "The paths in the backup stay the same");
        Assert.IsTrue(blocks.All(x => x.IsAllocated), "All blocks must be read");
        Assert.AreEqual(1, messages.Count(x => x.Id == "ExtFreeSpaceNotSkipped"));
    }

    [Test]
    public async Task DamagedBitmapIsNotUsedAsync()
    {
        CreateFilesystem("-t ext4 -b 1024");
        using var disk = new FileRawDisk(ImagePath, PartitionStart, PartitionStart + FilesystemSize);
        var partition = CreatePartition(disk, FilesystemSize);
        var before = (await ListBlocksAsync(partition)).Blocks;

        // The first group starts at block 1, and its descriptor is in block 2
        using (var image = File.Open(ImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var descriptor = new byte[4];
            image.Position = 2 * 1024;
            image.ReadExactly(descriptor);
            image.Position = BinaryPrimitives.ReadUInt32LittleEndian(descriptor) * 1024L;
            image.Write(new byte[100]);
        }

        var (_, blocks, messages) = await ListBlocksAsync(partition);
        Assert.AreEqual(1, messages.Count(x => x.Id == "ExtGroupNotTrusted"));
        Assert.IsTrue(blocks.Take(8).All(x => x.IsAllocated), "All of the group is read");
        for (var i = 0; i < blocks.Count; i++)
            Assert.IsTrue(blocks[i].IsAllocated || !before[i].IsAllocated, "No block that is in use is skipped");
        Assert.IsTrue(blocks.Any(x => !x.IsAllocated), "The other groups are not affected");
    }

    [Test]
    public async Task SpaceAfterTheFilesystemIsReadAsync()
    {
        CreateFilesystem("-t ext4");
        const long partitionSize = FilesystemSize + 5 * MiB + 4096;
        using var disk = new FileRawDisk(ImagePath, PartitionStart, PartitionStart + partitionSize);

        var (_, blocks, _) = await ListBlocksAsync(CreatePartition(disk, partitionSize));
        Assert.AreEqual(FilesystemSize / MiB + 6, blocks.Count);
        Assert.IsTrue(blocks.Skip((int)(FilesystemSize / MiB)).All(x => x.IsAllocated), "The filesystem tells nothing about this space");
        Assert.IsTrue(blocks.Take((int)(FilesystemSize / MiB)).Any(x => !x.IsAllocated));

        var (_, tooSmall, messages) = await ListBlocksAsync(CreatePartition(disk, FilesystemSize - MiB));
        Assert.IsTrue(tooSmall.All(x => x.IsAllocated), "A filesystem that does not fit is not trusted");
        Assert.AreEqual(1, messages.Count(x => x.Id == "ExtFreeSpaceNotSkipped"));
    }

    [TestCase(PartitionTableType.GPT, PartitionType.LinuxFilesystem, null, FileSystemType.Ext4)]
    [TestCase(PartitionTableType.GPT, PartitionType.Primary, null, FileSystemType.Ext4)]
    [TestCase(PartitionTableType.GPT, PartitionType.LinuxLVM, null, FileSystemType.Unknown)]
    [TestCase(PartitionTableType.MBR, PartitionType.Primary, (byte)0x83, FileSystemType.Ext4)]
    [TestCase(PartitionTableType.MBR, PartitionType.Primary, (byte)0x8E, FileSystemType.Unknown)]
    public async Task FilesystemIsDetectedInThePartitionTableAsync(PartitionTableType tableType, PartitionType partitionType, byte? mbrTypeByte, FileSystemType expected)
    {
        CreateFilesystem("-t ext4");
        var diskSize = PartitionStart + FilesystemSize + MiB;
        var table = PartitionTableSynthesizer.SynthesizePartitionTable(new GeometryMetadata
        {
            Disk = new DiskGeometry { SectorSize = SectorSize, Size = diskSize, Sectors = diskSize / SectorSize },
            PartitionTable = new PartitionTableGeometry { Type = tableType, SectorSize = SectorSize },
            Partitions =
            [
                new PartitionGeometry
                {
                    Number = 1,
                    Type = partitionType,
                    FilesystemType = FileSystemType.Unknown,
                    StartOffset = PartitionStart,
                    Size = FilesystemSize,
                    TableType = tableType,
                    MbrTypeByte = mbrTypeByte
                }
            ]
        })!;

        using var disk = new FileRawDisk(ImagePath, PartitionStart, diskSize, table);
        using var parsed = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        var partitions = await parsed!.EnumeratePartitions(CancellationToken.None).ToListAsync();
        Assert.AreEqual(1, partitions.Count);
        Assert.AreEqual(expected, partitions[0].FilesystemType);
    }

    /// <summary>
    /// A read-only disk with a file at the given offset. The rest of the disk is empty, except for the partition table.
    /// </summary>
    private sealed class FileRawDisk(string path, long fileOffset, long size, byte[]? table = null) : IRawDisk
    {
        private readonly FileStream m_file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        public static string Prefix => "file";
        public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
            => AsyncEnumerable.Empty<PhysicalDriveInfo>();

        public string DevicePath => "file";
        public long Size => size;
        public int SectorSize => ExtFilesystemTests.SectorSize;
        public long Sectors => size / SectorSize;
        public bool IsWriteable => false;

        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public async Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
        {
            var data = new byte[length];
            var read = await ReadBytesAsync(offset, data, cancellationToken);
            return new MemoryStream(data, 0, read);
        }

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            var target = destination.Span[..(int)Math.Min(destination.Length, size - offset)];
            target.Clear();
            if (table != null && offset < table.Length)
            {
                var part = table.AsSpan((int)offset);
                part[..Math.Min(part.Length, target.Length)].CopyTo(target);
            }

            var skip = (int)Math.Clamp(fileOffset - offset, 0, target.Length);
            if (skip < target.Length)
                RandomAccess.Read(m_file.SafeFileHandle, target[skip..], offset + skip - fileOffset);
            return Task.FromResult(target.Length);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() => m_file.Dispose();
    }
}
