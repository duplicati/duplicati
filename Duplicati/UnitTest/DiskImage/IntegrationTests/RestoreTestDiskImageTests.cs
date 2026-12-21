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
    /// The download budget also covers the quick check of a disk. The budget is set to what the
    /// file sample alone downloads, so the sample fits, and the disk is then left unchecked as the
    /// volumes it needs would exceed the budget.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_RestoreTest_DiskImage_Structure_RespectsDownloadBudget_Async()
    {
        await CreateBackedUpDiskAsync(rawBlocks: true);

        // Both runs use the local database, as recreating it would add to the downloads
        var sampleOnly = await RunRestoreTestAsync(RestoreTestDiskImageMode.None, recreateDatabase: false);
        Assert.AreEqual(ParsedResultType.Success, sampleOnly.ParsedResult, string.Join("; ", sampleOnly.Errors.Concat(sampleOnly.Warnings)));
        var sampleDownload = sampleOnly.BytesDownloaded;
        Assert.Greater(sampleDownload, 0, "The file sample should download volumes.");

        var results = await RunRestoreTestAsync(RestoreTestDiskImageMode.Structure, recreateDatabase: false, maxDownload: sampleDownload);

        Assert.AreEqual(0, results.FilesFailed, "The file sample fits the budget and should pass.");
        Assert.IsTrue(results.Budget.Exceeded, "The quick check of the disk should exceed the budget.");
        Assert.AreEqual(RestoreTestBudgetReason.DownloadSize, results.Budget.Reason);
        Assert.AreEqual(0, results.DiskImagesTested, "The disk should not be checked when its volumes exceed the budget.");
        Assert.AreEqual(sampleDownload, results.BytesDownloaded, "Nothing should be downloaded for the disk.");
    }

    /// <summary>
    /// Backs up a GPT disk with two FAT32 partitions and runs the restore test on it. FAT32 is
    /// used because the disk helpers can create it on every platform.
    /// </summary>
    /// <param name="mode">How the restore test checks the disk image.</param>
    /// <param name="rawBlocks">If <c>true</c>, the backup treats the filesystems as unknown and stores raw blocks.</param>
    private async Task RestoreTestDiskAsync(RestoreTestDiskImageMode mode, bool rawBlocks)
    {
        await CreateBackedUpDiskAsync(rawBlocks);
        var results = await RunRestoreTestAsync(mode);

        var failures = string.Join("; ", results.Failures.Select(f => $"{f.Path}: {f.Reason}, expected {f.Expected}, actual {f.Actual}"));
        Assert.AreEqual(0, results.FilesFailed, failures);
        Assert.AreEqual(0, results.DiskImagesFailed, failures);
        Assert.AreEqual(mode == RestoreTestDiskImageMode.None ? 0 : 1, results.DiskImagesTested, "Each disk in the version should be checked once.");
        Assert.AreEqual(ParsedResultType.Success, results.ParsedResult, string.Join("; ", results.Errors.Concat(results.Warnings)));
    }

    /// <summary>
    /// Creates a GPT disk with two FAT32 partitions, fills them with test data, and backs it up.
    /// FAT32 is used because the disk helpers can create it on every platform.
    /// </summary>
    /// <param name="rawBlocks">If <c>true</c>, the backup treats the filesystems as unknown and stores raw blocks.</param>
    private async Task CreateBackedUpDiskAsync(bool rawBlocks)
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
    }

    /// <summary>
    /// Runs the restore test on the backup with a fixed sample of three files.
    /// </summary>
    /// <param name="mode">How the restore test checks the disk image.</param>
    /// <param name="recreateDatabase">If <c>true</c>, the test recreates the database from the remote files.</param>
    /// <param name="maxDownload">The download budget in bytes, or 0 for none.</param>
    private async Task<IRestoreTestResults> RunRestoreTestAsync(RestoreTestDiskImageMode mode, bool recreateDatabase = true, long maxDownload = 0)
    {
        var options = new Dictionary<string, string>(TestOptions)
        {
            ["restore-test-diskimage"] = mode.ToString(),
            ["restore-test-mode"] = nameof(RestoreTestMode.RandomFiles),
            ["restore-test-sample-count"] = "3",
            ["restore-test-seed"] = "42",
            ["restore-test-recreate-database"] = recreateDatabase ? "true" : "false",
        };
        if (maxDownload > 0)
            options["restore-test-max-download-size"] = $"{maxDownload}b";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        return await c.RestoreTestAsync();
    }
}
