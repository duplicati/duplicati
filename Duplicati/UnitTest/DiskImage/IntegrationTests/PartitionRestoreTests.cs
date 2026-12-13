using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.UnitTest.DiskImage.Helpers;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.IntegrationTests;

/// <summary>
/// Restores a single partition from a backup of a whole disk, selecting the
/// partition with a restore filter, as the restore wizard does.
/// </summary>
public class PartitionRestoreTests : DiskImageTests
{
    private const long DiskSize = 160 * MiB;
    private const long FirstPartitionSize = 50 * MiB;
    /// <summary>
    /// A partition size that is not a whole number of 1 MiB blocks, as the
    /// reserved partition Windows creates on a GPT disk (16 MiB - 17 KiB), so
    /// the last block in the backup is shorter than a block.
    /// </summary>
    private const long UnalignedPartitionSize = FirstPartitionSize - 17 * 1024;

    /// <summary>
    /// Restores the second partition to a new image file. The image gets that
    /// partition only, at the offset and with the size it had on the source disk,
    /// and with the same data or files.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_PartitionRestore_ToNewImage_Async([Values] bool rawBlocks)
    {
        if (!rawBlocks && OperatingSystem.IsWindows())
            Assert.Ignore("Windows can only attach VHD and VHDX files to compare the restored files.");

        var sourceDrivePath = await CreateBackedUpSourceAsync(rawBlocks);
        var imagePath = NewImagePath();
        try
        {
            var results = await RunPartitionRestoreAsync(imagePath, partitionNumber: 2);
            TestUtils.AssertResults(results);

            sourceDrivePath = _diskHelper.ReAttach(_sourceImagePath, sourceDrivePath, PartitionTableType.GPT, readOnly: true);
            using (var sourceDisk = DiskImageTestHelpers.CreateRawDiskForIdentifier(sourceDrivePath))
            using (var imageDisk = OpenImage(imagePath))
            {
                Assert.IsNull(await sourceDisk.InitializeAsync(false, CancellationToken.None), "The source disk should open.");
                Assert.IsNull(await imageDisk.InitializeAsync(false, CancellationToken.None), "The image should open.");

                var source = (await ReadPartitionsAsync(sourceDisk)).Single(p => p.PartitionNumber == 2);
                var restored = await ReadPartitionsAsync(imageDisk);
                // The new partition table entry takes the first free slot, so only the placement is compared
                Assert.AreEqual(1, restored.Count, "The image should only have the restored partition.");
                Assert.AreEqual(source.StartOffset, restored[0].StartOffset, "The restored partition should keep its offset.");
                Assert.AreEqual(source.Size, restored[0].Size, "The restored partition should keep its size.");

                if (rawBlocks)
                    await CompareRangeAsync(sourceDisk, source.StartOffset, imageDisk, restored[0].StartOffset, source.Size);
            }

            if (!rawBlocks)
            {
                var imageDrivePath = _diskHelper.AttachImage(imagePath, PartitionTableType.GPT, readOnly: true);
                try
                {
                    var sourcePartitions = _diskHelper.Mount(sourceDrivePath, _sourceMountPath, readOnly: true, fileSystemTypes: [FileSystemType.FAT32, FileSystemType.FAT32]);
                    var restoredPartitions = _diskHelper.Mount(imageDrivePath, _restoreMountPath, readOnly: true, fileSystemTypes: [FileSystemType.FAT32]);
                    Assert.AreEqual(1, restoredPartitions.Length, "The image should have one partition to mount.");
                    CompareDirectories(sourcePartitions[1], restoredPartitions[0]);
                }
                finally
                {
                    _diskHelper.CleanupDisk(imagePath, imageDrivePath);
                }
            }
        }
        finally
        {
            DeleteImage(imagePath);
        }
    }

    /// <summary>
    /// Restores the first partition into the larger second partition of an
    /// existing image. The data lands at the start of the target partition, and
    /// the other partition of the image is not touched. The first partition of
    /// the image gets a marker before the restore, as it already holds the same
    /// data after the full restore, and a restore that also wrote it would
    /// otherwise go unnoticed. The first partition does not end on a block
    /// boundary, so its last block is shorter than the block in the target
    /// partition, and the rest of that block must keep its content.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_PartitionRestore_IntoLargerPartitionOfImage_Async()
    {
        var sourceDrivePath = await CreateBackedUpSourceAsync(rawBlocks: true, firstPartitionSize: UnalignedPartitionSize);
        var imagePath = NewImagePath();
        try
        {
            TestUtils.AssertResults(await RunImageRestoreAsync($"@diskimage-file://{imagePath}", ["*"]));

            IPartition untouched;
            IPartition target;
            using (var imageBefore = OpenImage(imagePath))
            {
                Assert.IsNull(await imageBefore.InitializeAsync(false, CancellationToken.None), "The image should open.");
                var partitions = await ReadPartitionsAsync(imageBefore);
                untouched = partitions[0];
                target = partitions[1];
            }
            WriteMarker(imagePath, untouched.StartOffset + untouched.Size / 2);
            var untouchedBefore = HashRange(imagePath, untouched.StartOffset, untouched.Size);

            // The source partition does not end on a block boundary, so its last block
            // is shorter than the block in the target partition. The rest of that block
            // in the target is not part of the restored data and must keep its content
            var restoredEnd = target.StartOffset + untouched.Size;
            // (macOS may round the partition size to a whole block; then there is no rest)
            var tailLength = (MiB - untouched.Size % MiB) % MiB;
            string? tailBefore = null;
            if (tailLength > 0)
            {
                WriteMarker(imagePath, restoredEnd, (int)tailLength);
                tailBefore = HashRange(imagePath, restoredEnd, tailLength);
            }

            var results = await RunPartitionRestoreAsync($"{imagePath}{Path.DirectorySeparatorChar}part_GPT_2", partitionNumber: 1);
            TestUtils.AssertResults(results);

            sourceDrivePath = _diskHelper.ReAttach(_sourceImagePath, sourceDrivePath, PartitionTableType.GPT, readOnly: true);
            using var sourceDisk = DiskImageTestHelpers.CreateRawDiskForIdentifier(sourceDrivePath);
            using var imageDisk = OpenImage(imagePath);
            Assert.IsNull(await sourceDisk.InitializeAsync(false, CancellationToken.None), "The source disk should open.");
            Assert.IsNull(await imageDisk.InitializeAsync(false, CancellationToken.None), "The image should open.");

            var source = await ReadPartitionsAsync(sourceDisk);
            var image = await ReadPartitionsAsync(imageDisk);
            Assert.AreEqual(source.Count, image.Count, "The image should keep all partitions.");
            Assert.AreEqual(source[1].StartOffset, image[1].StartOffset, "The target partition should not move.");
            Assert.AreEqual(source[1].Size, image[1].Size, "The target partition should not be resized.");

            // The first partition of the source now fills the start of the second partition of the image
            await CompareRangeAsync(sourceDisk, source[0].StartOffset, imageDisk, image[1].StartOffset, source[0].Size);
            // The first partition of the image, with its marker, is not written again
            Assert.AreEqual(untouched.StartOffset, image[0].StartOffset, "The other partition should not move.");
            Assert.AreEqual(untouchedBefore, HashRange(imagePath, untouched.StartOffset, untouched.Size), "The other partition of the image should not be written.");
            if (tailBefore != null)
                Assert.AreEqual(tailBefore, HashRange(imagePath, restoredEnd, tailLength), "The target partition after the restored data should not be written.");
        }
        finally
        {
            DeleteImage(imagePath);
        }
    }

    /// <summary>
    /// Restoring a partition into a smaller partition fails before anything is
    /// written, and leaves the image as it was.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_PartitionRestore_TargetTooSmall_LeavesImageUnchanged_Async()
    {
        await CreateBackedUpSourceAsync(rawBlocks: true);
        var imagePath = NewImagePath();
        try
        {
            TestUtils.AssertResults(await RunImageRestoreAsync($"@diskimage-file://{imagePath}", ["*"]));
            var before = HashFile(imagePath);

            var messages = new List<string>();
            try
            {
                var results = await RunPartitionRestoreAsync($"{imagePath}{Path.DirectorySeparatorChar}part_GPT_1", partitionNumber: 2);
                messages.AddRange(results.Errors);
            }
            catch (Exception ex)
            {
                messages.Add(ex.ToString());
            }

            Assert.IsTrue(messages.Any(m => m.Contains("too small", StringComparison.OrdinalIgnoreCase)),
                $"The restore should report that the target partition is too small, but reported: {string.Join(" | ", messages)}");
            Assert.AreEqual(before, HashFile(imagePath), "The image should not change when the restore is refused.");
        }
        finally
        {
            DeleteImage(imagePath);
        }
    }

    /// <summary>
    /// Creates a GPT disk with two FAT32 partitions of different sizes, fills
    /// them with test data, and backs it up.
    /// </summary>
    /// <returns>The identifier of the source disk.</returns>
    private async Task<string> CreateBackedUpSourceAsync(bool rawBlocks, long firstPartitionSize = FirstPartitionSize)
    {
        var (isSupported, reason) = _diskHelper.IsFileSystemTypeSupported(FileSystemType.FAT32);
        if (!isSupported)
            Assert.Ignore(reason);

        var sourceDrivePath = _diskHelper.CreateDisk(_sourceImagePath, DiskSize);
        var partitions = _diskHelper.InitializeDisk(sourceDrivePath, PartitionTableType.GPT,
            [(FileSystemType.FAT32, firstPartitionSize), (FileSystemType.FAT32, 0)]);
        foreach (var partition in partitions)
            await ToolTests.GenerateTestDataAsync(partition, 10, 5, 2, 1024);
        _diskHelper.FlushDisk(sourceDrivePath);
        _diskHelper.Unmount(sourceDrivePath);

        var backupResults = await RunBackupAsync(sourceDrivePath, treatFilesystemAsUnknown: rawBlocks);
        TestUtils.AssertResults(backupResults, ignoredWarnings: ["diskimage-filesystem-parsed"]);
        return sourceDrivePath;
    }

    /// <summary>
    /// Restores one partition of the backed up disk to an image file, or to a
    /// partition in an image file.
    /// </summary>
    /// <param name="target">The image file, optionally followed by the partition to restore into.</param>
    /// <param name="partitionNumber">The number of the backed up partition to restore.</param>
    private Task<IRestoreResults> RunPartitionRestoreAsync(string target, int partitionNumber)
    {
        var separator = Path.DirectorySeparatorChar;
        return RunImageRestoreAsync($"@diskimage-file://{target}", [$"*{separator}part_GPT_{partitionNumber}{separator}*"]);
    }

    /// <summary>
    /// Runs a restore to an image file using the Controller.
    /// </summary>
    private Task<IRestoreResults> RunImageRestoreAsync(string restorePath, string[] paths)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        options["restore-path"] = restorePath;
        options["overwrite"] = "true";
        options["restore-file-processors"] = "1";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        return c.RestoreAsync(paths);
    }

    private string NewImagePath() => Path.Combine(DATAFOLDER, $"duplicati_test_partition_{Guid.NewGuid()}.img");

    private static ImageFile OpenImage(string imagePath) => new(imagePath, imagePath, createNew: false, sparse: true, format: null);

    private static void DeleteImage(string imagePath)
    {
        DiskImageTestHelpers.SafeDeleteFile(imagePath);
        DiskImageTestHelpers.SafeDeleteFile(imagePath + ".partial");
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Hashes a range of a raw image file.
    /// </summary>
    private static string HashRange(string path, long offset, long length)
    {
        using var stream = File.OpenRead(path);
        stream.Position = offset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[(int)MiB];
        while (length > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read <= 0)
                break;
            hash.AppendData(buffer, 0, read);
            length -= read;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Writes a marker that differs from anything a restore would write into a raw image file.
    /// </summary>
    private static void WriteMarker(string path, long offset, int length = 4096)
    {
        using var stream = File.OpenWrite(path);
        stream.Position = offset;
        var marker = new byte[length];
        Array.Fill(marker, (byte)0x5A);
        stream.Write(marker);
    }

    /// <summary>
    /// Reads the partitions of a GPT disk, ordered by number.
    /// </summary>
    private static async Task<List<IPartition>> ReadPartitionsAsync(IRawDisk disk)
    {
        using var table = await PartitionTableFactory.CreateAsync(disk, CancellationToken.None);
        Assert.IsNotNull(table, $"{disk.DevicePath} should have a partition table.");
        Assert.AreEqual(PartitionTableType.GPT, table!.TableType, $"{disk.DevicePath} should have a GPT partition table.");

        var partitions = new List<IPartition>();
        await foreach (var p in table.EnumeratePartitions(CancellationToken.None))
            partitions.Add(p);
        return partitions.OrderBy(p => p.PartitionNumber).ToList();
    }

    /// <summary>
    /// Compares a byte range of one disk with a byte range of another.
    /// </summary>
    private static async Task CompareRangeAsync(IRawDisk source, long sourceOffset, IRawDisk target, long targetOffset, long length)
    {
        const int chunk = (int)MiB;
        var a = new byte[chunk];
        var b = new byte[chunk];
        for (long position = 0; position < length; position += chunk)
        {
            var count = (int)Math.Min(chunk, length - position);
            await source.ReadBytesAsync(sourceOffset + position, a.AsMemory(0, count), CancellationToken.None);
            await target.ReadBytesAsync(targetOffset + position, b.AsMemory(0, count), CancellationToken.None);
            if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count)))
                Assert.Fail($"The data differs at {position} bytes into the compared range (source offset {sourceOffset}, target offset {targetOffset}).");
        }
    }
}
