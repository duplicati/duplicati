using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.Utility;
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
    /// file sample alone downloads, so the sample fits, and the disk is then skipped with a warning
    /// as the volumes it needs would exceed the budget. The check is on by default, so a budget
    /// tuned to the file sample must not turn a passing test into an error.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_RestoreTest_DiskImage_Structure_SkippedOverDownloadBudget_Async()
    {
        await CreateBackedUpDiskAsync(rawBlocks: true);

        // Both runs use the local database, as recreating it would add to the downloads
        var sampleOnly = await RunRestoreTestAsync(RestoreTestDiskImageMode.None, RestoreTestMode.RandomFiles, recreateDatabase: false, maxDownload: 0, filter: null);
        Assert.AreEqual(ParsedResultType.Success, sampleOnly.ParsedResult, string.Join("; ", sampleOnly.Errors.Concat(sampleOnly.Warnings)));
        var sampleDownload = sampleOnly.BytesDownloaded;
        Assert.Greater(sampleDownload, 0, "The file sample should download volumes.");

        var results = await RunRestoreTestAsync(RestoreTestDiskImageMode.Structure, RestoreTestMode.RandomFiles, recreateDatabase: false, maxDownload: sampleDownload, filter: null);

        Assert.AreEqual(0, results.FilesFailed, "The file sample fits the budget and should pass.");
        Assert.IsFalse(results.Budget.Exceeded, "Skipping the disk should not exceed the budget.");
        Assert.AreEqual(0, results.DiskImagesTested, "The disk should not be checked when its volumes exceed the budget.");
        Assert.AreEqual(1, results.DiskImagesSkipped, "The disk should be reported as skipped.");
        Assert.AreEqual(sampleDownload, results.BytesDownloaded, "Nothing should be downloaded for the disk.");
        Assert.AreEqual(ParsedResultType.Warning, results.ParsedResult, string.Join("; ", results.Errors.Concat(results.Warnings)));
        Assert.IsTrue(results.Warnings.Any(w => w.Contains("was not checked", StringComparison.Ordinal)), string.Join("; ", results.Warnings));
    }

    /// <summary>
    /// A filter that leaves out one partition still checks the disk as a whole. The items of the
    /// disk are taken from the version without the filter: restoring only the selected items
    /// would rebuild a disk without the excluded partition, and the check would then pass on a
    /// disk that is not the one in the backup.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_RestoreTest_DiskImage_Structure_FilterExcludingPartition_Async()
    {
        await CreateBackedUpDiskAsync(rawBlocks: false);
        var separator = Path.DirectorySeparatorChar;
        var filter = new FilterExpression($"*{separator}part_GPT_2{separator}*", false);

        var unfiltered = await RunRestoreTestAsync(RestoreTestDiskImageMode.Structure, RestoreTestMode.RandomFiles, recreateDatabase: false, maxDownload: 0, filter: null);
        var filtered = await RunRestoreTestAsync(RestoreTestDiskImageMode.Structure, RestoreTestMode.RandomFiles, recreateDatabase: false, maxDownload: 0, filter: filter);

        AssertPassed(unfiltered, disksTested: 1);
        AssertPassed(filtered, disksTested: 1);
        Assert.AreEqual(GetDiskCheckMessage(unfiltered), GetDiskCheckMessage(filtered), "The filter should not change which items of the disk are restored for the check.");
    }

    /// <summary>
    /// Gets the message that names the disk image and the size of the items restored to check it
    /// </summary>
    /// <param name="results">The results of the restore test.</param>
    private static string GetDiskCheckMessage(IRestoreTestResults results)
    {
        var message = results.Messages.SingleOrDefault(m => m.Contains("to check it", StringComparison.Ordinal));
        Assert.IsNotNull(message, "The restore test should report the disk image it restores.");
        return message!.Substring(message.IndexOf("Restoring the disk image", StringComparison.Ordinal));
    }

    /// <summary>
    /// A full test of the files followed by a full check of the disk passes. The restored files are
    /// deleted before the disk is restored, so the two do not need the space at the same time.
    /// </summary>
    [Test, Category("DiskImage")]
    public async Task Test_RestoreTest_DiskImage_FullFilesAndFullDisk_Async()
    {
        await CreateBackedUpDiskAsync(rawBlocks: true);

        var results = await RunRestoreTestAsync(RestoreTestDiskImageMode.Full, RestoreTestMode.Full, recreateDatabase: false, maxDownload: 0, filter: null);

        AssertPassed(results, disksTested: 1);
        Assert.Greater(results.FilesPassed, 3, "A full test should verify every file.");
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
        var results = await RunRestoreTestAsync(mode, RestoreTestMode.RandomFiles, recreateDatabase: true, maxDownload: 0, filter: null);
        AssertPassed(results, mode == RestoreTestDiskImageMode.None ? 0 : 1);
    }

    /// <summary>
    /// Asserts that the restore test passed and checked the given number of disks
    /// </summary>
    /// <param name="results">The results of the restore test.</param>
    /// <param name="disksTested">The number of disks that should be checked.</param>
    private static void AssertPassed(IRestoreTestResults results, int disksTested)
    {
        var failures = string.Join("; ", results.Failures.Select(f => $"{f.Path}: {f.Reason}, expected {f.Expected}, actual {f.Actual}"));
        Assert.AreEqual(0, results.FilesFailed, failures);
        Assert.AreEqual(0, results.DiskImagesFailed, failures);
        Assert.AreEqual(0, results.DiskImagesSkipped, "No disk should be skipped.");
        Assert.AreEqual(disksTested, results.DiskImagesTested, "Each disk in the version should be checked once.");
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
    /// Runs the restore test on the backup; a sampled test uses a fixed sample of three files.
    /// </summary>
    /// <param name="mode">How the restore test checks the disk image.</param>
    /// <param name="fileMode">How the restore test selects the files.</param>
    /// <param name="recreateDatabase">If <c>true</c>, the test recreates the database from the remote files.</param>
    /// <param name="maxDownload">The download budget in bytes, or 0 for none.</param>
    /// <param name="filter">The filter limiting the tested files, or <c>null</c> for none.</param>
    private async Task<IRestoreTestResults> RunRestoreTestAsync(RestoreTestDiskImageMode mode, RestoreTestMode fileMode, bool recreateDatabase, long maxDownload, IFilter? filter)
    {
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["restore-test-diskimage"] = mode.ToString(),
            ["restore-test-mode"] = fileMode.ToString(),
            ["restore-test-sample-count"] = "3",
            ["restore-test-seed"] = "42",
            ["restore-test-recreate-database"] = recreateDatabase ? "true" : "false",
        };
        if (maxDownload > 0)
            options["restore-test-max-download-size"] = $"{maxDownload}b";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        return await c.RestoreTestAsync(filter);
    }
}
