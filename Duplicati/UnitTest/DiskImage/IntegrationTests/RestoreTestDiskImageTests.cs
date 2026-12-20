using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.IntegrationTests;

/// <summary>
/// The restore test of a disk image backup restores each disk to an image file and checks that it
/// is a usable disk, not only that the stored blocks are intact.
/// </summary>
public class RestoreTestDiskImageTests : DiskImageTests
{
    [Test, Category("DiskImage")]
    public Task Test_RestoreTest_DiskImage_Structure_RawBlocks_Async() =>
        RestoreTestDiskAsync(RestoreTestDiskImageMode.Structure, rawBlocks: true);

    [Test, Category("DiskImage")]
    public Task Test_RestoreTest_DiskImage_Full_RawBlocks_Async() =>
        RestoreTestDiskAsync(RestoreTestDiskImageMode.Full, rawBlocks: true);

    [Test, Category("DiskImage")]
    public Task Test_RestoreTest_DiskImage_Structure_FilesystemParsed_Async() =>
        RestoreTestDiskAsync(RestoreTestDiskImageMode.Structure, rawBlocks: false);

    [Test, Category("DiskImage")]
    public Task Test_RestoreTest_DiskImage_None_Async() =>
        RestoreTestDiskAsync(RestoreTestDiskImageMode.None, rawBlocks: true);

    /// <summary>
    /// Backs up a GPT disk with two FAT32 partitions and runs the restore test on it. FAT32 is
    /// used because the disk helpers can create it on every platform.
    /// </summary>
    /// <param name="mode">How the restore test checks the disk image.</param>
    /// <param name="rawBlocks">If <c>true</c>, the backup treats the filesystems as unknown and stores raw blocks.</param>
    private async Task RestoreTestDiskAsync(RestoreTestDiskImageMode mode, bool rawBlocks)
    {
        var partitions = new (FileSystemType, long)[] { (FileSystemType.FAT32, 50 * MiB), (FileSystemType.FAT32, 0) };
        foreach (var (fsType, _) in partitions)
        {
            var (isSupported, reason) = _diskHelper.IsFileSystemTypeSupported(fsType);
            if (!isSupported)
                Assert.Ignore(reason);
        }

        var sourceDrivePath = _diskHelper.CreateDisk(_sourceImagePath, (int)(120 * MiB));
        var sourcePartitions = _diskHelper.InitializeDisk(sourceDrivePath, PartitionTableType.GPT, partitions);
        foreach (var partition in sourcePartitions)
            await ToolTests.GenerateTestDataAsync(partition, 10, 5, 2, 1024);
        _diskHelper.FlushDisk(sourceDrivePath);
        _diskHelper.Unmount(sourceDrivePath);

        var backupResults = await RunBackupAsync(sourceDrivePath, treatFilesystemAsUnknown: rawBlocks);
        TestUtils.AssertResults(backupResults, ignoredWarnings: ["diskimage-filesystem-parsed"]);

        var options = new Dictionary<string, string>(TestOptions)
        {
            ["restore-test-diskimage"] = mode.ToString(),
            ["restore-test-recreate-database"] = "true",
            ["restore-test-mode"] = nameof(RestoreTestMode.RandomFiles),
            ["restore-test-sample-count"] = "3",
        };

        IRestoreTestResults results;
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            results = await c.RestoreTestAsync();

        var failures = string.Join("; ", results.Failures.Select(f => $"{f.Path}: {f.Reason}, expected {f.Expected}, actual {f.Actual}"));
        Assert.AreEqual(0, results.FilesFailed, failures);
        Assert.AreEqual(0, results.DiskImagesFailed, failures);
        Assert.AreEqual(mode == RestoreTestDiskImageMode.None ? 0 : 1, results.DiskImagesTested, "Each disk in the version should be checked once.");
        Assert.AreEqual(ParsedResultType.Success, results.ParsedResult, string.Join("; ", results.Errors.Concat(results.Warnings)));
    }
}
