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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests finding and browsing the logical volumes in a backed up LVM physical volume.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class LvmVolumeReaderTests
{
    private const int BlockSize = LogicalPartitionReaderTests.BlockSize;

    /// <summary>The extents of the volume with files, which are not in order on the disk.</summary>
    private static readonly int[] RootExtents = [15, 16, 17, 18, 19, 20, 3, 4, 5, 6, 7, 8, 23, 10, 11, 12];

    private static readonly string Root = LvmFilesystemTests.Volume("root", [LvmFilesystemTests.Segment(1, 0, 6, 15), LvmFilesystemTests.Segment(2, 6, 6, 3),
        LvmFilesystemTests.Segment(3, 12, 1, 23), LvmFilesystemTests.Segment(4, 13, 3, 10)]);
    private static readonly string Swap = LvmFilesystemTests.Volume("swap", [LvmFilesystemTests.Segment(1, 0, 1, 0), LvmFilesystemTests.Segment(2, 1, 1, 9), LvmFilesystemTests.Segment(3, 2, 2, 13)]);

    /// <summary>
    /// Makes a physical volume with a swap volume and an ext4 volume with the files of a folder.
    /// </summary>
    internal static byte[] BuildPhysicalVolume(string source)
    {
        using var image = new Library.Utility.TempFile();
        ExtImageBrowserTests.CreateFilesystem(image, source, "-t ext4", RootExtents.Length * LvmFilesystemTests.ExtentSize);
        var data = LvmFilesystemTests.CreatePhysicalVolume(LvmFilesystemTests.Group(Swap + Root));
        LvmFilesystemTests.WriteVolume(data, LvmFilesystemTests.CreateSwap(), 0, 9, 13, 14);
        LvmFilesystemTests.WriteVolume(data, File.ReadAllBytes(image), RootExtents);
        return data;
    }

    private static async Task<LvmVolume[]> ReadAsync(byte[] data, bool[]? allocated = null)
        => [.. await LvmVolumeReader.ReadAsync(new LogicalPartitionReaderTests.MemoryBlockSource(data, allocated), BlockSize, data.Length, CancellationToken.None)];

    [TestCase(false)]
    [TestCase(true)]
    public async Task FilesOfAVolumeInSeveralPartsAreReadAsync(bool skipUnusedSpace)
    {
        if (!ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        using var source = new Library.Utility.TempFolder();
        var content = new byte[7 * 1024 * 1024 + 123];
        new Random(4711).NextBytes(content);
        Directory.CreateDirectory(Path.Combine(source, "etc"));
        File.WriteAllBytes(Path.Combine(source, "etc", "big"), content);
        var data = BuildPhysicalVolume(source);

        bool[]? allocated = null;
        if (skipUnusedSpace)
        {
            // Only the blocks that a backup keeps can be read
            (_, allocated, _) = await LvmFilesystemTests.ReadAsync(data, BlockSize);
            const int blocks = LvmFilesystemTests.ExtentSize / BlockSize;
            bool IsRead(int extent) => allocated.AsSpan((1 + extent) * blocks, blocks).Contains(true);
            Assert.That(new[] { 9, 13, 14 }.Any(IsRead), Is.False, "The content of swap is skipped");
            Assert.That(new[] { 1, 2, 21, 22 }.Any(IsRead), Is.False, "Extents without a volume are skipped");
            Assert.That(RootExtents.All(x => !allocated.AsSpan((1 + x) * blocks, blocks).Contains(false)), Is.False, "The free space of ext4 is skipped");
        }

        Assert.That(await RawFilesystemDetector.DetectAsync(new LogicalPartitionReaderTests.MemoryBlockSource(data, allocated), BlockSize, data.Length, CancellationToken.None), Is.EqualTo((FileSystemType.Unknown, true)));
        var volumes = await ReadAsync(data, allocated);
        Assert.That(volumes.Select(x => (x.Group, x.Name, x.FilesystemType)), Is.EqualTo(new[] { ("vg-0", "swap", FileSystemType.Unknown), ("vg-0", "root", FileSystemType.Ext4) }));

        IImageBlockSource Slice() => new PartitionSliceBlockSource(new LogicalPartitionReaderTests.MemoryBlockSource(data, allocated), BlockSize, volumes[1].Ranges);
        var browser = new ExtImageBrowser(Slice(), Slice(), BlockSize);
        await browser.LoadAsync(CancellationToken.None);
        var etc = (await browser.ListFolderAsync(browser.RootRecord, CancellationToken.None)).Single(x => x.Name == "etc");
        var file = (await browser.ListFolderAsync(etc.RecordNumber, CancellationToken.None)).Single();
        using var target = new MemoryStream();
        await browser.CopyFileAsync(file.RecordNumber, target, CancellationToken.None);
        Assert.That(target.ToArray().AsSpan().SequenceEqual(content), Is.True, "The content of the file is not the same");
    }

    [TestCase("no label")]
    [TestCase("damaged metadata")]
    [TestCase("other system")]
    [TestCase("striped")]
    [TestCase("small")]
    public async Task UnsupportedPartitionHasNoVolumesAsync(string problem)
    {
        var data = LvmFilesystemTests.CreatePhysicalVolume(LvmFilesystemTests.Group(problem == "striped" ? Root.Replace("\"pv0\", 15", "\"pv0\", 15,\n\"pv0\", 0") : Root));
        switch (problem)
        {
            case "no label":
                data[512] ^= 1;
                break;
            case "damaged metadata":
                data[4096 + 600] ^= 1;
                break;
            case "other system":
                "_BHRfS_M"u8.CopyTo(data.AsSpan(0x10040));
                break;
            case "small":
                data = data[..4096];
                break;
        }
        Assert.That(await ReadAsync(data), Is.Empty);
    }

    [Test]
    public async Task OldSuperblockUnderAnotherSystemIsNotAFilesystemAsync()
    {
        if (!ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        using var source = new Library.Utility.TempFolder();
        var data = BuildPhysicalVolume(source);
        LuksHeader.CopyTo(data.AsSpan(1024 * 1024 + RootExtents[0] * LvmFilesystemTests.ExtentSize));
        Assert.That((await ReadAsync(data)).Select(x => x.FilesystemType), Is.All.EqualTo(FileSystemType.Unknown));
    }

    private static ReadOnlySpan<byte> LuksHeader => "LUKS"u8;
}
