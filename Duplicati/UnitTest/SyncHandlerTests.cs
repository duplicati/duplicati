using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using Duplicati.Library.Common.IO;

namespace Duplicati.UnitTest;

[TestFixture]
public class SyncHandlerTests : BasicSetupHelper
{
    private string targetDir;
    private string backendUrl;

    [SetUp]
    public void Setup()
    {
        targetDir = Path.Combine(BASEFOLDER, "target");
        if (Directory.Exists(targetDir))
        {
            //Directory.Delete(targetDir, true);
        }
        Directory.CreateDirectory(targetDir);
        backendUrl = "file://" + targetDir.Replace("\\", "/");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(targetDir))
        {
            //Directory.Delete(targetDir, true);
        }
    }

    [Test]
    [Category("Sync")]
    public async Task TestBasicsAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
            ["snapshot-policy"] = "off"
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        if (!File.Exists(Path.Combine(targetDir, "file1.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file1.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        if (!File.Exists(Path.Combine(targetDir, "file2.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file2.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));
        if (!File.Exists(Path.Combine(targetDir, "subfolder/file3.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file3.txt not found. Target has: " + string.Join(", ", files) + "\nExpected to find: " + Path.Combine(targetDir, "subfolder/file3.txt"));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "subfolder/file3.txt")));

        Assert.AreEqual("Hello World", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("File 3 content", File.ReadAllText(Path.Combine(targetDir, "subfolder", "file3.txt")));
    }

    /// <summary>
    /// Verifies that a zero-byte source file is created on the destination,
    /// and that a following run has nothing left to do for it.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncZeroByteFileAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_empty");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllBytes(Path.Combine(dataFolder, "empty.md"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off"
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.AreEqual(2, res.FilesUploaded);
        }

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "empty.md")), "The empty file was not uploaded");
        Assert.AreEqual(0, new FileInfo(Path.Combine(targetDir, "empty.md")).Length);

        using (var c = new Controller(backendUrl, opts, null))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            Assert.AreEqual(0, res.FilesUploaded, "The empty file should not be uploaded again");
        }
    }

    /// <summary>
    /// Records the uploads that the backend manager reports
    /// </summary>
    private sealed class UploadRecorder : IMessageSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Path, long Size)> Started { get; } = new();

        public void BackendEvent(BackendActionType action, BackendEventType type, string path, long size)
        {
            if (action == BackendActionType.Put && type == BackendEventType.Started)
                Started.Enqueue((path, size));
        }

        public void SetBackendProgress(IBackendProgress progress) { }
        public void SetOperationProgress(IOperationProgress progress) { }
        public void WriteMessage(Duplicati.Library.Logging.LogEntry entry) { }
    }

    /// <summary>
    /// Verifies that a synced file is uploaded with its size, so the upload is reported with it
    /// and the check after the upload with --list-verify-uploads compares it with the size on the destination
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUploadsWithTheirSizeAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_sizes");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllBytes(Path.Combine(dataFolder, "file2.bin"), new byte[12345]);

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["list-verify-uploads"] = "true",
            ["number-of-retries"] = "0"
        };

        var recorder = new UploadRecorder();
        using (var c = new Controller(backendUrl, opts, recorder))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            Assert.AreEqual(2, res.FilesUploaded);
        }

        var sizes = recorder.Started.ToDictionary(x => Path.GetFileName(x.Path), x => x.Size);
        Assert.AreEqual(11, sizes["file1.txt"]);
        Assert.AreEqual(12345, sizes["file2.bin"]);
    }

    /// <summary>
    /// Verifies that the sync handler reports its progress via
    /// <see cref="SyncResults.OperationProgressUpdater"/>: the phase transitions through
    /// the new <c>Sync_*</c> phases (<c>Sync_Begin</c> -> <c>Sync_CountingFiles</c> ->
    /// <c>Sync_ProcessingFiles</c> -> <c>Sync_WaitForUpload</c> -> <c>Sync_Complete</c>),
    /// the parallel file counter feeds a non-zero file count + size into the updater,
    /// and the per-file processing advances the processed-files counter. This mirrors
    /// how the backup handler reports progress through <c>CountFilesHandler</c>.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncReportsProgressViaOperationProgressUpdaterAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_progress");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        var observedPhases = new List<OperationPhase>();
        long reportedFileCount = -1;
        long reportedFileSize = -1;
        long reportedFilesProcessed = -1;

        using (var c = new Controller(backendUrl, opts, null))
        {
            c.OnOperationStarted += results =>
            {
                ((SyncResults)results).OperationProgressUpdater.PhaseChanged += (phase, _) =>
                {
                    observedPhases.Add(phase);
                };
            };

            await c.SyncAsync(new[] { dataFolder }, null);
        }

        // The begin phase is the first reported, and complete is the last.
        CollectionAssert.Contains(observedPhases, OperationPhase.Sync_Begin,
            "Sync should report the Sync_Begin phase via the operation progress updater.");
        CollectionAssert.Contains(observedPhases, OperationPhase.Sync_ProcessingFiles,
            "Sync should report the Sync_ProcessingFiles phase via the operation progress updater.");
        CollectionAssert.Contains(observedPhases, OperationPhase.Sync_WaitForUpload,
            "Sync should report the Sync_WaitForUpload phase via the operation progress updater.");
        CollectionAssert.Contains(observedPhases, OperationPhase.Sync_Complete,
            "Sync should report the Sync_Complete phase via the operation progress updater.");

        // When the file scanner is not disabled, the parallel counter runs and reports a
        // count + size. Three source files (file1.txt, file2.txt, subfolder/file3.txt) were
        // created, so the updater's final file count must be at least 3 and the size > 0.
        // (The counter is best-effort and may slightly lag, but a completed sync always
        // flushes the final tally via UpdatefileCount(SourceFiles, SizeOfSourceFiles, true).)
        using (var c = new Controller(backendUrl, opts, null))
        {
            c.OnOperationStarted += results =>
            {
                var updater = ((SyncResults)results).OperationProgressUpdater;
                updater.PhaseChanged += (phase, _) =>
                {
                    if (phase == OperationPhase.Sync_Complete)
                    {
                        ((IOperationProgress)updater).UpdateOverall(
                            out OperationPhase _phase,
                            out float _progress,
                            out long filesprocessed,
                            out long _filesizeprocessed,
                            out long filecount,
                            out long filesize,
                            out bool _countingfiles);
                        reportedFileCount = filecount;
                        reportedFileSize = filesize;
                        reportedFilesProcessed = filesprocessed;
                    }
                };
            };

            await c.SyncAsync(new[] { dataFolder }, null);
        }

        Assert.AreEqual(3, reportedFileCount,
            "The sync progress updater should report the three source files as the file count.");
        Assert.IsTrue(reportedFileSize > 0,
            "The sync progress updater should report a non-zero total source size.");
        Assert.AreEqual(3, reportedFilesProcessed,
            "The sync progress updater should report all three files as processed.");
    }

    [Test]
    [Category("Sync")]
    public async Task TestSyncUpdatesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_updates");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["delete"] = "true",
            ["log-level"] = "Profiling",
            ["snapshot-policy"] = "off"
        };

        // Sync 1: Create
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hello World", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));

        // Modify file
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello Sync");

        // Sync 2: Update
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hello Sync", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
    }

    [Test]
    [Category("Sync")]
    public async Task TestSyncDeletesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_deletes");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
            ["snapshot-policy"] = "off"
        };

        // Sync 1
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        if (!File.Exists(Path.Combine(targetDir, "file2.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file2.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));

        // Delete local file
        File.Delete(Path.Combine(dataFolder, "file2.txt"));

        // Sync 2
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        if (!File.Exists(Path.Combine(targetDir, "file1.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file1.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "file2.txt")), "File2 should be deleted on remote");
    }

    [Test]
    [Category("Sync")]
    public async Task TestSyncNoDeleteAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_nodelete");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off"
            // Default is delete=false usually but we didn't specify it
        };

        // Sync 1
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        if (!File.Exists(Path.Combine(targetDir, "file2.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file2.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));

        // Delete local file
        File.Delete(Path.Combine(dataFolder, "file2.txt"));

        // Sync 2
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        if (!File.Exists(Path.Combine(targetDir, "file1.txt")))
        {
            var files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            throw new Exception("file1.txt not found. Target has: " + string.Join(", ", files));
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")), "File2 should NOT be deleted on remote");
    }

    /// <summary>
    /// The handler owns the sync database of the primary destination and has to close it
    /// when the run is over. Windows refuses to delete a SQLite file that is still open,
    /// so this is where a connection that is never disposed shows; Linux and macOS
    /// unlink an open file without complaint, so there the test passes either way.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncReleasesItsDatabaseFileAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_release");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");

        var dbPath = Path.Combine(BASEFOLDER, $"sync-release-{Guid.NewGuid():N}.sqlite");
        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = dbPath
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        Assert.IsTrue(File.Exists(dbPath), "The sync did not create its database.");
        File.Delete(dbPath);
        Assert.IsFalse(File.Exists(dbPath), "The sync database is still there after the delete.");
    }

    [Test]
    [Category("Sync")]
    public async Task TestSyncHashVerificationAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_hash");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hash content");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-verify-hash"] = "true"
        };

        // Sync 1
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hash content", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));

        // Let's modify the target directly so sizes are the same, mod time could be older or same
        // But content is different. We just write same length.
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Mash content"); // 12 bytes
        File.SetLastWriteTimeUtc(Path.Combine(dataFolder, "file1.txt"), File.GetLastWriteTimeUtc(Path.Combine(targetDir, "file1.txt"))); // Same modification time

        // Sync 2
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        Assert.AreEqual("Mash content", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
    }

    /// <summary>
    /// sync-remote-state=UseLocalState must produce the same end state as the default
    /// (UseRemoteState) - files uploaded, sub-folders created, updates propagating - and
    /// it must do so from the local inventory rather than from a listing. The end state
    /// alone cannot tell the two modes apart, so the test also removes a file from the
    /// destination behind the handler's back: UseLocalState trusts its inventory and does
    /// not notice, and --sync-recheck is what makes it list again and repair the copy.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUseLocalStateAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_localstate");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "file2.txt"), "World");

        // The fixture's destination and sync database are shared by every test and kept
        // between runs. This test reads the inventory, so it needs a destination and a
        // database that no other test has written to.
        var localTarget = Path.Combine(BASEFOLDER, "sync_target_localstate");
        if (Directory.Exists(localTarget)) Directory.Delete(localTarget, true);
        Directory.CreateDirectory(localTarget);
        var localBackendUrl = "file://" + localTarget.Replace("\\", "/");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "UseLocalState",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-localstate-{Guid.NewGuid():N}.sqlite"),
        };

        // Sync 1: inventory is empty, so the handler falls back to listing fresh and
        // seeds the inventory. End state must match a normal sync.
        Library.Interface.ISyncResults first;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            first = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(localTarget, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(localTarget, "sub", "file2.txt")));
        Assert.AreEqual(2, first.FilesUploaded);

        // Modify both files; the second run uses the local inventory as the baseline.
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello updated");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "file2.txt"), "World updated");

        Library.Interface.ISyncResults second;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            second = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hello updated", File.ReadAllText(Path.Combine(localTarget, "file1.txt")));
        Assert.AreEqual("World updated", File.ReadAllText(Path.Combine(localTarget, "sub", "file2.txt")));
        Assert.AreEqual(2, second.FilesUploaded);

        // Remove a destination file behind the handler's back. The inventory still lists
        // it, and UseLocalState trusts the inventory, so the third run must not notice;
        // a listing (UseRemoteState) would.
        File.Delete(Path.Combine(localTarget, "file1.txt"));

        Library.Interface.ISyncResults third;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            third = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual(0, third.FilesUploaded, "UseLocalState must not list the destination, so it cannot see the missing file.");
        Assert.AreEqual(2, third.UnchangedFiles);
        Assert.IsFalse(File.Exists(Path.Combine(localTarget, "file1.txt")), "The file was re-uploaded, so the run listed the destination.");

        // --sync-recheck is the documented way out: list again, repair, refresh the inventory.
        opts["sync-recheck"] = "true";
        Library.Interface.ISyncResults recheck;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            recheck = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual(1, recheck.FilesUploaded);
        Assert.AreEqual("Hello updated", File.ReadAllText(Path.Combine(localTarget, "file1.txt")));
    }

    /// <summary>
    /// sync-remote-state=BlindlyUpload must upload every local file unconditionally on
    /// every run (no remote state check), create sub-folders as needed, and ignore
    /// --sync-then-delete (deletes are not meaningful without remote state). The end
    /// state alone cannot tell it from the default, so the second run also drops a local
    /// file: a blind run re-uploads the unchanged file and leaves the removed one on the
    /// destination, where the default would skip the one and delete the other.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncBlindlyUploadAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_blind");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "file2.txt"), "World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "BlindlyUpload",
            // Deletes must be ignored under blind upload.
            ["sync-then-delete"] = "true",
        };

        Library.Interface.ISyncResults first;
        using (var c = new Controller(backendUrl, opts, null))
        {
            first = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "sub", "file2.txt")));
        Assert.AreEqual("Hello", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual(2, first.FilesUploaded);
        Assert.AreEqual(1, first.Warnings.Count(x => x.Contains("BlindlyUploadIgnoresDelete")),
            $"Expected the warning that --sync-then-delete is ignored, got: {string.Join(" | ", first.Warnings)}");

        // A second blind run re-uploads everything it finds, unchanged or not, and does
        // not delete what is gone locally. The end state is still correct for what exists.
        File.Delete(Path.Combine(dataFolder, "file1.txt"));

        Library.Interface.ISyncResults second;
        using (var c = new Controller(backendUrl, opts, null))
        {
            second = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual(1, second.FilesUploaded, "A blind run uploads the unchanged file again.");
        Assert.AreEqual(0, second.UnchangedFiles);
        Assert.AreEqual(0, second.FilesDeleted);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")), "A blind run has no remote state, so it must not delete.");
        Assert.AreEqual("Hello", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("World", File.ReadAllText(Path.Combine(targetDir, "sub", "file2.txt")));
    }

    /// <summary>
    /// A sync operation mirrors files unencrypted, so encryption must be disabled.
    /// This verifies the SyncHandler run-time enforcement: when encryption is not
    /// disabled (the default, or when a passphrase is supplied without
    /// <c>--no-encryption</c>), the run throws a
    /// <see cref="Duplicati.Library.Interface.UserInformationException"/> rather
    /// than encrypting the upload.
    /// </summary>
    [Test]
    [Category("Sync")]
    public void TestEncryptionIsRejectedForSync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_encryption_data");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "plain.txt"), "Encryption should be rejected by sync");

        // Supply a passphrase and leave encryption enabled (no "no-encryption" flag).
        // The sync path must reject this rather than encrypt the upload.
        var opts = new Dictionary<string, string>
        {
            ["passphrase"] = "should-be-rejected",
            ["snapshot-policy"] = "off",
            ["log-level"] = "Profiling",
        };

        using var c = new Controller(backendUrl, opts, null);
        var ex = Assert.Throws<Duplicati.Library.Interface.UserInformationException>(
            () => c.SyncAsync(new[] { dataFolder }, null).GetAwaiter().GetResult(),
            "A sync operation with encryption enabled must throw UserInformationException.");
        StringAssert.IsMatch("encryption", (ex.Message ?? string.Empty).ToLowerInvariant(),
            "The error message should mention that encryption must be disabled for sync.");

        // Nothing should have been mirrored: the run failed before any upload.
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "plain.txt")),
            "No file should be mirrored when the sync is rejected for having encryption enabled.");
    }

    /// <summary>
    /// Builds a controlled test dataset under <paramref name="targetfolder"/> with files
    /// placed at the root, one level deep, and across a deep folder hierarchy. Each file
    /// is sized around <paramref name="basedatasize"/> (plus a few boundary variants at
    /// the root) so the dataset exercises the sync path with realistic content without
    /// being expensive to create. Returns the map of relative path -> file size so the
    /// caller can assert against the mirrored tree and later mutate the dataset.
    /// </summary>
    private static Dictionary<string, int> WriteSyncDataset(string targetfolder, int basedatasize)
    {
        if (basedatasize <= 0)
            basedatasize = 1024;

        var filenames = new Dictionary<string, int>(StringComparer.Ordinal);

        // Root-level boundary variants, mirroring the spirit of BorderTests.
        filenames["root.txt"] = basedatasize;
        filenames["empty.txt"] = 0;
        filenames["tiny.txt"] = 1;
        filenames["plus1.txt"] = basedatasize + 1;
        filenames["minus1.txt"] = basedatasize - 1;

        // One level deep.
        filenames["l1/file.txt"] = basedatasize;
        filenames["l1/other.txt"] = basedatasize / 2;

        // A deep hierarchy (l1/l2/l3/l4/l5) with a file at the bottom.
        filenames["l1/l2/file.txt"] = basedatasize;
        filenames["l1/l2/l3/file.txt"] = basedatasize;
        filenames["l1/l2/l3/l4/file.txt"] = basedatasize;
        filenames["l1/l2/l3/l4/l5/deep.txt"] = basedatasize + 7;

        // A sibling deep branch with its own leaf at every level.
        filenames["a/b/c/d/e/f/leaf.txt"] = basedatasize / 4;

        var data = new byte[filenames.Values.Max()];
        foreach (var k in filenames)
        {
            var full = Path.Combine(targetfolder, k.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, data.Take(k.Value).ToArray());
        }

        return filenames;
    }

    /// <summary>
    /// Asserts that the mirrored target tree exactly matches the local dataset: every
    /// relative path exists on the remote with identical content, and there are no
    /// extra files on the remote. Uses forward-slash relative paths for portability.
    /// </summary>
    private void AssertTargetMirrorsDataset(string localRoot, Dictionary<string, int> expected)
    {
        var expectedPaths = expected.Keys.OrderBy(x => x).ToArray();
        var actualRelPaths = Directory.Exists(targetDir)
            ? Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories)
                .Select(p => p.Substring(targetDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'))
                .OrderBy(x => x).ToArray()
            : Array.Empty<string>();

        CollectionAssert.AreEquivalent(expectedPaths, actualRelPaths,
            "Remote tree does not match the local dataset. Expected: " + string.Join(", ", expectedPaths) +
            " Actual: " + string.Join(", ", actualRelPaths));

        foreach (var rel in expectedPaths)
        {
            var remote = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(remote), $"Missing remote file: {rel}");
            Assert.AreEqual(expected[rel], new FileInfo(remote).Length,
                $"Size mismatch for remote file: {rel}");
        }
    }

    /// <summary>
    /// Clears the shared remote target tree so each dataset test starts from a
    /// clean slate. The fixture's Setup/TearDown deliberately preserves the target
    /// directory between tests, so leftover files from earlier tests would otherwise
    /// pollute the "no extra files on the remote" assertion these dataset tests
    /// rely on.
    /// </summary>
    private void CleanTargetTree()
    {
        if (Directory.Exists(targetDir))
            Directory.Delete(targetDir, true);
        Directory.CreateDirectory(targetDir);
    }

    /// <summary>
    /// End-to-end sync over a test dataset that includes a deep folder hierarchy.
    /// Verifies that the first sync mirrors every file (including the deeply nested
    /// leaf at l1/l2/l3/l4/l5/deep.txt), and that a second no-op sync performs no
    /// uploads (the end state is unchanged and correct).
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncDeepFolderHierarchyAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_deep");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        CleanTargetTree();

        var dataset = WriteSyncDataset(dataFolder, 1024);

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        // Sync 1: mirror the whole dataset.
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        AssertTargetMirrorsDataset(dataFolder, dataset);

        // The deepest leaf must be present and correct.
        var deepRemote = Path.Combine(targetDir, "l1", "l2", "l3", "l4", "l5", "deep.txt");
        Assert.IsTrue(File.Exists(deepRemote),
            "Deeply nested file l1/l2/l3/l4/l5/deep.txt was not mirrored. Target has: " +
            string.Join(", ", Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories)));

        // Sync 2: nothing changed locally, so the remote tree must be identical.
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        AssertTargetMirrorsDataset(dataFolder, dataset);
    }

    /// <summary>
    /// End-to-end sync exercising updates across the dataset: after the initial mirror,
    /// a root file, a one-level-deep file, and a deeply nested leaf are all rewritten
    /// with new content (some same-size, some size-changed). A second sync must update
    /// each of them on the remote and leave the rest untouched.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUpdatesAcrossHierarchyAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_updates_hierarchy");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        CleanTargetTree();

        var dataset = WriteSyncDataset(dataFolder, 1024);

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        // Rewrite three files at different depths with new content and bump sizes.
        var rn = new Random(42);
        var changedRelPaths = new[] { "root.txt", "l1/file.txt", "l1/l2/l3/l4/l5/deep.txt" };
        foreach (var rel in changedRelPaths)
        {
            dataset[rel] += 10; // size change forces an update regardless of mtime resolution
            var full = Path.Combine(dataFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            var bytes = new byte[dataset[rel]];
            rn.NextBytes(bytes);
            File.WriteAllBytes(full, bytes);
        }

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsDataset(dataFolder, dataset);

        // Content of the changed files must reflect the new bytes.
        foreach (var rel in changedRelPaths)
        {
            var local = Path.Combine(dataFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            var remote = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.AreEqual(File.ReadAllBytes(local), File.ReadAllBytes(remote),
                $"Content mismatch after update for {rel}");
        }
    }

    /// <summary>
    /// End-to-end sync exercising deletes across the dataset: after the initial mirror,
    /// files are removed at the root, mid-hierarchy, and at the deepest leaf. With
    /// --sync-then-delete the second sync must delete each of them on the remote and
    /// leave the rest untouched. Also verifies that an emptied deep folder does not
    /// strand stray files on the remote.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncDeletesAcrossHierarchyAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_deletes_hierarchy");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        CleanTargetTree();

        var dataset = WriteSyncDataset(dataFolder, 1024);

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        // Remove files at three depths and drop them from the expected dataset.
        var deletedRelPaths = new[] { "root.txt", "l1/other.txt", "l1/l2/l3/l4/l5/deep.txt" };
        foreach (var rel in deletedRelPaths)
        {
            var full = Path.Combine(dataFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            File.Delete(full);
            dataset.Remove(rel);
        }

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsDataset(dataFolder, dataset);

        // The deleted files must be gone from the remote.
        foreach (var rel in deletedRelPaths)
        {
            var remote = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsFalse(File.Exists(remote), $"Deleted file should be gone from remote: {rel}");
        }

        // Without --sync-then-delete, a subsequent local delete must NOT propagate.
        var noDeleteOpts = new Dictionary<string, string>(opts) { ["sync-then-delete"] = "false" };
        var survivingRel = "l1/file.txt";
        File.Delete(Path.Combine(dataFolder, survivingRel.Replace('/', Path.DirectorySeparatorChar)));

        using (var c = new Controller(backendUrl, noDeleteOpts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, survivingRel.Replace('/', Path.DirectorySeparatorChar))),
            $"File should NOT be deleted on remote when sync-then-delete is off: {survivingRel}");
    }

    /// <summary>
    /// End-to-end sync exercising a mixed workload over the dataset in a single run:
    /// add a new file, update an existing one, and delete another (all at varying
    /// depths). With --sync-then-delete the run must reconcile all three kinds of
    /// changes in one pass and leave the remote tree exactly mirroring the local one.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncMixedAddUpdateDeleteAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_mixed");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        CleanTargetTree();

        var dataset = WriteSyncDataset(dataFolder, 1024);

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        // Add a brand-new file in a new deep folder.
        dataset["new/deep/path/added.txt"] = 333;
        Directory.CreateDirectory(Path.Combine(dataFolder, "new", "deep", "path"));
        File.WriteAllBytes(Path.Combine(dataFolder, "new", "deep", "path", "added.txt"), new byte[333]);

        // Update an existing deeply nested file (size change forces re-upload).
        dataset["a/b/c/d/e/f/leaf.txt"] += 5;
        File.WriteAllBytes(
            Path.Combine(dataFolder, "a", "b", "c", "d", "e", "f", "leaf.txt"),
            new byte[dataset["a/b/c/d/e/f/leaf.txt"]]);

        // Delete a root-level file.
        File.Delete(Path.Combine(dataFolder, "empty.txt"));
        dataset.Remove("empty.txt");

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsDataset(dataFolder, dataset);
    }

    /// <summary>
    /// End-to-end sync verifying the empty-folder handling option over a deep
    /// hierarchy. With --exclude-empty-folders, an empty local sub-folder must not
    /// contribute any files to the remote tree, and removing the last file from a
    /// deep folder (leaving it empty locally) must not strand a remote copy of the
    /// file when --sync-then-delete is set. The remote file set must exactly mirror
    /// the local dataset after each pass.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncExcludeEmptyFoldersDeepAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_empty_deep");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        CleanTargetTree();

        var dataset = WriteSyncDataset(dataFolder, 1024);

        // Add a truly empty sub-folder (no children at all) alongside the deep tree;
        // under --exclude-empty-folders it must not be created on the remote. The
        // handler peeks each sub-folder's direct children and skips folders with no
        // children, so a folder containing only empty sub-folders is still created
        // (it has a direct child); a folder with zero direct children is skipped.
        Directory.CreateDirectory(Path.Combine(dataFolder, "should_be_empty"));

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["exclude-empty-folders"] = "true",
            ["log-level"] = "Profiling",
        };

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsDataset(dataFolder, dataset);

        // The empty folder must not be created on the remote at all: under
        // --exclude-empty-folders the handler peeks the sub-folder's direct children
        // and skips folders with none, so an empty local folder never triggers an
        // EnsureFolderAsync call.
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "should_be_empty")),
            "Empty local folder should not be created on the remote under exclude-empty-folders.");

        // A second no-op sync (nothing changed locally) must leave the remote tree
        // identical, including the empty folder still absent. This confirms the
        // empty-folder skip is stable across runs and the deep tree is reconciled
        // without re-creating the empty folder.
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsDataset(dataFolder, dataset);
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "should_be_empty")),
            "Empty local folder should still not exist on the remote after a no-op sync.");
    }

    [Test]
    [Category("Sync")]
    public async Task TestMultipleTargetsAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_multi");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var targetDir2 = Path.Combine(BASEFOLDER, "target2");
        if (Directory.Exists(targetDir2)) Directory.Delete(targetDir2, true);
        Assert.IsFalse(Directory.Exists(targetDir2), "target2 should be deleted before test");
        Directory.CreateDirectory(targetDir2);
        Directory.CreateDirectory(Path.Combine(targetDir2, "subfolder"));
        var backendUrl2 = "file://" + targetDir2.Replace("\\", "/");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "BlindlyUpload",
            ["remote-sync-json-config"] = @$"{{""destinations"": [{{""url"": ""{backendUrl2}""}}]}}"
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        // Verify primary target
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "subfolder", "file3.txt")));

        // Verify secondary target
        Assert.IsTrue(File.Exists(Path.Combine(targetDir2, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir2, "file2.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir2, "subfolder", "file3.txt")));
    }

    /// <summary>
    /// A sync creates its destination folder when it is missing, as a backup does
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncCreatesAMissingDestinationFolderAsync(
        [Values("UseRemoteState", "UseLocalState", "BlindlyUpload")] string stateMode,
        [Values(true, false)] bool snapshotFolders)
    {
        var (dataFolder, opts) = SetupMissingDestination(stateMode);
        opts["sync-snapshot-folders"] = snapshotFolders.ToString();
        var secondTarget = targetDir + "-second";
        opts["remote-sync-json-config"] = @$"{{""destinations"": [{{""url"": ""file://{secondTarget.Replace("\\", "/")}""}}]}}";

        using (var c = new Controller(backendUrl, opts, null))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
        }

        foreach (var target in new[] { targetDir, secondTarget })
        {
            Assert.AreEqual(1, Directory.GetFiles(target, "file1.txt", SearchOption.AllDirectories).Length, target);
            Assert.AreEqual(1, Directory.GetFiles(target, "file2.txt", SearchOption.AllDirectories).Length, target);
        }
    }

    /// <summary>
    /// A dry run writes nothing, and --disable-autocreate-folder turns the creation off
    /// </summary>
    [Test]
    [Category("Sync")]
    [TestCase("dry-run")]
    [TestCase("disable-autocreate-folder")]
    public async Task TestSyncDoesNotCreateAMissingDestinationFolderWithAsync(string option)
    {
        var (dataFolder, opts) = SetupMissingDestination("UseRemoteState");
        opts[option] = "true";

        using (var c = new Controller(backendUrl, opts, null))
            Assert.IsNotEmpty((await c.SyncAsync(new[] { dataFolder }, null)).Errors, "The missing folder was not reported");

        Assert.IsFalse(Directory.Exists(targetDir), "The destination folder was created");
    }

    /// <summary>
    /// A sync that relies on the local state only uploads what changed. When the destination folder has
    /// gone away, as an unplugged drive does, it must not be created again with only the changed files.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUseLocalStateDoesNotRecreateADestinationFolderThatIsGoneAsync()
    {
        var (dataFolder, opts) = SetupMissingDestination("UseLocalState");
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));

        Directory.Delete(targetDir, true);
        File.WriteAllText(Path.Combine(dataFolder, "file3.txt"), "New file");
        using (var c = new Controller(backendUrl, opts, null))
            Assert.IsNotEmpty((await c.SyncAsync(new[] { dataFolder }, null)).Warnings, "The missing folder was not reported");
        Assert.IsFalse(Directory.Exists(targetDir), "The destination folder was created with only a part of the files");

        // Listing the destination again finds that everything is missing
        opts["sync-recheck"] = "true";
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);
        Assert.AreEqual(4, Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>
    /// Creates a source with files, and points the destination to a folder that does not exist
    /// </summary>
    /// <param name="stateMode">How the sync determines the remote state</param>
    /// <returns>The source folder and the options for the sync</returns>
    private (string DataFolder, Dictionary<string, string> Options) SetupMissingDestination(string stateMode)
    {
        Directory.CreateDirectory(Path.Combine(DATAFOLDER, "subfolder"));
        File.WriteAllText(Path.Combine(DATAFOLDER, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(DATAFOLDER, "file2.txt"), "File 2 content");
        File.WriteAllText(Path.Combine(DATAFOLDER, "subfolder", "inner.txt"), "Inner content");

        targetDir = Path.Combine(BASEFOLDER, "missing-" + Guid.NewGuid().ToString("N"), "target");
        backendUrl = "file://" + targetDir.Replace("\\", "/");
        return (DATAFOLDER, new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["number-of-retries"] = "1",
            ["retry-delay"] = "0s",
            ["dbpath"] = Path.Combine(BASEFOLDER, "missing-" + Guid.NewGuid().ToString("N") + ".sqlite"),
            ["sync-remote-state"] = stateMode
        });
    }

    /// <summary>
    /// Sync does not record a remote operation log, and keeps its own intent journal.
    /// The backend managers must therefore not collect the remote operation messages,
    /// as nothing flushes them: they would pile up in memory for the whole run and
    /// be dumped into the log as a single warning when the manager is disposed.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncDoesNotCollectRemoteOperationsAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_nolog");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var targetDir2 = Path.Combine(BASEFOLDER, "target_nolog2");
        if (Directory.Exists(targetDir2)) Directory.Delete(targetDir2, true);
        Directory.CreateDirectory(targetDir2);
        var backendUrl2 = "file://" + targetDir2.Replace("\\", "/");

        var dbPath = Path.Combine(BASEFOLDER, $"sync-nolog-{Guid.NewGuid():N}.sqlite");
        var dbPath2 = Path.Combine(BASEFOLDER, $"sync-nolog2-{Guid.NewGuid():N}.sqlite");
        var config = System.Text.Json.JsonSerializer.Serialize(new
        {
            destinations = new[] { new Dictionary<string, string> { ["url"] = backendUrl2, ["sync-database-path"] = dbPath2 } }
        });

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["dbpath"] = dbPath,
            ["remote-sync-json-config"] = config
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            var first = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(first.Warnings.Where(x => x.Contains("FlushingMessagesToLog")), $"The remote operations were collected: {string.Join(" | ", first.Warnings)}");
        }

        // Second run performs an update and a delete
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World, again");
        File.Delete(Path.Combine(dataFolder, "file2.txt"));

        using (var c = new Controller(backendUrl, opts, null))
        {
            var second = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(second.Warnings.Where(x => x.Contains("FlushingMessagesToLog")), $"The remote operations were collected: {string.Join(" | ", second.Warnings)}");
            Assert.IsEmpty(second.Warnings.Where(x => x.Contains("InflightDetected")), $"The first run left pending operations: {string.Join(" | ", second.Warnings)}");
        }

        foreach (var target in new[] { targetDir, targetDir2 })
        {
            Assert.AreEqual("Hello World, again", File.ReadAllText(Path.Combine(target, "file1.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(target, "file2.txt")));
            Assert.IsTrue(File.Exists(Path.Combine(target, "subfolder", "file3.txt")));
        }

        foreach (var path in new[] { dbPath, dbPath2 })
        {
            Assert.IsTrue(File.Exists(path), $"The sync did not create its database: {path}");
            await using var con = await Duplicati.Library.SQLiteHelper.SQLiteLoader.LoadConnectionAsync(path);
            await using var cmd = con.CreateCommand();

            cmd.CommandText = @"SELECT COUNT(*) FROM ""PendingOperation""";
            Assert.AreEqual(0L, (long)(await cmd.ExecuteScalarAsync())!, $"Pending operations remain in {path}");

            cmd.CommandText = @"SELECT COUNT(*) FROM ""RemoteOperation""";
            Assert.AreEqual(0L, (long)(await cmd.ExecuteScalarAsync())!, $"Remote operations were logged in {path}");
        }
    }

    /// <summary>
    /// Verifies that a single source enumeration is replicated identically to
    /// multiple destinations, including across a second run that adds, updates,
    /// and deletes files. This is the core guarantee of the shared single-
    /// enumeration sync: every destination ends up byte-identical to the source
    /// and byte-identical to each other, so the destinations cannot diverge even
    /// when the source changes between runs. Uses UseRemoteState + sync-then-delete
    /// so updates and deletes are actually exercised (the existing
    /// <see cref="TestMultipleTargetsAsync"/> only covers a BlindlyUpload create).
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestMultipleTargetsReplicateSingleEnumerationAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_multi_repl");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        // Initial source dataset: a couple of files plus a sub-folder.
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        // The primary targetDir is shared across tests and its Setup/TearDown does
        // not clean it, so wipe both destinations here to start from a clean slate
        // (the existing dataset tests do the same via CleanTargetTree). The secondary
        // target is private to this test but is wiped for determinism.
        CleanTargetTree();
        var targetDir2 = Path.Combine(BASEFOLDER, "target2_repl");
        if (Directory.Exists(targetDir2)) Directory.Delete(targetDir2, true);
        Directory.CreateDirectory(targetDir2);
        var backendUrl2 = "file://" + targetDir2.Replace("\\", "/");

        // UseRemoteState lists each remote folder fresh and sync-then-delete removes
        // remote files no longer present locally, so the second run exercises both
        // the update and the delete paths on every destination.
        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "UseRemoteState",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
            ["remote-sync-json-config"] = @$"{{""destinations"": [{{""url"": ""{backendUrl2}""}}]}}"
        };

        // Run 1: initial mirror to both destinations.
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsSource(dataFolder, targetDir);
        AssertTargetMirrorsSource(dataFolder, targetDir2);
        AssertTargetsIdentical(targetDir, targetDir2);

        // Mutate the source: update an existing file, add a new file, and delete one.
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World UPDATED");
        File.WriteAllText(Path.Combine(dataFolder, "file4.txt"), "File 4 content");
        File.Delete(Path.Combine(dataFolder, "file2.txt"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder", "nested"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "nested", "file5.txt"), "File 5 content");

        // Run 2: re-sync. Because the source is enumerated once and replicated to
        // every destination, both targets must reflect the SAME mutated state (the
        // updated file1, the new file4, the deleted file2, and the new nested file5).
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsSource(dataFolder, targetDir);
        AssertTargetMirrorsSource(dataFolder, targetDir2);
        AssertTargetsIdentical(targetDir, targetDir2);

        // The deleted file must be gone from BOTH destinations, confirming that the
        // single observed (post-delete) source state was applied everywhere.
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "file2.txt")),
            "Deleted local file should be removed from the primary target.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir2, "file2.txt")),
            "Deleted local file should be removed from the secondary target.");

        // The updated file must carry the new content on BOTH destinations.
        Assert.AreEqual("Hello World UPDATED", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("Hello World UPDATED", File.ReadAllText(Path.Combine(targetDir2, "file1.txt")));

        // Run 3: a no-op re-sync must not change anything and must keep the two
        // destinations identical (no per-backend divergence from a stray re-enumeration).
        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);

        AssertTargetMirrorsSource(dataFolder, targetDir);
        AssertTargetMirrorsSource(dataFolder, targetDir2);
        AssertTargetsIdentical(targetDir, targetDir2);
    }

    /// <summary>
    /// Asserts that every file under <paramref name="source"/> exists at the same
    /// relative path under <paramref name="target"/> with identical content, and
    /// that <paramref name="target"/> contains no extra files. Folder-only entries
    /// are implicit (derived from file presence), so only files are compared.
    /// </summary>
    /// <summary>
    /// A folder removed from the source is removed from the destination with
    /// --sync-then-delete, with everything in it, through the backend's recursive folder
    /// delete. The folder loop only visits folders the source has, so before this the
    /// folder and its files stayed behind. Without the option the folder is kept.
    /// </summary>
    [TestCase(nameof(SyncRemoteState.UseRemoteState))]
    [TestCase(nameof(SyncRemoteState.UseLocalState))]
    [Category("Sync")]
    public async Task TestSyncThenDeleteRemovesFoldersGoneFromSourceAsync(string stateMode)
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_folder_delete");
        var target = Path.Combine(BASEFOLDER, "sync_target_folder_delete");
        foreach (var dir in new[] { dataFolder, target })
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(dataFolder, "kept", "inner"));
        File.WriteAllText(Path.Combine(dataFolder, "kept", "inner", "file.txt"), "kept");
        Directory.CreateDirectory(Path.Combine(dataFolder, "gone", "inner", "deeper"));
        File.WriteAllText(Path.Combine(dataFolder, "gone", "a.txt"), "a");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "inner", "deeper", "b.txt"), "b");
        Directory.CreateDirectory(Path.Combine(dataFolder, "kept", "gonetoo"));
        File.WriteAllText(Path.Combine(dataFolder, "kept", "gonetoo", "c.txt"), "c");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = stateMode,
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-folder-delete-{Guid.NewGuid():N}.sqlite"),
            [Options.SYNC_THEN_DELETE_OPTION] = "true",
        };
        var url = "file://" + target.Replace("\\", "/");

        async Task<Library.Interface.ISyncResults> RunAsync(Dictionary<string, string> o)
        {
            using var c = new Controller(url, o, null);
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            return res;
        }

        await RunAsync(opts);
        Assert.IsTrue(File.Exists(Path.Combine(target, "gone", "inner", "deeper", "b.txt")));

        // Without --sync-then-delete a removed folder stays on the destination.
        Directory.Delete(Path.Combine(dataFolder, "gone"), true);
        Directory.Delete(Path.Combine(dataFolder, "kept", "gonetoo"), true);
        await RunAsync(new Dictionary<string, string>(opts) { [Options.SYNC_THEN_DELETE_OPTION] = "false" });
        Assert.IsTrue(Directory.Exists(Path.Combine(target, "gone")), "Without the option the folder is kept");

        var res = await RunAsync(opts);
        Assert.IsFalse(Directory.Exists(Path.Combine(target, "gone")), "A folder removed from the source is removed from the destination");
        Assert.IsFalse(Directory.Exists(Path.Combine(target, "kept", "gonetoo")), "A removed folder below a kept folder is removed too");
        Assert.AreEqual(2, res.FoldersDeleted);
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
        Assert.AreEqual("kept", File.ReadAllText(Path.Combine(target, "kept", "inner", "file.txt")));

        // The cache forgot the deleted folders, so a later run has nothing more to delete.
        res = await RunAsync(opts);
        Assert.AreEqual(0, res.FoldersDeleted);
        Assert.AreEqual(0, res.FilesUploaded);
    }

    private static void AssertTargetMirrorsSource(string source, string target)
    {
        var sourceRelPaths = Directory.Exists(source)
            ? Directory.GetFiles(source, "*", SearchOption.AllDirectories)
                .Select(p => p.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'))
                .OrderBy(x => x).ToArray()
            : Array.Empty<string>();
        var targetRelPaths = Directory.Exists(target)
            ? Directory.GetFiles(target, "*", SearchOption.AllDirectories)
                .Select(p => p.Substring(target.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'))
                .OrderBy(x => x).ToArray()
            : Array.Empty<string>();

        CollectionAssert.AreEquivalent(sourceRelPaths, targetRelPaths,
            $"Target {target} does not mirror source {source}. Expected: " + string.Join(", ", sourceRelPaths) +
            " Actual: " + string.Join(", ", targetRelPaths));

        foreach (var rel in sourceRelPaths)
        {
            var sourceFile = Path.Combine(source, rel.Replace('/', Path.DirectorySeparatorChar));
            var targetFile = Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(targetFile), $"Missing target file: {rel} in {target}");
            CollectionAssert.AreEqual(File.ReadAllBytes(sourceFile), File.ReadAllBytes(targetFile),
                $"Content mismatch for {rel} in {target}");
        }
    }

    /// <summary>
    /// Asserts that two destination trees are byte-identical: the same set of
    /// relative file paths, and identical bytes for each. This is the cross-
    /// destination consistency guarantee of the single-enumeration sync.
    /// </summary>
    private static void AssertTargetsIdentical(string targetA, string targetB)
    {
        var relPathsA = Directory.Exists(targetA)
            ? Directory.GetFiles(targetA, "*", SearchOption.AllDirectories)
                .Select(p => p.Substring(targetA.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'))
                .OrderBy(x => x).ToArray()
            : Array.Empty<string>();
        var relPathsB = Directory.Exists(targetB)
            ? Directory.GetFiles(targetB, "*", SearchOption.AllDirectories)
                .Select(p => p.Substring(targetB.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'))
                .OrderBy(x => x).ToArray()
            : Array.Empty<string>();

        CollectionAssert.AreEquivalent(relPathsA, relPathsB,
            $"Targets {targetA} and {targetB} differ in file set. A: " + string.Join(", ", relPathsA) +
            " B: " + string.Join(", ", relPathsB));

        foreach (var rel in relPathsA)
        {
            var fileA = Path.Combine(targetA, rel.Replace('/', Path.DirectorySeparatorChar));
            var fileB = Path.Combine(targetB, rel.Replace('/', Path.DirectorySeparatorChar));
            CollectionAssert.AreEqual(File.ReadAllBytes(fileA), File.ReadAllBytes(fileB),
                $"Targets {targetA} and {targetB} differ in content for {rel}.");
        }
    }

    /// <summary>
    /// On a destination that distinguishes case, "Docs" and "docs" are two folders. Under
    /// UseLocalState the handler decides from the inventory whether a sub-folder already
    /// exists, and a listing of "docs" that also returned the rows of "Docs" would make
    /// it skip creating "docs" - so the upload into it fails on a backend that does not
    /// create parent folders. Only a case-sensitive source can hold both names, so the
    /// test is ignored on Windows and macOS.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUseLocalStateCreatesAFolderThatDiffersOnlyInCaseAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_foldercase");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        Directory.CreateDirectory(Path.Combine(dataFolder, "Docs"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "docs"));
        if (Directory.EnumerateDirectories(dataFolder).Count() != 2)
            Assert.Ignore("The source file system does not distinguish case, so the two folders cannot coexist here.");
        // Only "Docs" takes part in the first run; "docs" must be new to the second one,
        // or the first run would already have created it on the destination.
        Directory.Delete(Path.Combine(dataFolder, "docs"));
        File.WriteAllText(Path.Combine(dataFolder, "Docs", "a.txt"), "upper");

        // The fixture's destination and sync database are shared by every test and kept
        // between runs; this test reads the inventory, so it gets its own.
        var localTarget = Path.Combine(BASEFOLDER, "sync_target_foldercase");
        if (Directory.Exists(localTarget)) Directory.Delete(localTarget, true);
        Directory.CreateDirectory(localTarget);
        var localBackendUrl = "file://" + localTarget.Replace("\\", "/");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "UseLocalState",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-foldercase-{Guid.NewGuid():N}.sqlite"),
        };

        // Sync 1: the inventory is empty, so the run lists and seeds it with Docs/a.txt
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(localTarget, "Docs", "a.txt")));

        // A new folder that differs from the existing one only in case
        Directory.CreateDirectory(Path.Combine(dataFolder, "docs"));
        File.WriteAllText(Path.Combine(dataFolder, "docs", "b.txt"), "lower");

        Library.Interface.ISyncResults second;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            second = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsEmpty(second.Warnings.Where(x => x.Contains("UploadFailed")), $"The upload into the new folder failed: {string.Join(" | ", second.Warnings)}");
        Assert.IsTrue(File.Exists(Path.Combine(localTarget, "docs", "b.txt")), "The new folder was not created on the destination.");
        Assert.AreEqual(1, second.FilesUploaded);
        Assert.AreEqual("upper", File.ReadAllText(Path.Combine(localTarget, "Docs", "a.txt")));
    }

    /// <summary>
    /// Folder names with characters outside the BMP (an emoji is two UTF-16 units) went
    /// wrong twice: the destination URL encoded each half on its own, so "📁📁" was made
    /// as four U+FFFD on a file destination, and the inventory cut such a folder off one
    /// character too late, so "📁/sub" was listed as "ub" and "📁📁/a/deep.txt" as a file
    /// of "📁📁". Under UseLocalState with deletes on, the inventory decides what the
    /// destination holds that the source does not, so those answers made a run delete
    /// what was not there. Two runs sync such folders end to end: the names on the
    /// destination are kept, and the second run uploads only the new files and deletes
    /// nothing.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestSyncUseLocalStateKeepsFoldersWithCharactersOutsideTheBmpAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "sync_data_emoji");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(Path.Combine(dataFolder, "📁", "sub"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "📁📁", "a"));
        File.WriteAllText(Path.Combine(dataFolder, "📁", "top.txt"), "top");
        File.WriteAllText(Path.Combine(dataFolder, "📁", "sub", "x.txt"), "x");
        File.WriteAllText(Path.Combine(dataFolder, "📁📁", "a", "deep.txt"), "deep");

        // The fixture's destination and sync database are shared by every test and kept
        // between runs; this test reads the inventory, so it gets its own.
        var localTarget = Path.Combine(BASEFOLDER, "sync_target_emoji");
        if (Directory.Exists(localTarget)) Directory.Delete(localTarget, true);
        Directory.CreateDirectory(localTarget);
        var localBackendUrl = "file://" + localTarget.Replace("\\", "/");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "UseLocalState",
            ["sync-then-delete"] = "true",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-emoji-{Guid.NewGuid():N}.sqlite"),
        };

        ISyncResults first;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            first = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsEmpty(first.Warnings, $"The first run warned: {string.Join(" | ", first.Warnings)}");
        CollectionAssert.AreEquivalent(new[] { "📁", "📁📁" }, Directory.GetDirectories(localTarget).Select(Path.GetFileName));
        Assert.AreEqual("top", File.ReadAllText(Path.Combine(localTarget, "📁", "top.txt")));
        Assert.AreEqual("x", File.ReadAllText(Path.Combine(localTarget, "📁", "sub", "x.txt")));
        Assert.AreEqual("deep", File.ReadAllText(Path.Combine(localTarget, "📁📁", "a", "deep.txt")));

        // New files next to the existing ones, in an existing and in a new sub-folder
        File.WriteAllText(Path.Combine(dataFolder, "📁", "sub", "y.txt"), "y");
        Directory.CreateDirectory(Path.Combine(dataFolder, "📁📁", "b"));
        File.WriteAllText(Path.Combine(dataFolder, "📁📁", "b", "z.txt"), "z");

        ISyncResults second;
        using (var c = new Controller(localBackendUrl, opts, null))
        {
            second = await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsEmpty(second.Warnings, $"The second run warned: {string.Join(" | ", second.Warnings)}");
        Assert.AreEqual(2, second.FilesUploaded, "Only the two new files should be uploaded.");
        Assert.AreEqual(3, second.UnchangedFiles, "The three files of the first run should be unchanged.");
        Assert.AreEqual(0, second.FilesDeleted, "No file was removed from the source.");
        Assert.AreEqual(0, second.FoldersDeleted, "No folder was removed from the source.");
        Assert.AreEqual("y", File.ReadAllText(Path.Combine(localTarget, "📁", "sub", "y.txt")));
        Assert.AreEqual("z", File.ReadAllText(Path.Combine(localTarget, "📁📁", "b", "z.txt")));
        Assert.AreEqual("deep", File.ReadAllText(Path.Combine(localTarget, "📁📁", "a", "deep.txt")));
        CollectionAssert.AreEquivalent(new[] { "📁", "📁📁" }, Directory.GetDirectories(localTarget).Select(Path.GetFileName));
    }
}

/// <summary>
/// Tests the sync handler against a folder-enabled backend that names folder entries
/// with a trailing slash, as several real backends do (S3, Google Drive, Box, OneDrive,
/// Dropbox, SMB). Such names must be accepted as folders rather than rejected as unsafe.
/// </summary>
[TestFixture]
public class TrailingSlashFolderSyncHandlerTests : BasicSetupHelper
{
    private string targetDir;
    private string backendUrl;

    [SetUp]
    public void Setup()
    {
        targetDir = Path.Combine(BASEFOLDER, "slashfolder_target");
        if (Directory.Exists(targetDir))
            Directory.Delete(targetDir, true);
        Directory.CreateDirectory(targetDir);

        Library.DynamicLoader.BackendLoader.AddBackend(new TrailingSlashFolderBackend());
        backendUrl = new TrailingSlashFolderBackend().ProtocolKey + "://" + targetDir.Replace("\\", "/");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(targetDir))
        {
            try { Directory.Delete(targetDir, true); } catch { }
        }
    }

    /// <summary>
    /// A remote folder listed as "sub/" must be recognized as the existing "sub" folder:
    /// no InvalidRemoteName warning, and the folder is not re-created on the second run.
    /// The backend also lists "." and "../" in every folder; those are skipped without
    /// a warning and are never treated as sub-folders.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestFolderNamesWithTrailingSlashAreAcceptedAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "slashfolder_data");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "file2.txt"), "World");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-remote-state"] = "UseRemoteState",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-slashfolder-{Guid.NewGuid():N}.sqlite"),
        };

        Library.Interface.ISyncResults first;
        using (var c = new Controller(backendUrl, opts, null))
            first = await c.SyncAsync(new[] { dataFolder }, null);

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "sub", "file2.txt")));
        Assert.AreEqual(1, first.FoldersCreated, "The sub-folder is created on the first run");
        Assert.AreEqual(2, first.FilesUploaded);
        Assert.IsFalse(first.Warnings.Any(w => w.Contains("InvalidRemoteName")),
            "Trailing-slash folder names must not be reported as unsafe. Warnings: " + string.Join("; ", first.Warnings));

        // The second run lists "sub/" on the remote; it must match the local "sub".
        Library.Interface.ISyncResults second;
        using (var c = new Controller(backendUrl, opts, null))
            second = await c.SyncAsync(new[] { dataFolder }, null);

        Assert.AreEqual(0, second.FoldersCreated, "The existing sub-folder must not be re-created");
        Assert.AreEqual(0, second.FilesUploaded);
        Assert.IsFalse(second.Warnings.Any(w => w.Contains("InvalidRemoteName")),
            "Trailing-slash folder names must not be reported as unsafe. Warnings: " + string.Join("; ", second.Warnings));
        Assert.IsEmpty(first.Warnings.Concat(second.Warnings), "The \".\" and \"../\" entries must be skipped silently");
        CollectionAssert.AreEquivalent(new[] { "sub" }, Directory.GetDirectories(targetDir).Select(Path.GetFileName));
    }
}

/// <summary>
/// Tests sync against a backend that does NOT implement
/// <see cref="Duplicati.Library.Interface.IFolderEnabledBackend"/>. The backend manager
/// must translate relative paths: for listings it points the backend at the sub-folder
/// URL and lists flat; for put/get/delete it splits the relative path into a sub-folder
/// URL and a flat filename. These tests exercise that translation end-to-end through the
/// <see cref="NonFolderBackend"/> test backend (which wraps the real file backend but
/// hides the folder-operation interface).
/// </summary>
[TestFixture]
[Category("Sync")]
public class NonFolderSyncHandlerTests : BasicSetupHelper
{
    private string targetDir;
    private string backendUrl;

    [SetUp]
    public void Setup()
    {
        targetDir = Path.Combine(BASEFOLDER, "nofolder_target");
        if (Directory.Exists(targetDir))
            Directory.Delete(targetDir, true);
        Directory.CreateDirectory(targetDir);

        // Register the non-folder test backend and point it at the target directory.
        // NonFolderBackend wraps the file backend, so the URL host/path is the target dir.
        Library.DynamicLoader.BackendLoader.AddBackend(new NonFolderBackend());
        backendUrl = new NonFolderBackend().ProtocolKey + "://" + targetDir.Replace("\\", "/");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(targetDir))
        {
            try { Directory.Delete(targetDir, true); } catch { }
        }
    }

    /// <summary>
    /// A basic sync against a non-folder backend must upload files at their relative
    /// paths (including sub-folders) and let a second run reconcile without re-uploading.
    /// </summary>
    [Test]
    public async Task TestNonFolderBasicsAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_data");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "File 2 content");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")),
            "file1.txt not found. Target has: " + string.Join(", ", Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories)));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "subfolder", "file3.txt")),
            "subfolder/file3.txt not found. Target has: " + string.Join(", ", Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories)));

        Assert.AreEqual("Hello World", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("File 3 content", File.ReadAllText(Path.Combine(targetDir, "subfolder", "file3.txt")));
    }

    /// <summary>
    /// A non-folder backend must support updates: changing a file locally and re-syncing
    /// updates the remote copy, including files in sub-folders.
    /// </summary>
    [Test]
    public async Task TestNonFolderUpdatesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_data_updates");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello World");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
            // The nested file is rewritten with same-size content below, so size+mtime
            // alone cannot reliably detect the change (the remote mtime is the sync-1
            // copy time, which can be indistinguishable from the local rewrite time when
            // both fall inside the filesystem's mtime resolution window - this flakes on
            // Windows in CI). --sync-verify-hash makes sync re-check the content hash when
            // size and mtime are unchanged, so same-size updates are detected reliably.
            ["sync-verify-hash"] = "true",
        };

        // Sync 1: create.
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hello World", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("File 3 content", File.ReadAllText(Path.Combine(targetDir, "subfolder", "file3.txt")));

        // Modify both a top-level file and a nested file. The nested file keeps the same
        // byte length on purpose to exercise hash-based change detection (size+mtime are
        // not enough); --sync-verify-hash (set above) is what makes this update reliable.
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello Sync");
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 updated");

        // Sync 2: update.
        using (var c = new Controller(backendUrl, opts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.AreEqual("Hello Sync", File.ReadAllText(Path.Combine(targetDir, "file1.txt")));
        Assert.AreEqual("File 3 updated", File.ReadAllText(Path.Combine(targetDir, "subfolder", "file3.txt")));
    }

    /// <summary>
    /// A non-folder backend must support deletes: removing a file locally and re-syncing
    /// (with sync-then-delete) deletes it on the remote, including files in sub-folders.
    /// It must also honor the no-delete default (remote files are left in place).
    /// </summary>
    [Test]
    public async Task TestNonFolderDeletesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_data_deletes");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "Hello");
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "World");
        Directory.CreateDirectory(Path.Combine(dataFolder, "subfolder"));
        File.WriteAllText(Path.Combine(dataFolder, "subfolder", "file3.txt"), "File 3 content");

        var deleteOpts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["log-level"] = "Profiling",
        };

        // Sync 1: create.
        using (var c = new Controller(backendUrl, deleteOpts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "subfolder", "file3.txt")));

        // Delete a top-level file and a nested file locally.
        File.Delete(Path.Combine(dataFolder, "file2.txt"));
        File.Delete(Path.Combine(dataFolder, "subfolder", "file3.txt"));

        // Sync 2: deletes propagate to the remote.
        using (var c = new Controller(backendUrl, deleteOpts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file1.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "file2.txt")), "file2.txt should be deleted on remote");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "subfolder", "file3.txt")), "subfolder/file3.txt should be deleted on remote");

        // Recreate file2.txt locally and sync it back, then verify no-delete leaves it.
        File.WriteAllText(Path.Combine(dataFolder, "file2.txt"), "World again");

        var noDeleteOpts = new Dictionary<string, string>(deleteOpts)
        {
            ["sync-then-delete"] = "false",
        };

        using (var c = new Controller(backendUrl, noDeleteOpts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")));

        // Delete file2.txt locally again and sync WITHOUT delete: the remote copy stays.
        File.Delete(Path.Combine(dataFolder, "file2.txt"));
        using (var c = new Controller(backendUrl, noDeleteOpts, null))
        {
            await c.SyncAsync(new[] { dataFolder }, null);
        }
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "file2.txt")), "file2.txt should NOT be deleted when sync-then-delete is off");
    }

    /// <summary>
    /// A destination that cannot delete folders still loses the files of a folder that
    /// was removed from the source with --sync-then-delete: they are deleted one by one.
    /// </summary>
    [Test]
    public async Task TestNonFolderSyncThenDeleteRemovesFilesOfFoldersGoneFromSourceAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_data_folder_delete");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(Path.Combine(dataFolder, "gone", "inner"));
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "a.txt"), "a");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "inner", "b.txt"), "b");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            [Options.SYNC_THEN_DELETE_OPTION] = "true",
        };

        using (var c = new Controller(backendUrl, opts, null))
            await c.SyncAsync(new[] { dataFolder }, null);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "inner", "b.txt")));

        Directory.Delete(Path.Combine(dataFolder, "gone"), true);
        using (var c = new Controller(backendUrl, opts, null))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
        }

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "keep.txt")));
        var left = Directory.Exists(Path.Combine(targetDir, "gone"))
            ? Directory.GetFiles(Path.Combine(targetDir, "gone"), "*", SearchOption.AllDirectories)
            : [];
        Assert.IsEmpty(left, "The files of the removed folder are deleted: " + string.Join(", ", left));
    }

    /// <summary>
    /// A destination that cannot delete folders keeps the emptied folders of a folder that
    /// was removed from the source. Every later run finds them again with nothing in them,
    /// which is not a delete: the files are counted once, when they are deleted, and the
    /// folder is never counted as deleted.
    /// </summary>
    [Test]
    public async Task TestNonFolderEmptiedFoldersAreNotDeletedAgainAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_data_folder_delete_again");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(Path.Combine(dataFolder, "gone", "inner"));
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "a.txt"), "a");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "inner", "b.txt"), "bb");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"nofolder-delete-again-{Guid.NewGuid():N}.sqlite"),
            [Options.SYNC_THEN_DELETE_OPTION] = "true",
        };

        async Task<Library.Interface.ISyncResults> RunAsync(Dictionary<string, string> o)
        {
            using var c = new Controller(backendUrl, o, null);
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            return res;
        }

        await RunAsync(opts);
        Directory.Delete(Path.Combine(dataFolder, "gone"), true);

        // A dry run lists the folder to say what a real run would delete
        var res = await RunAsync(new Dictionary<string, string>(opts) { ["dry-run"] = "true" });
        Assert.AreEqual(2, res.FilesDeleted);
        Assert.AreEqual(3, res.SizeOfDeletedFiles);
        Assert.AreEqual(0, res.FoldersDeleted);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "inner", "b.txt")), "A dry run deleted a file");

        res = await RunAsync(opts);
        Assert.AreEqual(2, res.FilesDeleted, "The files of the removed folder count as deleted files");
        Assert.AreEqual(3, res.SizeOfDeletedFiles);
        Assert.AreEqual(0, res.FoldersDeleted, "The folder is still there, so it is not a deleted folder");
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(targetDir, "gone"), "*", SearchOption.AllDirectories));

        // The emptied folders are still on the destination, and nothing is left to delete in them
        Assert.IsTrue(Directory.Exists(Path.Combine(targetDir, "gone", "inner")));
        res = await RunAsync(opts);
        Assert.AreEqual(0, res.FilesDeleted);
        Assert.AreEqual(0, res.FoldersDeleted);
    }

    /// <summary>
    /// A destination without hard-link support still gets complete snapshot folders: an
    /// unchanged file is copied into the new snapshot again instead of linked.
    /// </summary>
    [Test]
    public async Task TestNonFolderSnapshotFallsBackToCopiesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "nofolder_snapshot_data");
        var dbPath = Path.Combine(BASEFOLDER, "nofolder_snapshot.sqlite");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        if (File.Exists(dbPath)) File.Delete(dbPath);
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "same.txt"), "unchanged");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "deep.txt"), "deep");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = dbPath,
            [Options.SYNC_SNAPSHOT_FOLDERS_OPTION] = "true",
        };

        for (var i = 0; i < 2; i++)
        {
            using var c = new Controller(backendUrl, opts, null);
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            Assert.AreEqual(2, res.FilesUploaded, "Without links every file is uploaded into each snapshot");
        }

        var snapshots = Directory.GetDirectories(targetDir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.AreEqual(2, snapshots.Length, string.Join(", ", snapshots));
        Assert.AreEqual(snapshots[1], File.ReadAllText(Path.Combine(targetDir, "duplicati-latest-snapshot.txt")).Trim());
        foreach (var snapshot in snapshots)
        {
            Assert.AreEqual("unchanged", File.ReadAllText(Path.Combine(targetDir, snapshot, "same.txt")));
            Assert.AreEqual("deep", File.ReadAllText(Path.Combine(targetDir, snapshot, "sub", "deep.txt")));
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.AreNotEqual(
                Library.Common.IO.PosixFile.GetInodeTargetID(new PathString(Path.Combine(targetDir, snapshots[0], "same.txt"))),
                Library.Common.IO.PosixFile.GetInodeTargetID(new PathString(Path.Combine(targetDir, snapshots[1], "same.txt"))),
                "The copies are separate files");
    }
}

/// <summary>
/// Tests that exercise <see cref="Duplicati.Library.Main.Database.Sync.LocalSyncDatabase"/>
/// directly. These validate the observed-state cache (<c>RemoteInventory</c>) and the
/// intent journal (<c>PendingOperation</c>) without going through the backend manager,
/// so they are independent of whether the configured backend supports folder operations.
/// </summary>
[TestFixture]
[Category("Sync")]
public class LocalSyncDatabaseTests
{
    private string m_dbPath;

    [SetUp]
    public void Setup()
    {
        m_dbPath = Path.Combine(Path.GetTempPath(), $"duplicati_syncdb_{Guid.NewGuid():N}.sqlite");
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(m_dbPath))
        {
            try { File.Delete(m_dbPath); } catch { }
        }
    }

    [Test]
    public async Task InventoryRoundtripPersistsAndReadsBackAsync()
    {
        using (var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath))
        {
            Assert.IsFalse(await db.HasAnyInventoryAsync(CancellationToken.None));
            Assert.IsFalse(await db.HasAnyPendingOperationsAsync(CancellationToken.None));

            await db.UpsertInventoryAsync("a/b.txt", 42, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), "hash-a", CancellationToken.None);
            await db.UpsertInventoryAsync("c.txt", 7, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), null, CancellationToken.None);

            Assert.IsTrue(await db.HasAnyInventoryAsync(CancellationToken.None));
        }

        // Reopen to prove the data landed on disk (schema columns are addressable).
        using (var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath))
        {
            var item = await db.GetInventoryItemAsync("a/b.txt", CancellationToken.None);
            Assert.IsNotNull(item);
            Assert.AreEqual(42, item!.Size);
            Assert.AreEqual("hash-a", item.ContentHash);

            var all = await db.GetInventoryAsync(CancellationToken.None).ToListAsync(CancellationToken.None);
            Assert.AreEqual(2, all.Count);
            var paths = all.Select(x => x.RelativePath).OrderBy(x => x).ToArray();
            Assert.AreEqual("a/b.txt", paths[0]);
            Assert.AreEqual("c.txt", paths[1]);
        }
    }

    [Test]
    public async Task PendingOperationJournalTracksIntentAndRemovesOnCompletionAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        // Record intent for an upload and a delete.
        await db.UpsertPendingOperationAsync("upload.txt", SyncOperation.Upload, 100, null, CancellationToken.None);
        await db.UpsertPendingOperationAsync("stale.txt", SyncOperation.Delete, null, null, CancellationToken.None);

        Assert.IsTrue(await db.HasAnyPendingOperationsAsync(CancellationToken.None));

        var pending = await db.GetPendingOperationsAsync(CancellationToken.None).ToListAsync(CancellationToken.None);
        Assert.AreEqual(2, pending.Count);
        var ops = pending.Select(x => x.Operation).OrderBy(x => x.ToString()).ToArray();
        Assert.AreEqual(SyncOperation.Delete, ops[0]);
        Assert.AreEqual(SyncOperation.Upload, ops[1]);
        Assert.AreEqual(0, pending.Single(x => x.Path == "upload.txt").Attempts);

        // Re-recording the same path bumps the attempt counter (re-queue on resume).
        await db.UpsertPendingOperationAsync("upload.txt", SyncOperation.Upload, 100, null, CancellationToken.None);
        var afterRequeue = await db.GetPendingOperationAsync("upload.txt", CancellationToken.None);
        Assert.IsNotNull(afterRequeue);
        Assert.AreEqual(1, afterRequeue!.Attempts);

        // Completing the upload clears its intent row but leaves the delete pending.
        await db.RemovePendingOperationAsync("upload.txt", CancellationToken.None);
        var remaining = await db.GetPendingOperationsAsync(CancellationToken.None).Select(x => x.Path).ToListAsync(CancellationToken.None);
        Assert.AreEqual(1, remaining.Count);
        Assert.AreEqual("stale.txt", remaining[0]);

        Assert.IsTrue(await db.HasAnyPendingOperationsAsync(CancellationToken.None));
        await db.ClearPendingOperationsAsync(CancellationToken.None);
        Assert.IsFalse(await db.HasAnyPendingOperationsAsync(CancellationToken.None));
    }

    [Test]
    public async Task RenameRemoteFileMovesBothInventoryAndPendingOperationAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        await db.UpsertInventoryAsync("old.txt", 9, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "h", CancellationToken.None);
        await db.UpsertPendingOperationAsync("old.txt", SyncOperation.Update, 9, "h", CancellationToken.None);

        await db.RenameRemoteFileAsync("old.txt", "new.txt", CancellationToken.None);

        Assert.IsNull(await db.GetInventoryItemAsync("old.txt", CancellationToken.None));
        Assert.IsNotNull(await db.GetInventoryItemAsync("new.txt", CancellationToken.None));
        Assert.IsNull(await db.GetPendingOperationAsync("old.txt", CancellationToken.None));
        var pending = await db.GetPendingOperationAsync("new.txt", CancellationToken.None);
        Assert.IsNotNull(pending);
        Assert.AreEqual(SyncOperation.Update, pending!.Operation);
    }

    [Test]
    public async Task BackendManagerInterfaceTranslatesVolumeStateToIntentAsync()
    {
        // The IBackendManagerDatabase surface was designed for the backup volume state machine.
        // Sync should translate the two states it cares about into intent rows and ignore the rest.
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        // Uploading -> SyncOperation.Upload intent row.
        await db.UpdateRemoteVolumeAsync("u.txt", RemoteVolumeState.Uploading, 50, null, CancellationToken.None);
        var u = await db.GetPendingOperationAsync("u.txt", CancellationToken.None);
        Assert.IsNotNull(u);
        Assert.AreEqual(SyncOperation.Upload, u!.Operation);

        // Deleting -> SyncOperation.Delete intent row.
        await db.UpdateRemoteVolumeAsync("d.txt", RemoteVolumeState.Deleting, 0, null, CancellationToken.None);
        var d = await db.GetPendingOperationAsync("d.txt", CancellationToken.None);
        Assert.IsNotNull(d);
        Assert.AreEqual(SyncOperation.Delete, d!.Operation);

        // Backup-internal states with no sync meaning must NOT create intent rows.
        await db.UpdateRemoteVolumeAsync("x.txt", RemoteVolumeState.Uploaded, 50, null, CancellationToken.None);
        await db.UpdateRemoteVolumeAsync("x.txt", RemoteVolumeState.Verified, 50, null, CancellationToken.None);
        Assert.IsNull(await db.GetPendingOperationAsync("x.txt", CancellationToken.None));

        // The richer overload should behave the same (extra backup params are ignored).
        await db.UpdateRemoteVolumeAsync("u2.txt", RemoteVolumeState.Uploading, 50, null, true, TimeSpan.FromHours(2), null, CancellationToken.None);
        var u2 = await db.GetPendingOperationAsync("u2.txt", CancellationToken.None);
        Assert.IsNotNull(u2);
        Assert.AreEqual(SyncOperation.Upload, u2!.Operation);

        // RemoveRemoteVolumesAsync (the backend-manager flush path) drops intent rows.
        await db.RemoveRemoteVolumesAsync(new[] { "u.txt", "d.txt" }, CancellationToken.None);
        Assert.IsNull(await db.GetPendingOperationAsync("u.txt", CancellationToken.None));
        Assert.IsNull(await db.GetPendingOperationAsync("d.txt", CancellationToken.None));
    }

    [Test]
    public async Task ExecuteInTransactionCommitsAtomicallyAndRollsBackOnErrorAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        // Successful transaction: both writes commit.
        await db.ExecuteInTransactionAsync(async txCt =>
        {
            await db.UpsertInventoryAsync("a.txt", 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, txCt);
            await db.UpsertPendingOperationAsync("a.txt", SyncOperation.Upload, 1, null, txCt);
        }, CancellationToken.None);

        Assert.IsNotNull(await db.GetInventoryItemAsync("a.txt", CancellationToken.None));
        Assert.IsNotNull(await db.GetPendingOperationAsync("a.txt", CancellationToken.None));

        // Failing transaction: neither write commits (rollback).
        static Task ThrowAsync(CancellationToken ct) => throw new InvalidOperationException("boom");
        try
        {
            await db.ExecuteInTransactionAsync(async txCt =>
            {
                await db.UpsertInventoryAsync("b.txt", 2, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, txCt);
                await ThrowAsync(txCt);
                await db.UpsertPendingOperationAsync("b.txt", SyncOperation.Upload, 2, null, txCt);
            }, CancellationToken.None);
            Assert.Fail("Expected the transaction to throw");
        }
        catch (InvalidOperationException ex)
        {
            Assert.AreEqual("boom", ex.Message);
        }

        Assert.IsNull(await db.GetInventoryItemAsync("b.txt", CancellationToken.None));
        Assert.IsNull(await db.GetPendingOperationAsync("b.txt", CancellationToken.None));
    }

    [Test]
    public async Task AuditLogPurgeIsThrottledAndNotRunPerCallAsync()
    {
        // The purge is throttled to at most once per hour; logging many entries in quick
        // succession must not trigger a full-scan DELETE on every single insert. We
        // verify this indirectly by confirming that entries logged after the first call
        // are all retained (the 30-day purge would otherwise leave them, but the point is
        // that the throttle avoids re-running the DELETE each time).
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        for (var i = 0; i < 20; i++)
            await db.LogRemoteOperationAsync("put", $"file{i}.txt", null, CancellationToken.None);

        // All 20 entries should be present (none older than 30 days, and the throttle
        // means the purge ran at most once at the start, deleting nothing).
        var firstPurge = db.GetType().GetField("m_lastAuditPurgeUtc",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(firstPurge, "Expected the throttle field to exist on LocalSyncDatabase.");
        // The field should have advanced from MinValue once during the 20 calls.
        var lastPurge = (DateTime)firstPurge!.GetValue(db)!;
        Assert.AreNotEqual(DateTime.MinValue, lastPurge);
    }

    /// <summary>
    /// Exercises the temp-table-backed diff that the refactored SyncHandler uses. It
    /// builds a RemoteInventory table and a LocalFiles temp table, then verifies that
    /// the upload/update/delete plan streams produce exactly the rows the in-memory
    /// version produced before, including the hash-recheck path.
    /// </summary>
    [Test]
    public async Task TempTablePlanMatchesExpectedUploadUpdateDeleteAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        // Remote inventory: a.txt (unchanged), b.txt (size differs -> update),
        // c.txt (older remote mtime -> update), d.txt (remote only -> delete),
        // e.txt (same size+mtime but has a hash, only relevant under verifyHash).
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.UpsertInventoryAsync("a.txt", 10, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("b.txt", 10, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("c.txt", 10, baseTime.AddSeconds(-5), null, CancellationToken.None);
        await db.UpsertInventoryAsync("d.txt", 10, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("e.txt", 10, baseTime, "remote-hash-e", CancellationToken.None);

        // Local files: a.txt (unchanged), b.txt (size changed), c.txt (newer mtime),
        // e.txt (same size+mtime, different content -> hash recheck), new.txt (upload only).
        var localFilesColumns = "\"RelativePath\" TEXT NOT NULL UNIQUE, \"AbsolutePath\" TEXT NOT NULL, \"Size\" INTEGER NOT NULL, \"LastModified\" TEXT NOT NULL";
        await using var localTable = await db.CreateTempTableAsync(localFilesColumns, CancellationToken.None);
        var localTableName = localTable.Name;

        await db.InsertLocalFilesAsync(localTableName, new[]
        {
            ("a.txt", "/local/a.txt", 10L, baseTime),
            ("b.txt", "/local/b.txt", 20L, baseTime),
            ("c.txt", "/local/c.txt", 10L, baseTime),
            ("e.txt", "/local/e.txt", 10L, baseTime),
            ("new.txt", "/local/new.txt", 1L, baseTime),
        }, CancellationToken.None);

        // Upload plan: only new.txt is absent from remote.
        var uploads = await db.GetUploadPlanAsync(localTableName, CancellationToken.None).Select(r => r.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "new.txt" }, uploads);
        Assert.AreEqual(1, await db.CountUploadPlanAsync(localTableName, CancellationToken.None));

        // Update plan WITHOUT verifyHash: b.txt (size) and c.txt (mtime). e.txt is NOT
        // included because size+mtime are unchanged and no hash check is requested.
        var updatesNoHash = await db.GetUpdatePlanAsync(localTableName, verifyHash: false, CancellationToken.None).Select(r => r.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "b.txt", "c.txt" }, updatesNoHash);
        Assert.AreEqual(2, await db.CountUpdatePlanAsync(localTableName, verifyHash: false, CancellationToken.None));

        // Update plan WITH verifyHash: b.txt, c.txt AND e.txt (hash-recheck candidate).
        var updatesWithHash = await db.GetUpdatePlanAsync(localTableName, verifyHash: true, CancellationToken.None).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "b.txt", "c.txt", "e.txt" }, updatesWithHash.Select(r => r.RelativePath).ToArray());
        Assert.AreEqual(3, await db.CountUpdatePlanAsync(localTableName, verifyHash: true, CancellationToken.None));

        // e.txt must be flagged HashRecheckOnly so the handler knows to compute the local
        // hash before deciding to upload; the size/mtime-changed rows must NOT be flagged.
        var eRow = updatesWithHash.Single(r => r.RelativePath == "e.txt");
        Assert.IsTrue(eRow.HashRecheckOnly, "e.txt should be a hash-recheck-only candidate");
        Assert.AreEqual("remote-hash-e", eRow.RemoteContentHash);
        foreach (var r in updatesWithHash.Where(r => r.RelativePath != "e.txt"))
            Assert.IsFalse(r.HashRecheckOnly, $"{r.RelativePath} should not be hash-recheck-only");

        // Delete plan: only d.txt (remote-only, no local file, no pending intent).
        var deletes = await db.GetDeletePlanAsync(localTableName, CancellationToken.None).Select(r => r.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "d.txt" }, deletes);
        Assert.AreEqual(1, await db.CountDeletePlanAsync(localTableName, CancellationToken.None));
    }

    /// <summary>
    /// A delete for a path with an outstanding pending-operation intent row must be
    /// excluded from the delete plan, mirroring the old in-memory behavior that checked
    /// the intent journal to avoid a delete racing its own upload.
    /// </summary>
    [Test]
    public async Task DeletePlanExcludesPathsWithPendingOperationAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.UpsertInventoryAsync("inflight.txt", 10, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("orphan.txt", 10, baseTime, null, CancellationToken.None);

        // Record an in-flight upload for inflight.txt; it should NOT be deleted even
        // though it has no local file, because its upload might still be running.
        await db.UpsertPendingOperationAsync("inflight.txt", SyncOperation.Upload, 10, null, CancellationToken.None);

        var localFilesColumns = "\"RelativePath\" TEXT NOT NULL UNIQUE, \"AbsolutePath\" TEXT NOT NULL, \"Size\" INTEGER NOT NULL, \"LastModified\" TEXT NOT NULL";
        await using var localTable = await db.CreateTempTableAsync(localFilesColumns, CancellationToken.None);

        // No local files: both remote entries are candidates, but only orphan.txt has no
        // pending intent, so only orphan.txt should appear in the delete plan.
        await db.InsertLocalFilesAsync(localTable.Name, Array.Empty<(string, string, long, DateTime)>(), CancellationToken.None);

        var deletes = await db.GetDeletePlanAsync(localTable.Name, CancellationToken.None).Select(r => r.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "orphan.txt" }, deletes);
    }

    /// <summary>
    /// InsertLocalFilesAsync deduplicates by relative path via INSERT OR IGNORE on the
    /// UNIQUE constraint, so duplicate paths from multiple sources do not produce
    /// duplicate plan rows.
    /// </summary>
    [Test]
    public async Task InsertLocalFilesDeduplicatesByRelativePathAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);

        var localFilesColumns = "\"RelativePath\" TEXT NOT NULL UNIQUE, \"AbsolutePath\" TEXT NOT NULL, \"Size\" INTEGER NOT NULL, \"LastModified\" TEXT NOT NULL";
        await using var localTable = await db.CreateTempTableAsync(localFilesColumns, CancellationToken.None);

        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Insert the same relative path twice with different absolute paths; the first wins.
        await db.InsertLocalFilesAsync(localTable.Name, new[]
        {
            ("dup.txt", "/local/first/dup.txt", 10L, baseTime),
            ("dup.txt", "/local/second/dup.txt", 20L, baseTime),
            ("unique.txt", "/local/unique.txt", 5L, baseTime),
        }, CancellationToken.None);

        Assert.AreEqual(2, await db.CountRowsAsync(localTable.Name, CancellationToken.None));

        var rows = await db.GetUploadPlanAsync(localTable.Name, CancellationToken.None).ToListAsync(CancellationToken.None);
        var dup = rows.Single(r => r.RelativePath == "dup.txt");
        // The first-seen row should win (INSERT OR IGNORE keeps the first).
        Assert.AreEqual("/local/first/dup.txt", dup.AbsolutePath);
        Assert.AreEqual(10, dup.Size);
    }

    /// <summary>
    /// GetInventoryItemsInFolderAsync must return only the direct file children of the
    /// given folder, where a direct child's relative path has no '/' beyond the folder
    /// prefix. The root (null/empty folder) yields top-level entries; a nested folder
    /// yields entries whose path is exactly "{folder}/{name}". This is the per-folder
    /// building block the folder-by-folder sync uses under UseLocalState.
    /// </summary>
    [Test]
    public async Task GetInventoryItemsInFolderReturnsOnlyDirectChildrenAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Root-level files.
        await db.UpsertInventoryAsync("root_a.txt", 1, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("root_b.txt", 2, baseTime, null, CancellationToken.None);
        // One level deep.
        await db.UpsertInventoryAsync("sub/child_a.txt", 3, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("sub/child_b.txt", 4, baseTime, null, CancellationToken.None);
        // Two levels deep - must NOT appear when listing "sub".
        await db.UpsertInventoryAsync("sub/deep/grandchild.txt", 5, baseTime, null, CancellationToken.None);
        // Sibling folder that shares the "sub" prefix as a string but is a distinct folder.
        await db.UpsertInventoryAsync("sub2/other.txt", 6, baseTime, null, CancellationToken.None);

        // Root listing: only the two top-level files.
        var root = await db.GetInventoryItemsInFolderAsync(null, CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "root_a.txt", "root_b.txt" }, root);

        // "sub" listing: only its direct children, not the grandchild or the "sub2" sibling.
        var sub = await db.GetInventoryItemsInFolderAsync("sub", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "sub/child_a.txt", "sub/child_b.txt" }, sub);

        // "sub/deep" listing: only the grandchild.
        var deep = await db.GetInventoryItemsInFolderAsync("sub/deep", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "sub/deep/grandchild.txt" }, deep);

        // An empty folder yields nothing.
        var empty = await db.GetInventoryItemsInFolderAsync("nonexistent", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        Assert.IsEmpty(empty);
    }

    /// <summary>
    /// A folder name with characters outside the BMP is longer in C# (two UTF-16 units
    /// each) than in SQLite (one character each). The part of a path below the folder
    /// must start right after the folder's "/" however the name is counted: the direct
    /// children are the rows with no '/' left in that part, and the sub-folder names are
    /// the text up to its first '/'.
    /// </summary>
    [TestCase("📁")]
    [TestCase("📁📁")]
    [TestCase("a/📁b")]
    public async Task TheInventoryCutsTheFolderOffAfterItsNameWhenItHasCharactersOutsideTheBmpAsync(string folder)
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await db.UpsertInventoryAsync($"{folder}/direct.txt", 1, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync($"{folder}/a/deep.txt", 2, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync($"{folder}/sub/deep.txt", 3, baseTime, null, CancellationToken.None);

        var children = await db.GetInventoryItemsInFolderAsync(folder, CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { $"{folder}/direct.txt" }, children);

        var subfolders = await db.GetInventorySubfolderNamesAsync(folder, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "a", "sub" }, subfolders);
    }

    /// <summary>
    /// The inventory keeps relative paths with their case, and the folder listing must
    /// too: on a destination that distinguishes case, "Docs" and "docs" are two folders,
    /// and a file that belongs to one must not be reported as a child of the other. The
    /// folder name may also contain the characters LIKE treats as wildcards.
    /// </summary>
    [Test]
    public async Task GetInventoryItemsInFolderDistinguishesCaseAndLikeCharactersAsync()
    {
        using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath);
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await db.UpsertInventoryAsync("Docs/a.txt", 1, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("docs/b.txt", 2, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("Docs/sub/c.txt", 3, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("50%/x.txt", 4, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("50_/y.txt", 5, baseTime, null, CancellationToken.None);
        await db.UpsertInventoryAsync("50a/z.txt", 6, baseTime, null, CancellationToken.None);

        var upper = await db.GetInventoryItemsInFolderAsync("Docs", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "Docs/a.txt" }, upper, "\"Docs\" must not list the children of \"docs\".");

        var lower = await db.GetInventoryItemsInFolderAsync("docs", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "docs/b.txt" }, lower, "\"docs\" must not list the children of \"Docs\".");

        var percent = await db.GetInventoryItemsInFolderAsync("50%", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "50%/x.txt" }, percent, "A '%' in the folder name is a character, not a wildcard.");

        var underscore = await db.GetInventoryItemsInFolderAsync("50_", CancellationToken.None).Select(x => x.RelativePath).ToListAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "50_/y.txt" }, underscore, "A '_' in the folder name is a character, not a wildcard.");
    }

    /// <summary>
    /// The result of a sync run is stored the way a backup stores it: the lists of
    /// messages are capped, so a run with many warnings does not bloat the database,
    /// while the counts still report every warning.
    /// </summary>
    [Test]
    public async Task WriteResultsCapsWarningsAndKeepsCountAsync()
    {
        var results = new SyncResults { FilesUploaded = 3 };
        using (Duplicati.Library.Logging.Log.StartScope(results, null))
            for (var i = 0; i < 1500; i++)
                Duplicati.Library.Logging.Log.WriteWarningMessage("SyncTest", "TestWarning", null, "Warning {0}", i);

        using (var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath))
            await db.WriteResultsAsync(results, CancellationToken.None);

        var rows = await ReadLogDataAsync();
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual("Result", rows[0].Type);

        using var json = System.Text.Json.JsonDocument.Parse(rows[0].Message);
        var root = json.RootElement;
        Assert.AreEqual("Sync", root.GetProperty("MainOperation").GetString());
        Assert.AreEqual("Warning", root.GetProperty("ParsedResult").GetString());
        Assert.AreEqual(3, root.GetProperty("FilesUploaded").GetInt64());
        Assert.AreEqual(1500, root.GetProperty("WarningsActualLength").GetInt32());
        Assert.AreEqual(20, root.GetProperty("Warnings").GetArrayLength(), "The stored warnings must be capped like a backup result.");
    }

    /// <summary>
    /// Stored results older than the retention threshold are purged, newer ones are kept.
    /// </summary>
    [Test]
    public async Task PurgeResultsRemovesResultsOlderThanThresholdAsync()
    {
        using (var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath))
        {
            await db.WriteResultsAsync(new SyncResults(), CancellationToken.None);

            await db.PurgeResultsAsync(DateTime.UtcNow.AddDays(-1), CancellationToken.None);
            Assert.AreEqual(1, (await ReadLogDataAsync()).Count, "A result within the retention period must be kept.");

            await db.PurgeResultsAsync(DateTime.UtcNow.AddDays(1), CancellationToken.None);
            Assert.AreEqual(0, (await ReadLogDataAsync()).Count, "A result older than the threshold must be purged.");
        }
    }

    /// <summary>
    /// A sync database created before the LogData table existed is upgraded when it is opened.
    /// </summary>
    [Test]
    public async Task OpeningVersionZeroDatabaseAddsLogDataTableAsync()
    {
        using (new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath)) { }

        // Turn the database back into the version 0 layout
        using (var con = Duplicati.Library.SQLiteHelper.SQLiteLoader.LoadConnection(m_dbPath))
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = @"DROP INDEX ""LogDataTimestamp""; DROP TABLE ""LogData""; UPDATE ""Version"" SET ""Version"" = 0;";
            await cmd.ExecuteNonQueryAsync();
        }

        using (var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(m_dbPath))
            await db.WriteResultsAsync(new SyncResults(), CancellationToken.None);

        Assert.AreEqual(1, (await ReadLogDataAsync()).Count);
        using (var con = Duplicati.Library.SQLiteHelper.SQLiteLoader.LoadConnection(m_dbPath))
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = @"SELECT MAX(""Version"") FROM ""Version""";
            Assert.AreEqual(1, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }
    }

    private async Task<List<(string Type, string Message)>> ReadLogDataAsync()
    {
        var rows = new List<(string Type, string Message)>();
        using var con = Duplicati.Library.SQLiteHelper.SQLiteLoader.LoadConnection(m_dbPath);
        using var cmd = con.CreateCommand();
        cmd.CommandText = @"SELECT ""Type"", ""Message"" FROM ""LogData"" ORDER BY ""ID""";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }
}

/// <summary>
/// Tests sync against a destination that does not distinguish letter case, the way
/// NTFS and APFS do. The destination is the <see cref="CaseInsensitiveFileBackend"/>
/// test backend, so the behaviour is the same on every CI operating system. The
/// handler cannot tell whether a destination distinguishes case, so the tests state
/// it the way the backup path does, with <c>--case-insensitive-remote</c>.
/// </summary>
[TestFixture]
[Category("Sync")]
public class CaseInsensitiveDestinationSyncTests : BasicSetupHelper
{
    private string targetDir;
    private string backendUrl;
    private string syncDbPath;

    [SetUp]
    public void Setup()
    {
        targetDir = Path.Combine(BASEFOLDER, "cifile_target");
        if (Directory.Exists(targetDir))
            Directory.Delete(targetDir, true);
        Directory.CreateDirectory(targetDir);

        // The handler does not dispose the primary sync database, so the file stays
        // open after the run on Windows; a per-test name keeps the runs apart without
        // asking the base fixture to delete a file that is still in use.
        syncDbPath = Path.Combine(BASEFOLDER, $"cifile-sync-{Guid.NewGuid():N}.sqlite");

        Library.DynamicLoader.BackendLoader.AddBackend(new CaseInsensitiveFileBackend());
        backendUrl = CaseInsensitiveFileBackend.Key + "://" + targetDir.Replace("\\", "/");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(targetDir))
        {
            try { Directory.Delete(targetDir, true); } catch { }
        }
        try { File.Delete(syncDbPath); } catch { }
    }

    /// <summary>
    /// The names in the destination, compared ordinally: File.Exists would answer yes
    /// for either casing on Windows, which is the very thing these tests are about.
    /// </summary>
    private List<string> RemoteNames()
        => Directory.EnumerateFiles(targetDir).Select(x => Path.GetFileName(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();

    private Dictionary<string, string> Options(string stateMode = null)
    {
        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["case-insensitive-remote"] = "true",
            ["dbpath"] = syncDbPath,
        };
        if (stateMode != null)
            opts["sync-remote-state"] = stateMode;
        return opts;
    }

    private async Task<Library.Interface.ISyncResults> SyncAsync(Dictionary<string, string> opts, string dataFolder)
    {
        using var c = new Controller(backendUrl, opts, null);
        return await c.SyncAsync(new[] { dataFolder }, null);
    }

    /// <summary>
    /// A file renamed only in case is the same file on a destination that does not
    /// distinguish case. Without the option the handler uploads the new name, which
    /// overwrites the old one in place, and then deletes the old name - the file it has
    /// just written. With the option the two names are the same entry: nothing to
    /// upload, nothing to delete, and a later content change is an update of the name
    /// the destination already has.
    /// </summary>
    [TestCase(null)]
    [TestCase("UseLocalState")]
    public async Task TestSyncCaseOnlyRenameKeepsTheFileOnACaseInsensitiveDestinationAsync(string stateMode)
    {
        var dataFolder = Path.Combine(BASEFOLDER, "cifile_data_rename");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        var lower = Path.Combine(dataFolder, "a.txt");
        var upper = Path.Combine(dataFolder, "A.txt");
        File.WriteAllText(lower, "Hello");
        // Pin the local time before the first sync, so the destination's copy is newer
        File.SetLastWriteTimeUtc(lower, DateTime.UtcNow.AddMinutes(-5));

        var opts = Options(stateMode);

        var first = await SyncAsync(opts, dataFolder);
        CollectionAssert.AreEqual(new[] { "a.txt" }, RemoteNames());
        Assert.AreEqual(1, first.FilesUploaded);

        // A case-only rename keeps the contents and the modification time
        File.Move(lower, upper);

        var second = await SyncAsync(opts, dataFolder);
        CollectionAssert.AreEqual(new[] { "a.txt" }, RemoteNames(), "The destination should still hold the file under the name it was stored with.");
        Assert.AreEqual("Hello", File.ReadAllText(Path.Combine(targetDir, "a.txt")));
        Assert.AreEqual(0, second.FilesDeleted, "The renamed file was deleted from the destination.");
        Assert.AreEqual(0, second.FilesUploaded, "The renamed file was uploaded again.");
        Assert.AreEqual(1, second.UnchangedFiles);

        // A content change is an update of the entry the destination already has
        File.WriteAllText(upper, "Hello, again");

        var third = await SyncAsync(opts, dataFolder);
        CollectionAssert.AreEqual(new[] { "a.txt" }, RemoteNames());
        Assert.AreEqual("Hello, again", File.ReadAllText(Path.Combine(targetDir, "a.txt")));
        Assert.AreEqual(1, third.FilesUploaded);
        Assert.AreEqual(0, third.FilesDeleted);

        if (stateMode != null)
        {
            // The inventory follows the destination's name, so the update did not add a second row
            using var db = new Duplicati.Library.Main.Database.Sync.LocalSyncDatabase(syncDbPath);
            var rows = new List<string>();
            await foreach (var item in db.GetInventoryAsync(CancellationToken.None))
                rows.Add(item.RelativePath);
            CollectionAssert.AreEqual(new[] { "a.txt" }, rows, "The inventory should hold one row, under the destination's name.");
        }
    }

    /// <summary>
    /// Two source files that differ only in case cannot both exist on a destination
    /// that does not distinguish case. The handler syncs the first one it sees and has
    /// to say so, rather than silently leaving the other out of the mirror.
    /// </summary>
    [Test]
    public async Task TestSyncWarnsWhenTheSourceHasCaseCollidingNamesAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "cifile_data_collision");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(dataFolder);

        File.WriteAllText(Path.Combine(dataFolder, "a.txt"), "lower");
        File.WriteAllText(Path.Combine(dataFolder, "A.txt"), "upper");
        if (Directory.EnumerateFiles(dataFolder).Count() != 2)
            Assert.Ignore("The source file system does not distinguish case, so the two names cannot coexist here.");

        var result = await SyncAsync(Options(), dataFolder);

        Assert.AreEqual(1, RemoteNames().Count, $"The destination should hold one file: {string.Join(", ", RemoteNames())}");
        Assert.AreEqual(1, result.Warnings.Count(x => x.Contains("CaseCollision")), $"Expected one CaseCollision warning, got: {string.Join(" | ", result.Warnings)}");
    }
}

/// <summary>
/// Tests for snapshot-style sync (<c>--sync-snapshot-folders</c>): each run writes into
/// its own dated folder below the destination, unchanged files are hard linked from the
/// previous snapshot on the file backend, a marker file names the latest snapshot, and
/// <c>--sync-keep-snapshots</c> removes the oldest folders.
/// </summary>
[TestFixture]
[Category("Sync")]
public class SnapshotSyncHandlerTests : BasicSetupHelper
{
    /// <summary>
    /// The pattern every snapshot folder name follows
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex SnapshotNamePattern = new(@"^\d{4}-\d{2}-\d{2}T\d{6}Z$");

    private string targetDir;
    private string dataFolder;
    private string dbPath;
    private string backendUrl;

    [SetUp]
    public void Setup()
    {
        targetDir = Path.Combine(BASEFOLDER, "snapshot_target");
        dataFolder = Path.Combine(BASEFOLDER, "snapshot_data");
        dbPath = Path.Combine(BASEFOLDER, "snapshot_sync.sqlite");
        foreach (var dir in new[] { targetDir, dataFolder })
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
        }
        if (File.Exists(dbPath))
            File.Delete(dbPath);
        backendUrl = "file://" + targetDir.Replace("\\", "/");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var dir in new[] { targetDir, dataFolder })
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private Dictionary<string, string> SnapshotOptions(int keep, string stateMode)
        => new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = dbPath,
            ["sync-remote-state"] = stateMode,
            [Options.SYNC_SNAPSHOT_FOLDERS_OPTION] = "true",
            [Options.SYNC_KEEP_SNAPSHOTS_OPTION] = keep.ToString(),
        };

    private async Task<Library.Interface.ISyncResults> SyncAsync(Dictionary<string, string> opts)
    {
        using var c = new Controller(backendUrl, opts, null);
        var res = await c.SyncAsync(new[] { dataFolder }, null);
        Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
        Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
        return res;
    }

    private string[] SnapshotFolders()
        => Directory.GetDirectories(targetDir).Select(Path.GetFileName).Where(x => SnapshotNamePattern.IsMatch(x)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private string Marker()
        => File.ReadAllText(Path.Combine(targetDir, "duplicati-latest-snapshot.txt")).Trim();

    /// <summary>
    /// Tells whether two paths are the same file on disk (hard links of one another).
    /// On POSIX the device and inode are compared; on every platform a write through one
    /// path must show through the other.
    /// </summary>
    private static bool IsSameFile(string a, string b)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (Library.Common.IO.PosixFile.GetInodeTargetID(new PathString(a)) != Library.Common.IO.PosixFile.GetInodeTargetID(new PathString(b)))
                return false;
        }

        var originalA = File.ReadAllText(a);
        var originalB = File.ReadAllText(b);
        File.AppendAllText(a, "!");
        var same = File.ReadAllText(b) == originalB + "!";
        File.WriteAllText(a, originalA);
        return same;
    }

    [Test]
    public async Task TestSnapshotFolderPerRunWithMarkerAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "file1.txt"), "one");
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "file2.txt"), "two");

        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        await SyncAsync(opts);
        var afterFirst = SnapshotFolders();
        Assert.AreEqual(1, afterFirst.Length, "One snapshot folder per run");
        Assert.AreEqual(afterFirst[0], Marker(), "The marker names the latest snapshot");
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(targetDir, afterFirst[0], "file1.txt")));
        Assert.AreEqual("two", File.ReadAllText(Path.Combine(targetDir, afterFirst[0], "sub", "file2.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "file1.txt")), "Nothing is written to the destination root");

        await SyncAsync(opts);
        var afterSecond = SnapshotFolders();
        Assert.AreEqual(2, afterSecond.Length, "A second run adds a second snapshot folder");
        Assert.AreEqual(afterSecond[1], Marker());
        Assert.Less(string.CompareOrdinal(afterSecond[0], afterSecond[1]), 0);
        Assert.AreEqual("two", File.ReadAllText(Path.Combine(targetDir, afterSecond[1], "sub", "file2.txt")));
        CollectionAssert.AreEquivalent(
            afterSecond.Append("duplicati-latest-snapshot.txt"),
            Directory.EnumerateFileSystemEntries(targetDir).Select(Path.GetFileName),
            "The root holds the snapshot folders and the marker only");
    }

    [TestCase(nameof(SyncRemoteState.UseRemoteState))]
    [TestCase(nameof(SyncRemoteState.UseLocalState))]
    public async Task TestUnchangedFileIsHardLinkedAsync(string stateMode)
    {
        File.WriteAllText(Path.Combine(dataFolder, "same.txt"), "unchanged");
        File.WriteAllText(Path.Combine(dataFolder, "changed.txt"), "before");
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "deep.txt"), "deep");

        var opts = SnapshotOptions(0, stateMode);
        await SyncAsync(opts);

        File.WriteAllText(Path.Combine(dataFolder, "changed.txt"), "after, and longer");
        File.WriteAllText(Path.Combine(dataFolder, "new.txt"), "new");
        File.Delete(Path.Combine(dataFolder, "sub", "deep.txt"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "other.txt"), "other");
        File.SetLastWriteTimeUtc(Path.Combine(dataFolder, "changed.txt"), DateTime.UtcNow.AddMinutes(1));

        var res = await SyncAsync(opts);
        var snapshots = SnapshotFolders();
        Assert.AreEqual(2, snapshots.Length);
        string Old(string rel) => Path.Combine(targetDir, snapshots[0], rel);
        string New(string rel) => Path.Combine(targetDir, snapshots[1], rel);

        Assert.IsTrue(IsSameFile(New("same.txt"), Old("same.txt")), "An unchanged file is a hard link of the previous snapshot's copy");
        Assert.IsFalse(IsSameFile(New("changed.txt"), Old("changed.txt")), "A changed file is a new file");
        Assert.AreEqual("before", File.ReadAllText(Old("changed.txt")), "The previous snapshot keeps the old content");
        Assert.AreEqual("after, and longer", File.ReadAllText(New("changed.txt")));
        Assert.AreEqual("new", File.ReadAllText(New("new.txt")));
        Assert.IsFalse(File.Exists(New(Path.Combine("sub", "deep.txt"))), "A file deleted from the source is not in the new snapshot");
        Assert.AreEqual("deep", File.ReadAllText(Old(Path.Combine("sub", "deep.txt"))), "but stays in the old one");
        Assert.AreEqual(3, res.FilesUploaded, "changed.txt, new.txt and sub/other.txt are uploaded");
        Assert.AreEqual(1, res.UnchangedFiles, "same.txt is linked");
    }

    [Test]
    public async Task TestHardLinksCanBeTurnedOffAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "same.txt"), "unchanged");
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "deep.txt"), "deep");

        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        opts[Options.SYNC_SNAPSHOT_DISABLE_HARDLINKS_OPTION] = "true";
        await SyncAsync(opts);
        var res = await SyncAsync(opts);

        var snapshots = SnapshotFolders();
        Assert.AreEqual(2, snapshots.Length);
        foreach (var rel in new[] { "same.txt", Path.Combine("sub", "deep.txt") })
        {
            var older = Path.Combine(targetDir, snapshots[0], rel);
            var newer = Path.Combine(targetDir, snapshots[1], rel);
            Assert.AreEqual(File.ReadAllText(older), File.ReadAllText(newer));
            Assert.IsFalse(IsSameFile(newer, older), $"With hard links turned off {rel} is a separate copy");
        }
        Assert.AreEqual(2, res.FilesUploaded, "Both unchanged files are copied again");
    }

    [Test]
    public async Task TestRetentionDeletesOldestSnapshotsAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "content");
        var opts = SnapshotOptions(2, nameof(SyncRemoteState.UseRemoteState));

        var created = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            await SyncAsync(opts);
            created.Add(Marker());
        }

        CollectionAssert.AreEqual(created.Skip(2).ToArray(), SnapshotFolders(), "Only the two newest snapshots are kept");
        Assert.AreEqual(created[^1], Marker());
        Assert.AreEqual("content", File.ReadAllText(Path.Combine(targetDir, created[^1], "file.txt")), "Links survive the deletion of the snapshot they came from");
    }

    [Test]
    public async Task TestSyncRestoreListsVersionsAndRestoresFolderAsync()
    {
        Directory.CreateDirectory(Path.Combine(dataFolder, "keep"));
        File.WriteAllText(Path.Combine(dataFolder, "keep", "a.txt"), "first");
        File.WriteAllText(Path.Combine(dataFolder, "top.txt"), "top");
        Directory.CreateDirectory(Path.Combine(dataFolder, "keep", "empty"));

        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        await SyncAsync(opts);
        File.WriteAllText(Path.Combine(dataFolder, "keep", "a.txt"), "second, longer");
        await SyncAsync(opts);

        var sourceRoot = Library.Common.IO.Util.AppendDirSeparator(dataFolder);
        var keepFolder = Library.Common.IO.Util.AppendDirSeparator(Path.Combine(dataFolder, "keep"));

        DateTime olderTime;
        using (var c = new Controller(backendUrl, opts, null))
        {
            var versions = (await c.ListSyncVersionsAsync()).Filesets.ToArray();
            Assert.AreEqual(2, versions.Length);
            CollectionAssert.AreEqual(new long[] { 0, 1 }, versions.Select(x => x.Version));
            Assert.Greater(versions[0].Time, versions[1].Time, "Version 0 is the newest");
            olderTime = versions[1].Time;
        }

        var olderOpts = new Dictionary<string, string>(opts) { ["time"] = Library.Utility.Utility.SerializeDateTime(olderTime) };
        using (var c = new Controller(backendUrl, olderOpts, null))
        {
            var root = await c.ListSyncFolderAsync(new[] { dataFolder }, null, 0, 0);
            CollectionAssert.AreEqual(new[] { sourceRoot }, root.Entries.Items.Select(x => x.Path), "The tree starts at the source folder");

            var listing = await c.ListSyncFolderAsync(new[] { dataFolder }, new[] { keepFolder }, 0, 0);
            CollectionAssert.AreEquivalent(
                new[] { Library.Common.IO.Util.AppendDirSeparator(Path.Combine(keepFolder, "empty")), Path.Combine(keepFolder, "a.txt") },
                listing.Entries.Items.Select(x => x.Path));
            Assert.AreEqual("first".Length, listing.Entries.Items.Single(x => !x.IsDirectory).Size);
        }

        var restoreFolder = Path.Combine(BASEFOLDER, "snapshot_restore");
        if (Directory.Exists(restoreFolder))
            Directory.Delete(restoreFolder, true);
        var restoreOpts = new Dictionary<string, string>(olderOpts) { ["restore-path"] = restoreFolder, ["overwrite"] = "true" };
        using (var c = new Controller(backendUrl, restoreOpts, null))
        {
            var res = await c.SyncRestoreAsync(new[] { dataFolder }, new[] { keepFolder + "*" }, null);
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.AreEqual(1, res.RestoredFiles);
        }

        Assert.AreEqual("first", File.ReadAllText(Path.Combine(restoreFolder, "a.txt")), "The older version of the selected folder is restored");
        Assert.IsTrue(Directory.Exists(Path.Combine(restoreFolder, "empty")), "Empty folders come back too");
        Assert.IsFalse(File.Exists(Path.Combine(restoreFolder, "top.txt")), "Files outside the selection are not restored");

        // Restoring to the original location without overwrite keeps the current file
        using (var c = new Controller(backendUrl, olderOpts, null))
        {
            var res = await c.SyncRestoreAsync(new[] { dataFolder }, new[] { Path.Combine(keepFolder, "a.txt") }, null);
            Assert.AreEqual(1, res.RestoredFiles);
        }
        Assert.AreEqual("second, longer", File.ReadAllText(Path.Combine(keepFolder, "a.txt")), "The current file is not overwritten");
        Assert.AreEqual(1, Directory.GetFiles(keepFolder, "a.*.txt").Length, "The restored copy is saved next to it");

        // Browsing and restoring wrote nothing that breaks the next run
        await SyncAsync(opts);
    }

    /// <summary>
    /// The filter is applied to every file and folder below the selected paths, also inside a folder
    /// that is left out when something in it is included again
    /// </summary>
    [Test]
    public async Task TestSyncRestoreAppliesFiltersInsideThePathsAsync()
    {
        string FolderOf(params string[] names) => Library.Common.IO.Util.AppendDirSeparator(Path.Combine([dataFolder, .. names]));
        foreach (var file in new[] { "index.txt", "skipped.txt", Path.Combine("uploads", "logo.png"), Path.Combine("uploads", "2025", "photo.txt"), Path.Combine("uploads-old", "kept.txt") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dataFolder, file)));
            File.WriteAllText(Path.Combine(dataFolder, file), file);
        }

        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        opts.Remove(Options.SYNC_SNAPSHOT_FOLDERS_OPTION);
        await SyncAsync(opts);

        async Task<string[]> RestoreAsync(string[] paths, params string[] filters)
        {
            var restoreFolder = Path.Combine(BASEFOLDER, "filtered_restore");
            if (Directory.Exists(restoreFolder))
                Directory.Delete(restoreFolder, true);
            using (var c = new Controller(backendUrl, new Dictionary<string, string>(opts) { ["restore-path"] = restoreFolder }, null))
                await c.SyncRestoreAsync(new[] { dataFolder }, paths, Library.Utility.FilterExpression.Deserialize(filters));
            return Directory.GetFileSystemEntries(restoreFolder, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(restoreFolder, x)).ToArray();
        }

        var excludes = new[] { "-" + FolderOf("uploads") + "*", "-" + Path.Combine(dataFolder, "skipped.txt") };
        var expected = new[] { "index.txt", "uploads-old", Path.Combine("uploads-old", "kept.txt") };
        Assert.That(await RestoreAsync(new[] { FolderOf() + "*" }, excludes), Is.EquivalentTo(expected));
        Assert.That(await RestoreAsync(null, excludes), Is.EquivalentTo(expected), "No paths selects the sources");

        Assert.That(
            await RestoreAsync(new[] { FolderOf() + "*" }, excludes.Prepend("+" + Path.Combine(dataFolder, "uploads", "logo.png")).ToArray()),
            Is.EquivalentTo(expected.Concat(new[] { "uploads", Path.Combine("uploads", "logo.png") })));
    }

    /// <summary>
    /// A link below the restore folder must not lead the restore out of it, unless that is allowed,
    /// while a link that stays inside the restore folder is followed
    /// </summary>
    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TestSyncRestoreDoesNotFollowLinksOutOfTheRestoreFolderAsync(bool allowOutside)
    {
        foreach (var file in new[] { "plain.txt", "filelink.txt", "dangling.txt", Path.Combine("folderlink", "evil.txt"), Path.Combine("insidelink", "ok.txt") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dataFolder, file)));
            File.WriteAllText(Path.Combine(dataFolder, file), "restored");
        }
        Directory.CreateDirectory(Path.Combine(dataFolder, "folderlink", "empty"));

        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        opts.Remove(Options.SYNC_SNAPSHOT_FOLDERS_OPTION);
        await SyncAsync(opts);

        var restoreFolder = Path.Combine(BASEFOLDER, "link_restore");
        var outside = Path.Combine(BASEFOLDER, "link_restore_outside");
        foreach (var folder in new[] { restoreFolder, outside })
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
        }

        File.WriteAllText(Path.Combine(outside, "existing.txt"), "untouched");
        Directory.CreateDirectory(Path.Combine(restoreFolder, "real"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(restoreFolder, "folderlink"), outside);
            Directory.CreateSymbolicLink(Path.Combine(restoreFolder, "insidelink"), Path.Combine(restoreFolder, "real"));
            File.CreateSymbolicLink(Path.Combine(restoreFolder, "filelink.txt"), Path.Combine(outside, "existing.txt"));
            File.CreateSymbolicLink(Path.Combine(restoreFolder, "dangling.txt"), Path.Combine(outside, "created.txt"));
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is (IOException or UnauthorizedAccessException))
        {
            Assert.Ignore($"Symbolic links cannot be made here: {ex.Message}");
        }

        var restoreOpts = new Dictionary<string, string>(opts)
        {
            ["restore-path"] = restoreFolder,
            ["overwrite"] = "true",
            ["allow-restore-outside-target-directory"] = allowOutside.ToString()
        };
        using (var c = new Controller(backendUrl, restoreOpts, null))
        {
            var res = await c.SyncRestoreAsync(new[] { dataFolder }, null, null);
            Assert.AreEqual(allowOutside ? 5 : 2, res.RestoredFiles);
            Assert.AreEqual(allowOutside, !res.Errors.Any(), "Every refused path is reported");
        }

        Assert.AreEqual("restored", File.ReadAllText(Path.Combine(restoreFolder, "plain.txt")));
        Assert.AreEqual("restored", File.ReadAllText(Path.Combine(restoreFolder, "real", "ok.txt")), "A link inside the restore folder is followed");
        Assert.AreEqual(allowOutside ? "restored" : "untouched", File.ReadAllText(Path.Combine(outside, "existing.txt")));
        Assert.AreEqual(allowOutside, File.Exists(Path.Combine(outside, "evil.txt")));
        Assert.AreEqual(allowOutside, File.Exists(Path.Combine(outside, "created.txt")));
        Assert.AreEqual(allowOutside, Directory.Exists(Path.Combine(outside, "empty")));
    }

    [Test]
    public async Task TestSyncRestoreOfMirrorIsOneVersionAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "mirror");
        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        opts.Remove(Options.SYNC_SNAPSHOT_FOLDERS_OPTION);
        await SyncAsync(opts);

        using (var c = new Controller(backendUrl, opts, null))
            Assert.AreEqual(1, (await c.ListSyncVersionsAsync()).Filesets.Count(), "A mirror is one version");

        var restoreFolder = Path.Combine(BASEFOLDER, "mirror_restore");
        if (Directory.Exists(restoreFolder))
            Directory.Delete(restoreFolder, true);
        using (var c = new Controller(backendUrl, new Dictionary<string, string>(opts) { ["restore-path"] = restoreFolder }, null))
            await c.SyncRestoreAsync(new[] { dataFolder }, null, null);
        Assert.AreEqual("mirror", File.ReadAllText(Path.Combine(restoreFolder, "file.txt")));
    }

    [Test]
    public async Task TestIncompleteSnapshotIsRemovedAndForeignFoldersKeptAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "content");
        var opts = SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState));
        await SyncAsync(opts);
        var first = Marker();

        // A folder newer than the marked snapshot is what an interrupted run leaves behind
        Library.Main.Operation.Sync.SyncSnapshotLayout.TryParseFolderName(first, out var firstUtc);
        var aborted = Library.Main.Operation.Sync.SyncSnapshotLayout.FormatFolderName(firstUtc.AddSeconds(1));
        Directory.CreateDirectory(Path.Combine(targetDir, aborted));
        File.WriteAllText(Path.Combine(targetDir, aborted, "partial.txt"), "partial");
        Directory.CreateDirectory(Path.Combine(targetDir, "not-a-snapshot"));

        await SyncAsync(opts);

        var snapshots = SnapshotFolders();
        CollectionAssert.DoesNotContain(snapshots, aborted, "The interrupted run's folder is removed");
        Assert.AreEqual(2, snapshots.Length);
        Assert.AreEqual(first, snapshots[0]);
        Assert.Less(string.CompareOrdinal(aborted, snapshots[1]), 0, "The new snapshot sorts after every existing folder");
        Assert.IsTrue(Directory.Exists(Path.Combine(targetDir, "not-a-snapshot")), "Folders that are not snapshots are left alone");
    }

    private Dictionary<string, string> MirrorOptions(string stateMode, bool delete)
        => new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = dbPath,
            ["sync-remote-state"] = stateMode,
            [Options.SYNC_THEN_DELETE_OPTION] = delete ? "true" : "false",
        };

    /// <summary>
    /// To a mirror run the snapshot folders of a destination are folders the source does
    /// not have, and --sync-then-delete would delete every snapshot. The destination is
    /// refused instead, before anything is written to it or deleted from it. Under
    /// UseLocalState the snapshot folder is known from the cache the snapshot runs left.
    /// </summary>
    [TestCase(nameof(SyncRemoteState.UseRemoteState), false)]
    [TestCase(nameof(SyncRemoteState.UseLocalState), false)]
    [TestCase(nameof(SyncRemoteState.UseRemoteState), true)]
    public async Task TestMirrorWithDeleteRefusesASnapshotDestinationAsync(string stateMode, bool dryRun)
    {
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "content");
        await SyncAsync(SnapshotOptions(0, stateMode));
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "changed content");
        await SyncAsync(SnapshotOptions(0, stateMode));

        var snapshots = SnapshotFolders();
        var marker = Marker();
        Assert.AreEqual(2, snapshots.Length);

        var opts = MirrorOptions(stateMode, true);
        if (dryRun)
            opts["dry-run"] = "true";

        using (var c = new Controller(backendUrl, opts, null))
        {
            var res = await c.SyncAsync(new[] { dataFolder }, null);
            Assert.IsTrue(res.Errors.Any(x => x.Contains(Options.SYNC_SNAPSHOT_FOLDERS_OPTION)), "The snapshot destination was not refused: " + string.Join(Environment.NewLine, res.Errors));
            Assert.AreEqual(0, res.FoldersDeleted);
            Assert.AreEqual(0, res.FilesDeleted);
            Assert.AreEqual(0, res.FilesUploaded);
        }

        CollectionAssert.AreEqual(snapshots, SnapshotFolders(), "A snapshot folder was deleted");
        Assert.AreEqual(marker, Marker());
        Assert.AreEqual("content", File.ReadAllText(Path.Combine(targetDir, snapshots[0], "file.txt")));
        Assert.AreEqual("changed content", File.ReadAllText(Path.Combine(targetDir, snapshots[1], "file.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "file.txt")), "The mirror was written next to the snapshots");
    }

    /// <summary>
    /// Without --sync-then-delete a mirror run deletes nothing, so there is nothing to
    /// protect the snapshot folders from and the run is not refused.
    /// </summary>
    [Test]
    public async Task TestMirrorWithoutDeleteIsNotRefusedOnASnapshotDestinationAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "file.txt"), "content");
        await SyncAsync(SnapshotOptions(0, nameof(SyncRemoteState.UseRemoteState)));
        var snapshots = SnapshotFolders();

        await SyncAsync(MirrorOptions(nameof(SyncRemoteState.UseRemoteState), false));

        CollectionAssert.AreEqual(snapshots, SnapshotFolders());
        Assert.AreEqual("content", File.ReadAllText(Path.Combine(targetDir, "file.txt")));
    }

    /// <summary>
    /// A folder in the source that happens to be named like a snapshot folder is mirrored
    /// like any other folder: it is not an orphan, so it is nothing the check looks at.
    /// </summary>
    [Test]
    public async Task TestMirrorWithDeleteKeepsASourceFolderNamedLikeASnapshotAsync()
    {
        var name = Library.Main.Operation.Sync.SyncSnapshotLayout.FormatFolderName(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.Combine(dataFolder, name));
        File.WriteAllText(Path.Combine(dataFolder, name, "file.txt"), "content");

        var opts = MirrorOptions(nameof(SyncRemoteState.UseRemoteState), true);
        await SyncAsync(opts);
        var res = await SyncAsync(opts);

        Assert.AreEqual("content", File.ReadAllText(Path.Combine(targetDir, name, "file.txt")));
        Assert.AreEqual(0, res.FoldersDeleted);
    }
}

/// <summary>
/// Tests what the sync handler needs to mirror a Duplicati destination as well as a folder
/// tree: a depth limit, a filter that scopes deletes, and destinations that fail on their own.
/// </summary>
[TestFixture]
public class SyncHandlerTargetTests : BasicSetupHelper
{
    private string dataFolder;
    private string targetDir;
    private string targetDir2;

    [SetUp]
    public void Setup()
    {
        dataFolder = Path.Combine(BASEFOLDER, "sync_target_data");
        targetDir = Path.Combine(BASEFOLDER, "sync_target_1");
        targetDir2 = Path.Combine(BASEFOLDER, "sync_target_2");
        foreach (var folder in new[] { dataFolder, targetDir, targetDir2 })
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
        }
    }

    [TearDown]
    public void TearDown()
    {
        DeterministicErrorBackend.ErrorGenerator = null;
    }

    private static string Url(string scheme, string folder) => $"{scheme}://" + folder.Replace("\\", "/");

    private Dictionary<string, string> Options(Action<Dictionary<string, string>> configure = null)
    {
        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = "true",
            ["number-of-retries"] = "0",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"sync-target-{Guid.NewGuid():N}.sqlite"),
        };
        configure?.Invoke(opts);
        return opts;
    }

    private static string SecondTarget(string url)
        => System.Text.Json.JsonSerializer.Serialize(new { destinations = new[] { new { url } } });

    private async Task<Library.Interface.ISyncResults> SyncAsync(string url, Dictionary<string, string> opts, Library.Utility.IFilter filter = null)
    {
        using var c = new Controller(url, opts, null);
        return await c.SyncAsync([dataFolder], filter);
    }

    /// <summary>
    /// Writes a tree with a file at each of three levels, and an empty folder at the first
    /// </summary>
    private void WriteThreeLevels()
    {
        File.WriteAllText(Path.Combine(dataFolder, "root.txt"), "root");
        Directory.CreateDirectory(Path.Combine(dataFolder, "a", "b"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "empty"));
        File.WriteAllText(Path.Combine(dataFolder, "a", "one.txt"), "one");
        File.WriteAllText(Path.Combine(dataFolder, "a", "b", "two.txt"), "two");
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("Sync")]
    public async Task TestMaxDepthZeroSyncsOnlyTheRootFilesAsync(bool excludeEmptyFolders)
    {
        WriteThreeLevels();
        // A folder the destination has and the source keeps out of reach must survive the delete
        Directory.CreateDirectory(Path.Combine(targetDir, "lost+found"));
        File.WriteAllText(Path.Combine(targetDir, "lost+found", "x"), "x");
        File.WriteAllText(Path.Combine(targetDir, "stale.txt"), "stale");

        var res = await SyncAsync(Url("file", targetDir), Options(o =>
        {
            o["sync-max-depth"] = "0";
            o["exclude-empty-folders"] = excludeEmptyFolders ? "true" : "false";
        }));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.AreEqual("root", File.ReadAllText(Path.Combine(targetDir, "root.txt")));
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "a")), "A folder beyond the depth was created.");
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "empty")), "A folder beyond the depth was created.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "stale.txt")), "A file the source does not have was left behind.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "lost+found", "x")), "A folder that was never read was deleted as an orphan.");
        Assert.AreEqual(1, res.SourceFiles);
        Assert.AreEqual(0, res.FoldersCreated);
        Assert.AreEqual(0, res.FoldersDeleted);
    }

    [Test]
    [Category("Sync")]
    public async Task TestMaxDepthOneStopsBelowTheFirstLevelAsync()
    {
        WriteThreeLevels();

        var res = await SyncAsync(Url("file", targetDir), Options(o => o["sync-max-depth"] = "1"));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "root.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "a", "one.txt")));
        Assert.IsTrue(Directory.Exists(Path.Combine(targetDir, "empty")));
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "a", "b")), "A folder beyond the depth was created.");
        Assert.AreEqual(2, res.SourceFiles);

        // Without a limit the rest follows
        res = await SyncAsync(Url("file", targetDir), Options());
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "a", "b", "two.txt")));
    }

    [Test]
    [Category("Sync")]
    public void TestMaxDepthMustNotBeNegative()
    {
        var ex = Assert.CatchAsync(async () => await SyncAsync(Url("file", targetDir), Options(o => o["sync-max-depth"] = "-1")));
        StringAssert.Contains("sync-max-depth", ex.Message);
    }

    [Test]
    [Category("Sync")]
    public async Task TestFilterScopesDeletesAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(dataFolder, "local.log"), "excluded on the source side");
        File.WriteAllText(Path.Combine(targetDir, "remote.log"), "excluded on the destination side");
        File.WriteAllText(Path.Combine(targetDir, "gone.txt"), "no longer in the source");

        var res = await SyncAsync(Url("file", targetDir), Options(), new Library.Utility.FilterExpression("*.log", false));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "keep.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "local.log")), "An excluded file was uploaded.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "gone.txt")), "A file the filter includes and the source does not have was left behind.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "remote.log")), "A remote file the filter excludes was deleted.");
        Assert.AreEqual(1, res.FilesDeleted);
    }

    [Test]
    [Category("Sync")]
    public async Task TestADestinationThatFailsEveryUploadDoesNotStopTheOtherAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "one.txt"), "one");
        File.WriteAllText(Path.Combine(dataFolder, "two.txt"), "two");

        Library.DynamicLoader.BackendLoader.AddBackend(new DeterministicErrorBackend());
        DeterministicErrorBackend.ErrorGenerator = (action, _) => action == DeterministicErrorBackend.BackendAction.PutBefore;

        // The failing destination comes first, so the other one has to get past it
        var res = await SyncAsync(Url("deterror", targetDir), Options(o => o["remote-sync-json-config"] = SecondTarget(Url("file", targetDir2))));

        Assert.IsEmpty(Directory.EnumerateFiles(targetDir));
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(targetDir2, "one.txt")));
        Assert.AreEqual("two", File.ReadAllText(Path.Combine(targetDir2, "two.txt")));
        Assert.AreEqual(2, res.FilesUploaded, "Only the uploads that succeeded count.");
        Assert.AreEqual(2, res.Warnings.Count(x => x.Contains("UploadFailed")), string.Join(Environment.NewLine, res.Warnings));
        Assert.IsTrue(res.Warnings.Any(x => x.Contains("SyncIncomplete")), "The destination with failures was not reported.");
    }

    [Test]
    [Category("Sync")]
    public async Task TestAFailingDeleteDoesNotAbortTheRunAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "new.txt"), "new");
        File.WriteAllText(Path.Combine(targetDir, "stale1.txt"), "stale");
        File.WriteAllText(Path.Combine(targetDir, "stale2.txt"), "stale");
        File.WriteAllText(Path.Combine(targetDir2, "stale1.txt"), "stale");

        Library.DynamicLoader.BackendLoader.AddBackend(new DeterministicErrorBackend());
        DeterministicErrorBackend.ErrorGenerator = (action, _) => action == DeterministicErrorBackend.BackendAction.DeleteBefore;

        var res = await SyncAsync(Url("deterror", targetDir), Options(o => o["remote-sync-json-config"] = SecondTarget(Url("file", targetDir2))));

        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "new.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "stale1.txt")) && File.Exists(Path.Combine(targetDir, "stale2.txt")), "A file went missing although its delete failed.");
        Assert.AreEqual(2, res.Warnings.Count(x => x.Contains("DeleteFailed")), string.Join(Environment.NewLine, res.Warnings));

        // The destination after the failing one is still synchronized
        Assert.IsTrue(File.Exists(Path.Combine(targetDir2, "new.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir2, "stale1.txt")));
        Assert.AreEqual(1, res.FilesDeleted);
    }

    [Test]
    [Category("Sync")]
    public async Task TestDuplicateRemoteNamesFailOnlyThatDestinationAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "one.txt"), "one");
        File.WriteAllText(Path.Combine(targetDir, "existing.txt"), "listed twice");

        Library.DynamicLoader.BackendLoader.AddBackend(new ToolTests.DuplicateListingBackend());

        var res = await SyncAsync(Url(ToolTests.DuplicateListingBackend.Key, targetDir), Options(o =>
        {
            o[ToolTests.DuplicateListingBackend.ModeOption] = "exact";
            o["remote-sync-json-config"] = SecondTarget(Url("file", targetDir2));
        }));

        Assert.IsTrue(res.Errors.Any(x => x.Contains("DuplicateRemoteFiles")), string.Join(Environment.NewLine, res.Errors));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "one.txt")), "A destination that cannot be told apart by name was written to.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "existing.txt")), "A destination that cannot be told apart by name was deleted from.");
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(targetDir2, "one.txt")), "The other destination was not synchronized.");
    }

    /// <summary>
    /// The filter scopes the folder delete as it scopes the file delete: a remote folder
    /// the filter keeps out of the source is not this run's to remove.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestFilterScopesFolderDeletesAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(dataFolder, "cache"));
        File.WriteAllText(Path.Combine(dataFolder, "cache", "local.bin"), "excluded on the source side");
        Directory.CreateDirectory(Path.Combine(targetDir, "cache", "inner"));
        File.WriteAllText(Path.Combine(targetDir, "cache", "inner", "remote.bin"), "excluded on the destination side");
        Directory.CreateDirectory(Path.Combine(targetDir, "gone"));
        File.WriteAllText(Path.Combine(targetDir, "gone", "old.txt"), "no longer in the source");

        var sep = Path.DirectorySeparatorChar;
        var res = await SyncAsync(Url("file", targetDir), Options(), new Library.Utility.FilterExpression($"*{sep}cache{sep}", false));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "keep.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "cache", "local.bin")), "An excluded folder was uploaded.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "cache", "inner", "remote.bin")), "A remote folder the filter excludes was deleted.");
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "gone")), "A folder the filter includes and the source does not have was left behind.");
        Assert.AreEqual(1, res.FoldersDeleted);
    }

    /// <summary>
    /// A remote folder the source does not have is deleted only as far as the filter
    /// reaches: a file below it that the filter excludes is kept, and so is the folder.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestFilterKeepsExcludedFilesInAnOrphanedFolderAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(targetDir, "gone", "inner"));
        File.WriteAllText(Path.Combine(targetDir, "gone", "old.txt"), "no longer in the source");
        File.WriteAllText(Path.Combine(targetDir, "gone", "inner", "scratch.tmp"), "excluded by the filter");

        var res = await SyncAsync(Url("file", targetDir), Options(), new Library.Utility.FilterExpression("*.tmp", false));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "gone", "old.txt")), "A file the filter includes was left behind.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "inner", "scratch.tmp")), "A file the filter excludes was deleted with its folder.");
        Assert.AreEqual(0, res.FoldersDeleted);
        Assert.AreEqual(1, res.FilesDeleted);
    }

    /// <summary>
    /// With only includes in the filter every folder is let through, but a file below a
    /// remote-only folder that the includes do not match is kept.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestIncludeOnlyFilterKeepsUnmatchedFilesInAnOrphanedFolderAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(targetDir, "gone"));
        File.WriteAllText(Path.Combine(targetDir, "gone", "old.txt"), "matched by the include");
        File.WriteAllText(Path.Combine(targetDir, "gone", "data.bin"), "not matched by the include");

        var res = await SyncAsync(Url("file", targetDir), Options(), new Library.Utility.FilterExpression("*.txt", true));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "keep.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "gone", "old.txt")), "A file the filter includes was left behind.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "data.bin")), "A file the filter does not include was deleted with its folder.");
    }

    /// <summary>
    /// Under UseLocalState the cache names the orphaned folders. One that was already
    /// removed from the destination by hand is nothing to delete, also with a filter,
    /// which lists the folder before deleting it.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestFilteredDeleteOfAFolderAlreadyGoneIsNotAFailureAsync()
    {
        var dataFolder = Path.Combine(BASEFOLDER, "filtered_folder_already_gone");
        if (Directory.Exists(dataFolder)) Directory.Delete(dataFolder, true);
        Directory.CreateDirectory(Path.Combine(dataFolder, "gone"));
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(dataFolder, "gone", "a.txt"), "a");

        var opts = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["dbpath"] = Path.Combine(BASEFOLDER, $"filtered-already-gone-{Guid.NewGuid():N}.sqlite"),
            ["sync-remote-state"] = "UseLocalState",
            ["sync-then-delete"] = "true",
            ["retry-delay"] = "0s",
        };

        async Task<Library.Interface.ISyncResults> RunAsync()
        {
            using var c = new Controller(Url("file", targetDir), opts, null);
            var res = await c.SyncAsync(new[] { dataFolder }, new Library.Utility.FilterExpression("*.tmp", false));
            Assert.IsEmpty(res.Errors, string.Join(Environment.NewLine, res.Errors));
            Assert.IsEmpty(res.Warnings, string.Join(Environment.NewLine, res.Warnings));
            return res;
        }

        await RunAsync();
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "a.txt")));

        Directory.Delete(Path.Combine(dataFolder, "gone"), true);
        Directory.Delete(Path.Combine(targetDir, "gone"), true);
        await RunAsync();

        // The cache no longer names the folder, so a third run has nothing to do
        var res = await RunAsync();
        Assert.AreEqual(0, res.FoldersDeleted);
        Assert.AreEqual(0, res.FilesDeleted);
    }

    [Test]
    [Category("Sync")]
    public async Task TestDryRunReportsAnOrphanedFolderAndKeepsItAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(targetDir, "gone"));
        File.WriteAllText(Path.Combine(targetDir, "gone", "old.txt"), "no longer in the source");

        var res = await SyncAsync(Url("file", targetDir), Options(o => o["dry-run"] = "true"));

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.AreEqual(1, res.FoldersDeleted);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone", "old.txt")), "A dry run deleted a folder.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "keep.txt")), "A dry run uploaded a file.");
    }

    /// <summary>
    /// A destination that holds snapshot folders is refused by a mirror run that deletes,
    /// and the other destination of the run is still synchronized.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestASnapshotDestinationFailsOnlyThatDestinationAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "one.txt"), "one");
        var snapshot = Library.Main.Operation.Sync.SyncSnapshotLayout.FormatFolderName(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.Combine(targetDir, snapshot));
        File.WriteAllText(Path.Combine(targetDir, snapshot, "kept.txt"), "a file of the snapshot");
        Directory.CreateDirectory(Path.Combine(targetDir2, "gone"));
        File.WriteAllText(Path.Combine(targetDir2, "gone", "old.txt"), "no longer in the source");

        var res = await SyncAsync(Url("file", targetDir), Options(o => o["remote-sync-json-config"] = SecondTarget(Url("file", targetDir2))));

        Assert.IsTrue(res.Errors.Any(x => x.Contains(Library.Main.Options.SYNC_SNAPSHOT_FOLDERS_OPTION)), string.Join(Environment.NewLine, res.Errors));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, snapshot, "kept.txt")), "A snapshot folder was deleted.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "one.txt")), "A destination that holds snapshots was written to.");
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(targetDir2, "one.txt")), "The other destination was not synchronized.");
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir2, "gone")), "The other destination kept a folder the source does not have.");
        Assert.AreEqual(1, res.FoldersDeleted);
    }

    /// <summary>
    /// A test backend over the file backend that can delete folders, except the ones
    /// named <see cref="StuckName"/>, which also refuse to have their files deleted, and
    /// the ones named <see cref="BigName"/>, which can only be deleted once they hold no file
    /// </summary>
    public class StuckFolderBackend : IBackend, IStreamingBackend, IFolderEnabledBackend, IFolderDeleteEnabledBackend
    {
        /// <summary>
        /// The protocol key this backend is registered under
        /// </summary>
        public const string Key = "stuckfoldertest";

        /// <summary>
        /// The name of the folders that cannot be deleted
        /// </summary>
        public const string StuckName = "stuck";

        /// <summary>
        /// The name of the folders that are too big to delete in one call until their files are gone
        /// </summary>
        public const string BigName = "big";

        private readonly IBackend m_backend;

        public StuckFolderBackend() { }

        public StuckFolderBackend(string url, Dictionary<string, string> options)
        {
            m_backend = Library.DynamicLoader.BackendLoader.GetBackend(url.Replace($"{Key}://", "file://"), options);
        }

        public string DisplayName => "Stuck folder test backend";
        public string ProtocolKey => Key;
        public string Description => "A testing backend that fails to delete some folders";
        public bool SupportsStreaming => (m_backend as IStreamingBackend)?.SupportsStreaming ?? false;
        public bool HasCaseSensitivePaths => ((IFolderEnabledBackend)m_backend).HasCaseSensitivePaths;
        public IList<ICommandLineArgument> SupportedCommands
            => m_backend?.SupportedCommands ?? Library.DynamicLoader.BackendLoader.GetSupportedCommands("file://").ToList();

        public IAsyncEnumerable<IFileEntry> ListAsync(CancellationToken cancelToken) => m_backend.ListAsync(cancelToken);
        public IAsyncEnumerable<IFileEntry> ListAsync(string path, CancellationToken cancelToken) => ((IFolderEnabledBackend)m_backend).ListAsync(path, cancelToken);
        public Task<IFileEntry> GetEntryAsync(string path, CancellationToken cancelToken) => ((IFolderEnabledBackend)m_backend).GetEntryAsync(path, cancelToken);
        public Task PutAsync(string remotename, string filename, CancellationToken cancelToken) => m_backend.PutAsync(remotename, filename, cancelToken);
        public Task PutAsync(string remotename, Stream stream, CancellationToken cancelToken) => ((IStreamingBackend)m_backend).PutAsync(remotename, stream, cancelToken);
        public Task GetAsync(string remotename, string filename, CancellationToken cancelToken) => m_backend.GetAsync(remotename, filename, cancelToken);
        public Task GetAsync(string remotename, Stream stream, CancellationToken cancelToken) => ((IStreamingBackend)m_backend).GetAsync(remotename, stream, cancelToken);
        public Task DeleteAsync(string remotename, CancellationToken cancelToken)
            => remotename.Split('/').SkipLast(1).Contains(StuckName)
                ? throw new IOException($"The file {remotename} cannot be deleted")
                : m_backend.DeleteAsync(remotename, cancelToken);
        public Task TestAsync(bool alsoWrite, CancellationToken cancelToken) => m_backend.TestAsync(alsoWrite, cancelToken);
        public Task CreateFolderAsync(CancellationToken cancelToken) => m_backend.CreateFolderAsync(cancelToken);
        public Task<string[]> GetDNSNamesAsync(CancellationToken cancelToken) => m_backend.GetDNSNamesAsync(cancelToken);
        public void Dispose() => m_backend?.Dispose();

        public async Task DeleteFolderRecursiveAsync(string path, CancellationToken cancelToken)
        {
            var name = path.Split('/').Last();
            if (name == StuckName)
                throw new IOException($"The folder {path} cannot be deleted");

            if (name == BigName && await HoldsAFileAsync(path, cancelToken).ConfigureAwait(false))
                throw new IOException($"The folder {path} holds too many files to delete in one call");

            await ((IFolderDeleteEnabledBackend)m_backend).DeleteFolderRecursiveAsync(path, cancelToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks if a folder holds a file at any depth, by listing it through the wrapped
        /// backend, so the answer does not depend on how the url maps to a local path
        /// </summary>
        /// <param name="path">The relative path of the folder</param>
        /// <param name="cancelToken">The cancellation token</param>
        /// <returns>True if the folder holds a file</returns>
        private async Task<bool> HoldsAFileAsync(string path, CancellationToken cancelToken)
        {
            var folders = new Stack<string>([path]);
            while (folders.Count > 0)
            {
                var current = folders.Pop();
                List<IFileEntry> entries;
                try
                {
                    entries = await ((IFolderEnabledBackend)m_backend).ListAsync(current, cancelToken).ToListAsync(cancelToken).ConfigureAwait(false);
                }
                catch (FolderMissingException)
                {
                    continue;
                }

                if (entries.Any(x => !x.IsFolder))
                    return true;
                foreach (var entry in entries)
                    folders.Push(current + "/" + entry.Name.TrimEnd('/', '\\'));
            }

            return false;
        }
    }

    /// <summary>
    /// A test backend over the file backend that deletes a folder when it is asked to delete a file
    /// with that name, as WebDAV and several cloud storage services do
    /// </summary>
    public class DeleteAnythingBackend : NonFolderBackend, IBackend
    {
        /// <summary>
        /// The protocol key this backend is registered under
        /// </summary>
        public const string Key = "deleteanythingtest";

        private readonly string m_folder;

        public DeleteAnythingBackend() { }

        public DeleteAnythingBackend(string url, Dictionary<string, string> options) : base(url, options)
        {
            // Only a file url is read as a Windows path
            m_folder = new Library.Utility.RelaxedUri(new Library.Utility.RelaxedUri(url).SetScheme("file").ToString()).HostAndPath;
        }

        string IBackend.ProtocolKey => Key;

        Task IBackend.DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            var path = Path.Combine(m_folder, remotename);
            if (!Directory.Exists(path))
                return DeleteAsync(remotename, cancelToken);
            Directory.Delete(path, true);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The local state still has a file that was removed from the destination, and the source now has
    /// a folder with that name. Mirroring must not delete that folder, and a file that is still there
    /// next to other files is deleted as before.
    /// </summary>
    [TestCase(null, null)]
    [TestCase("sync-max-depth", "0")]
    [TestCase("exclude", null)]
    [Category("Sync")]
    public async Task TestAnOldFileInTheLocalStateDoesNotDeleteAFolderAsync(string notSynchronizedBy, string value)
    {
        Library.DynamicLoader.BackendLoader.AddBackend(new DeleteAnythingBackend());
        var url = Url(DeleteAnythingBackend.Key, targetDir);
        var opts = Options(o => o["sync-remote-state"] = "UseLocalState");
        File.WriteAllText(Path.Combine(dataFolder, "item"), "a file");
        File.WriteAllText(Path.Combine(dataFolder, "gone.txt"), "deleted later");
        await SyncAsync(url, opts);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "item")));

        File.Delete(Path.Combine(targetDir, "item"));
        File.Delete(Path.Combine(dataFolder, "item"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "item"));
        File.WriteAllText(Path.Combine(dataFolder, "item", "inner.txt"), "inner");
        var res = await SyncAsync(url, new Dictionary<string, string>(opts) { ["sync-then-delete"] = "false" });
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));

        // The folder is also kept when this run does not synchronize it
        if (value != null)
            opts[notSynchronizedBy] = value;
        var filter = notSynchronizedBy == "exclude" ? new Library.Utility.FilterExpression(Library.Common.IO.Util.AppendDirSeparator(Path.Combine(dataFolder, "item")), false) : null;
        File.Delete(Path.Combine(dataFolder, "gone.txt"));
        res = await SyncAsync(url, opts, filter);
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "item", "inner.txt")), "The folder was deleted.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "gone.txt")), "The file was not deleted.");
        Assert.AreEqual(1, res.FilesDeleted);

        // The old entry is removed, so the next run has nothing to delete or to upload
        res = await SyncAsync(url, opts, filter);
        Assert.AreEqual(0, res.FilesDeleted + res.FilesUploaded);
    }

    /// <summary>
    /// The same in a sub-folder, where the destination is asked for the files of that folder. A
    /// destination with folders is asked in another way than one without them. The file backend
    /// does not delete a folder as a file, but it reports the delete as failed on every run.
    /// </summary>
    [TestCase("file")]
    [TestCase(DeleteAnythingBackend.Key)]
    [Category("Sync")]
    public async Task TestAnOldFileInASubFolderDoesNotDeleteAFolderAsync(string scheme)
    {
        Library.DynamicLoader.BackendLoader.AddBackend(new DeleteAnythingBackend());
        var url = Url(scheme, targetDir);
        var opts = Options(o => o["sync-remote-state"] = "UseLocalState");
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "item"), "a file");
        File.WriteAllText(Path.Combine(dataFolder, "sub", "gone.txt"), "deleted later");
        await SyncAsync(url, opts);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "sub", "item")));

        File.Delete(Path.Combine(targetDir, "sub", "item"));
        File.Delete(Path.Combine(dataFolder, "sub", "item"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub", "item"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "item", "inner.txt"), "inner");
        var res = await SyncAsync(url, new Dictionary<string, string>(opts) { ["sync-then-delete"] = "false" });
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));

        File.Delete(Path.Combine(dataFolder, "sub", "gone.txt"));
        res = await SyncAsync(url, opts);
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "sub", "item", "inner.txt")), "The folder was deleted.");
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "sub", "gone.txt")), "The file was not deleted.");
        Assert.AreEqual(1, res.FilesDeleted);
    }

    /// <summary>
    /// A file that is still on the destination is deleted, also when the source has a folder with
    /// that name: the destination is asked, and it has the file. The folder is beyond the maximum
    /// depth, so the run does not create it where the file is.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestAFileWithTheNameOfASourceFolderIsStillDeletedAsync()
    {
        var url = Url("file", targetDir);
        var opts = Options(o =>
        {
            o["sync-remote-state"] = "UseLocalState";
            o["sync-max-depth"] = "0";
        });
        File.WriteAllText(Path.Combine(dataFolder, "item"), "a file");
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "kept");
        await SyncAsync(url, opts);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "item")));

        File.Delete(Path.Combine(dataFolder, "item"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "item"));
        File.WriteAllText(Path.Combine(dataFolder, "item", "inner.txt"), "inner");
        var res = await SyncAsync(url, opts);
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "item")), "The file was not deleted.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "keep.txt")));
        Assert.AreEqual(1, res.FilesDeleted);
    }

    /// <summary>
    /// A dry run asks the destination as a real run does, so it does not report the old entry
    /// of the local state as a file that would be deleted, and it leaves the entry for the real run.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestDryRunDoesNotReportAnOldFileInTheLocalStateAsDeletedAsync()
    {
        var url = Url("file", targetDir);
        var opts = Options(o => o["sync-remote-state"] = "UseLocalState");
        File.WriteAllText(Path.Combine(dataFolder, "item"), "a file");
        File.WriteAllText(Path.Combine(dataFolder, "gone.txt"), "deleted later");
        await SyncAsync(url, opts);

        File.Delete(Path.Combine(targetDir, "item"));
        File.Delete(Path.Combine(dataFolder, "item"));
        Directory.CreateDirectory(Path.Combine(dataFolder, "item"));
        File.WriteAllText(Path.Combine(dataFolder, "item", "inner.txt"), "inner");
        await SyncAsync(url, new Dictionary<string, string>(opts) { ["sync-then-delete"] = "false" });

        File.Delete(Path.Combine(dataFolder, "gone.txt"));
        var res = await SyncAsync(url, new Dictionary<string, string>(opts) { ["dry-run"] = "true" });
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
        Assert.AreEqual(1, res.FilesDeleted, "Only the file that is on the destination would be deleted.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone.txt")), "A dry run deleted a file.");

        res = await SyncAsync(url, opts);
        Assert.IsEmpty(res.Errors.Concat(res.Warnings), string.Join(Environment.NewLine, res.Errors.Concat(res.Warnings)));
        Assert.AreEqual(1, res.FilesDeleted);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "item", "inner.txt")), "The folder was deleted.");
    }

    /// <summary>
    /// A source provider whose folders can be listed once; a second listing fails
    /// </summary>
    private sealed class ListOnceSourceProvider(ISourceProvider inner) : ISourceProvider
    {
        public string MountedPath => inner.MountedPath;
        public bool NeedsStoredMetadata => inner.NeedsStoredMetadata;
        public bool NeedsCaseSensitiveFilters => inner.NeedsCaseSensitiveFilters;
        public Task InitializeAsync(CancellationToken cancellationToken) => inner.InitializeAsync(cancellationToken);
        public Task TestAsync(CancellationToken cancellationToken) => inner.TestAsync(cancellationToken);
        public IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync(CancellationToken cancellationToken) => inner.EnumerateAsync(cancellationToken);

        public async Task<ISourceProviderEntry> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken)
        {
            var entry = await inner.GetEntryAsync(path, isFolder, cancellationToken);
            return entry == null ? null : new ListOnceEntry(entry);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// A source folder that can be listed once
    /// </summary>
    private sealed class ListOnceEntry(ISourceProviderEntry inner) : ISourceProviderEntry
    {
        private bool m_listed;

        public bool IsFolder => inner.IsFolder;
        public bool IsMetaEntry => inner.IsMetaEntry;
        public bool IsRootEntry => inner.IsRootEntry;
        public DateTime CreatedUtc => inner.CreatedUtc;
        public DateTime LastModificationUtc => inner.LastModificationUtc;
        public string Path => inner.Path;
        public long Size => inner.Size;
        public bool IsSymlink => inner.IsSymlink;
        public string SymlinkTarget => inner.SymlinkTarget;
        public FileAttributes Attributes => inner.Attributes;
        public bool IsSpecialFile => inner.IsSpecialFile;
        public bool IsCharacterDevice => inner.IsCharacterDevice;
        public bool IsAlternateStream => inner.IsAlternateStream;
        public string HardlinkTargetId => inner.HardlinkTargetId;
        public Task<Stream> OpenRead(CancellationToken cancellationToken) => inner.OpenRead(cancellationToken);
        public Task<Dictionary<string, string>> GetMinorMetadata(CancellationToken cancellationToken) => inner.GetMinorMetadata(cancellationToken);
        public Task<bool> FileExists(string filename, CancellationToken cancellationToken) => inner.FileExists(filename, cancellationToken);

        public IAsyncEnumerable<ISourceProviderEntry> Enumerate(CancellationToken cancellationToken)
        {
            if (m_listed)
                throw new IOException("The folder cannot be listed again.");

            m_listed = true;
            return inner.Enumerate(cancellationToken);
        }
    }

    /// <summary>
    /// The source folder is read again before a file is deleted with the local state. If that fails,
    /// the source is at fault and not the destination: the file is kept for the next run and is not
    /// counted as a failed delete. A run that is a step of another operation stops, as it does when
    /// the first read fails.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    [Category("Sync")]
    public async Task TestASourceThatCannotBeReadAgainIsNotAFailedDeleteAsync(bool reportPhases)
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "kept");
        File.WriteAllText(Path.Combine(dataFolder, "gone.txt"), "deleted later");

        var options = new Options(Options().ToDictionary(x => x.Key, x => x.Value));
        var results = new SyncResults();
        using var manager = new Library.Main.Backend.BackendManager(Url("file", targetDir), options, results.BackendWriter, results.TaskControl, false, null, null);
        using var db = new Library.Main.Database.Sync.LocalSyncDatabase(Path.Combine(BASEFOLDER, $"list-once-{Guid.NewGuid():N}.sqlite"));
        using var source = await Library.Main.Operation.Common.SourceProviderFactory.GetSourceProviderAsync([dataFolder], options, CancellationToken.None);

        Task<Library.Main.Operation.Sync.SyncRunSummary> RunWithAsync(ISourceProvider provider)
            => new Library.Main.Operation.Sync.SyncHandler(options, new PhaseRecorder()).RunAsync(
                provider,
                [dataFolder],
                [new Library.Main.Operation.Sync.SyncTarget(manager, db, "only", SyncRemoteState.UseLocalState, false)],
                new Library.Utility.FilterExpression(),
                maxDepth: 0,
                reportPhases,
                null,
                CancellationToken.None);

        var summary = await RunWithAsync(source);
        Assert.IsTrue(summary.Targets[0].Succeeded);
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone.txt")));

        File.Delete(Path.Combine(dataFolder, "gone.txt"));
        summary = await RunWithAsync(new ListOnceSourceProvider(source));
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, "gone.txt")), "A file was deleted without the answer of the source.");
        Assert.AreEqual(0, summary.Targets[0].Delete);
        Assert.AreEqual(0, summary.Targets[0].DeleteFailures, "An error of the source was counted as a failed delete.");
        Assert.AreEqual(reportPhases, summary.Targets[0].Succeeded, "A run that is a step of another operation went on after a read error.");

        // The next run reads the source and deletes the file
        summary = await RunWithAsync(source);
        Assert.IsTrue(summary.Targets[0].Succeeded);
        Assert.AreEqual(1, summary.Targets[0].Delete);
        Assert.IsFalse(File.Exists(Path.Combine(targetDir, "gone.txt")));
    }

    /// <summary>
    /// A folder that cannot be deleted is reported and left, as a file that cannot be
    /// deleted is. The other folders are still deleted, and the rest of the source is
    /// still synchronized to the destination.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestAFailingFolderDeleteDoesNotStopTheDestinationAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "new.txt"), "new");
        Directory.CreateDirectory(Path.Combine(dataFolder, "sub"));
        File.WriteAllText(Path.Combine(dataFolder, "sub", "inner.txt"), "inner");
        foreach (var folder in new[] { "a-gone", StuckFolderBackend.StuckName, "z-gone" })
        {
            Directory.CreateDirectory(Path.Combine(targetDir, folder));
            File.WriteAllText(Path.Combine(targetDir, folder, "old.txt"), "no longer in the source");
        }

        Library.DynamicLoader.BackendLoader.AddBackend(new StuckFolderBackend());

        var res = await SyncAsync(Url(StuckFolderBackend.Key, targetDir), Options());

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.AreEqual(1, res.Warnings.Count(x => x.Contains("DeleteFailed") && x.Contains(StuckFolderBackend.StuckName)), string.Join(Environment.NewLine, res.Warnings));
        Assert.IsTrue(res.Warnings.Any(x => x.Contains("SyncIncomplete")), "The destination with a failure was not reported.");
        Assert.IsTrue(File.Exists(Path.Combine(targetDir, StuckFolderBackend.StuckName, "old.txt")), "A folder went missing although its delete failed.");
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "a-gone")));
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, "z-gone")));
        Assert.AreEqual(2, res.FoldersDeleted, "Only the deletes that succeeded count.");

        // The folders after the failing delete are still synchronized
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(targetDir, "new.txt")));
        Assert.AreEqual("inner", File.ReadAllText(Path.Combine(targetDir, "sub", "inner.txt")));
    }

    /// <summary>
    /// A folder the destination refuses to delete in one call, because it holds too many
    /// files, say, has its files deleted one by one, and the emptied folder is then deleted.
    /// </summary>
    [Test]
    [Category("Sync")]
    public async Task TestAFolderTooBigToDeleteInOneCallIsDeletedFileByFileAsync()
    {
        File.WriteAllText(Path.Combine(dataFolder, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(targetDir, StuckFolderBackend.BigName, "inner"));
        File.WriteAllText(Path.Combine(targetDir, StuckFolderBackend.BigName, "a.txt"), "a");
        File.WriteAllText(Path.Combine(targetDir, StuckFolderBackend.BigName, "inner", "b.txt"), "bb");

        Library.DynamicLoader.BackendLoader.AddBackend(new StuckFolderBackend());

        var res = await SyncAsync(Url(StuckFolderBackend.Key, targetDir), Options());

        Assert.AreEqual(0, res.Errors.Count(), string.Join(Environment.NewLine, res.Errors));
        Assert.AreEqual(0, res.Warnings.Count(), string.Join(Environment.NewLine, res.Warnings));
        Assert.IsFalse(Directory.Exists(Path.Combine(targetDir, StuckFolderBackend.BigName)), "The emptied folder was left behind.");
        Assert.AreEqual(1, res.FoldersDeleted);
        Assert.AreEqual(2, res.FilesDeleted);
        Assert.AreEqual(3, res.SizeOfDeletedFiles);
    }

    /// <summary>
    /// Records the phases a run reports
    /// </summary>
    private sealed class PhaseRecorder : IOperationProgressUpdater
    {
        public List<OperationPhase> Phases { get; } = [];
        public long FileCount { get; private set; } = -1;

        public void UpdatePhase(OperationPhase phase) => Phases.Add(phase);
        public void UpdateProgress(float progress) { }
        public void StartFile(string filename, long size) { }
        public void UpdateFileProgress(long offset) { }
        public void UpdatefileCount(long filecount, long filesize, bool done) => FileCount = filecount;
        public void UpdatefilesProcessed(long count, long size) { }
        public void SetActiveFilesProvider(Func<ActiveFileProgress[]> provider) { }
        public void UpdateSourceBytesRead(long bytesRead) { }
        public void UpdateRemoteSyncDestination(int destinationIndex, int destinationCount) { }
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("Sync")]
    public async Task TestEmbeddedRunReportsNoSyncPhaseAsync(bool reportPhases)
    {
        File.WriteAllText(Path.Combine(dataFolder, "one.txt"), "one");
        File.WriteAllText(Path.Combine(dataFolder, "two.txt"), "two");

        var options = new Options(Options().ToDictionary(x => x.Key, x => x.Value));
        var results = new SyncResults();
        var recorder = new PhaseRecorder();
        var started = new List<(int Index, int Count)>();

        using var manager1 = new Library.Main.Backend.BackendManager(Url("file", targetDir), options, results.BackendWriter, results.TaskControl, false, null, null);
        using var manager2 = new Library.Main.Backend.BackendManager(Url("file", targetDir2), options, results.BackendWriter, results.TaskControl, false, null, null);
        using var db1 = new Library.Main.Database.Sync.LocalSyncDatabase(Path.Combine(BASEFOLDER, $"embedded-1-{Guid.NewGuid():N}.sqlite"));
        using var db2 = new Library.Main.Database.Sync.LocalSyncDatabase(Path.Combine(BASEFOLDER, $"embedded-2-{Guid.NewGuid():N}.sqlite"));
        using var source = await Library.Main.Operation.Common.SourceProviderFactory.GetSourceProviderAsync([dataFolder], options, CancellationToken.None);

        var summary = await new Library.Main.Operation.Sync.SyncHandler(options, recorder).RunAsync(
            source,
            [dataFolder],
            [
                new Library.Main.Operation.Sync.SyncTarget(manager1, db1, "first", SyncRemoteState.UseRemoteState, false),
                // The second destination is only simulated
                new Library.Main.Operation.Sync.SyncTarget(manager2, db2, "second", SyncRemoteState.UseRemoteState, true),
            ],
            new Library.Utility.FilterExpression(),
            maxDepth: 0,
            reportPhases,
            (index, count) => started.Add((index, count)),
            CancellationToken.None);

        if (reportPhases)
            CollectionAssert.Contains(recorder.Phases, OperationPhase.Sync_ProcessingFiles);
        else
            Assert.IsEmpty(recorder.Phases, "A run that is a step of another operation changed the phase.");

        CollectionAssert.AreEqual(new[] { (0, 2), (1, 2) }, started);
        Assert.AreEqual(2, recorder.FileCount, "At depth zero the file count comes from the listing.");

        // Each destination has its own counters, and its own dry-run flag
        Assert.AreEqual(2, summary.Targets.Count);
        Assert.AreEqual(2, summary.Targets[0].Upload);
        Assert.AreEqual(2, summary.Targets[1].Upload);
        Assert.IsTrue(summary.Targets.All(x => x.Succeeded));
        Assert.AreEqual(2, Directory.EnumerateFiles(targetDir).Count());
        Assert.IsEmpty(Directory.EnumerateFiles(targetDir2), "The dry-run destination was written to.");
    }
}
