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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using IndexVolumeWriter = Duplicati.Library.Main.Volumes.IndexVolumeWriter;
using IRemoteVolume = Duplicati.Library.Main.Database.IRemoteVolume;
using VolumeWriterBase = Duplicati.Library.Main.Volumes.VolumeWriterBase;
using InterfaceFileEntry = Duplicati.Library.Interface.IFileEntry;
using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace Duplicati.UnitTest
{
    [TestFixture]
    public class SetLocksHandlerTests : BasicSetupHelper
    {
        private sealed class FakeLockingBackendManager : IBackendManager
        {
            private readonly bool m_failFirstLock;
            private bool m_hasFailed;

            public FakeLockingBackendManager(bool failFirstLock = false)
            {
                m_failFirstLock = failFirstLock;
            }

            public List<(string Name, DateTime UntilUtc)> LockedVolumes { get; } = new();

            public bool WaitedForEmpty { get; private set; }

            public Task<bool> SupportsObjectLockingAsync(CancellationToken cancelToken) => Task.FromResult(true);
            public Task<bool> SupportsHardLinksAsync(CancellationToken cancelToken) => Task.FromResult(false);
            public Task<bool> SupportsFolderDeleteAsync(CancellationToken cancelToken) => Task.FromResult(false);
            public Task<TempFile> GetFileUnencryptedWithPathAsync(string remotename, CancellationToken cancelToken) => throw new NotSupportedException();
            public Task CreateHardLinkAsync(string existingPath, string targetPath, CancellationToken cancelToken) => throw new NotSupportedException();
            public Task DeleteFolderRecursiveAsync(string path, CancellationToken cancelToken) => throw new NotSupportedException();

            public Task SetObjectLockUntilAsync(string remotename, DateTime lockUntilUtc, CancellationToken cancelToken)
            {
                LockedVolumes.Add((remotename, lockUntilUtc));

                if (m_failFirstLock && !m_hasFailed)
                {
                    m_hasFailed = true;
                    throw new InvalidOperationException("Simulated lock failure");
                }

                return Task.CompletedTask;
            }

            public Task<DateTime?> GetObjectLockUntilAsync(string remotename, CancellationToken cancelToken)
                => Task.FromResult<DateTime?>(LockedVolumes.FirstOrDefault(x => x.Name == remotename).UntilUtc);

            public Task WaitForEmptyAsync(CancellationToken cancellationToken)
            {
                WaitedForEmpty = true;
                return Task.CompletedTask;
            }

            public Task WaitForEmptyAsync(IBackendManagerDatabase database, CancellationToken cancellationToken) => WaitForEmptyAsync(cancellationToken);

            public void Dispose() { }

            #region Unused interface members
            public Task PutAsync(VolumeWriterBase blockVolume, IndexVolumeWriter? indexVolume, Func<Task>? indexVolumeFinished, bool waitForComplete, Func<Task>? onDbUpdate, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task PutFileUnencryptedAsync(string remotename, TempFile tempFile, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task PutFileUnencryptedWithPathAsync(string remotename, TempFile tempFile, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task<IEnumerable<InterfaceFileEntry>> ListAsync(string? path, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task EnsureFolderAsync(string? path, CancellationToken cancelToken) => throw new NotImplementedException();
            public TempFile DecryptFile(TempFile volume, string volume_name, Options options, bool dispose) => throw new NotImplementedException();
            public Task DeleteAsync(string remotename, long size, bool waitForComplete, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task DeleteWithPathAsync(string remotename, long size, bool waitForComplete, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task<IQuotaInfo?> GetQuotaInfoAsync(CancellationToken cancelToken) => throw new NotImplementedException();
            public Task<(TempFile File, string Hash, long Size)> GetWithInfoAsync(string remotename, string? hash, long size, bool allowParityRepair, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task<TempFile> GetAsync(string remotename, string? hash, long size, bool allowParityRepair, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task<TempFile> GetDirectAsync(string remotename, string? hash, long size, bool allowParityRepair, CancellationToken cancelToken) => throw new NotImplementedException();
            public IAsyncEnumerable<(TempFile File, string Hash, long Size, string Name)> GetFilesOverlappedAsync(IEnumerable<IRemoteVolume> volumes, bool allowParityRepair, CancellationToken cancelToken) => throw new NotImplementedException();
            public IAsyncEnumerable<(TempFile File, string Name)> GetFilesOverlappedDirectAsync(IEnumerable<IRemoteVolume> volumes, bool allowParityRepair, CancellationToken cancelToken) => throw new NotImplementedException();
            public Task FlushPendingMessagesAsync(IBackendManagerDatabase database, CancellationToken cancellationToken) => Task.CompletedTask;
            public void UpdateThrottleValues(long maxUploadPrSecond, long maxDownloadPrSecond) => throw new NotImplementedException();
            #endregion
        }

        [SetUp]
        public void SetUp()
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "content");
        }

        [Test]
        [Category("LockHandler")]
        public async Task AppliesLocksForVolumesInFilesetAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions);
            using (var controller = new Controller("file://" + TARGETFOLDER, options, null))
            {
                await controller.BackupAsync([DATAFOLDER]);
            }

            var lockDbPath = Path.Combine(BASEFOLDER, $"locktest-{Guid.NewGuid():N}.sqlite");
            File.Copy(options["dbpath"]!, lockDbPath, true);

            await using var db = await LocalLockDatabase.CreateAsync(lockDbPath, null, CancellationToken.None).ConfigureAwait(false);

            var filesets = new List<KeyValuePair<long, DateTime>>();
            await foreach (var entry in db.FilesetTimesAsync(CancellationToken.None).ConfigureAwait(false))
                filesets.Add(entry);

            var targetFileset = filesets.Last();
            var expectedVolumes = new List<string>();
            await foreach ((var volume, _) in db.GetRemoteVolumesDependingOnFilesetsAsync(new[] { targetFileset.Key }, CancellationToken.None).ConfigureAwait(false))
                expectedVolumes.Add(volume);

            var lockingOptions = new Options(new Dictionary<string, string?>(options.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value))
            {
                ["dbpath"] = lockDbPath,
                ["remote-file-lock-duration"] = "1D",
            });

            var backend = new FakeLockingBackendManager();
            var handler = new SetLocksHandler(lockingOptions, new SetLockResults(), new[] { targetFileset.Value });

            await handler.RunAsync(backend, db).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(expectedVolumes, backend.LockedVolumes.Select(x => x.Name));
            ClassicAssert.True(backend.WaitedForEmpty);
        }

        /// <summary>
        /// The files cannot be restored without the blocklists, so a volume that only has blocklists must be locked as well.
        /// </summary>
        [Test]
        [Category("LockHandler")]
        public async Task FindsVolumesThatOnlyHaveBlocklistsAsync()
        {
            const string blocklistVolume = "duplicati-bblocklists.dblock.zip";
            var options = new Dictionary<string, string?>(TestOptions) { ["blocksize"] = "1kb" };
            var data = new byte[10 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, "large.bin"), data);
            using (var controller = new Controller("file://" + TARGETFOLDER, options, null))
                await controller.BackupAsync([DATAFOLDER]);

            // Which blocks share a volume depends on timing, so the blocklists are moved to a volume of their own
            await using (var connection = await SQLiteLoader.LoadConnectionAsync(options["dbpath"]!))
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = $@"
                    INSERT INTO ""Remotevolume"" (""OperationID"", ""Name"", ""Type"", ""State"", ""VerificationCount"", ""DeleteGraceTime"", ""ArchiveTime"", ""LockExpirationTime"")
                    VALUES (1, '{blocklistVolume}', 'Blocks', 'Verified', 0, 0, 0, 0);
                    UPDATE ""Block""
                    SET ""VolumeID"" = last_insert_rowid()
                    WHERE ""Hash"" IN (SELECT ""Hash"" FROM ""BlocklistHash"");";
                Assert.That(await cmd.ExecuteNonQueryAsync(), Is.GreaterThan(1));
            }

            await using var db = await LocalLockDatabase.CreateAsync(options["dbpath"]!, null, CancellationToken.None).ConfigureAwait(false);
            var filesets = new List<long>();
            await foreach (var entry in db.FilesetTimesAsync(CancellationToken.None).ConfigureAwait(false))
                filesets.Add(entry.Key);

            var volumes = new List<string>();
            await foreach (var (volume, _) in db.GetRemoteVolumesDependingOnFilesetsAsync(filesets, CancellationToken.None).ConfigureAwait(false))
                volumes.Add(volume);

            Assert.That(volumes, Does.Contain(blocklistVolume));
        }

        /// <summary>
        /// A version or a time that matches no fileset must lock nothing, not every fileset.
        /// </summary>
        [Test]
        [Category("LockHandler")]
        public async Task DoesNotLockAnythingForASelectionThatMatchesNothingAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions);
            using (var controller = new Controller("file://" + TARGETFOLDER, options, null))
            {
                await controller.BackupAsync([DATAFOLDER]);
            }

            var lockDbPath = Path.Combine(BASEFOLDER, $"locktest-{Guid.NewGuid():N}.sqlite");
            File.Copy(options["dbpath"]!, lockDbPath, true);

            await using var db = await LocalLockDatabase.CreateAsync(lockDbPath, null, CancellationToken.None).ConfigureAwait(false);

            var filesets = new List<KeyValuePair<long, DateTime>>();
            await foreach (var entry in db.FilesetTimesAsync(CancellationToken.None).ConfigureAwait(false))
                filesets.Add(entry);

            var baseOptions = new Dictionary<string, string?>(options.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value))
            {
                ["dbpath"] = lockDbPath,
                ["remote-file-lock-duration"] = "1D",
            };

            // Only version 0 exists
            var backend = new FakeLockingBackendManager();
            var handler = new SetLocksHandler(new Options(new Dictionary<string, string?>(baseOptions) { ["version"] = "99" }), new SetLockResults());
            var ex = Assert.ThrowsAsync<UserInformationException>(async () => await handler.RunAsync(backend, db).ConfigureAwait(false), "A version that does not exist should not lock anything");
            ClassicAssert.AreEqual("NoVersionForLockOperation", ex?.HelpID);
            ClassicAssert.IsEmpty(backend.LockedVolumes);

            // No fileset is at or before a day before the only backup
            var before = Library.Utility.Utility.SerializeDateTime(filesets.Min(x => x.Value).AddDays(-1).ToUniversalTime());
            backend = new FakeLockingBackendManager();
            handler = new SetLocksHandler(new Options(new Dictionary<string, string?>(baseOptions) { ["time"] = before }), new SetLockResults());
            ex = Assert.ThrowsAsync<UserInformationException>(async () => await handler.RunAsync(backend, db).ConfigureAwait(false), "A time before every backup should not lock anything");
            ClassicAssert.AreEqual("NoVersionForLockOperation", ex?.HelpID);
            ClassicAssert.IsEmpty(backend.LockedVolumes);
        }

        [Test]
        [Category("LockHandler")]
        public async Task ContinuesWhenLockingFailsAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions);
            using (var controller = new Controller("file://" + TARGETFOLDER, options, null))
            {
                await controller.BackupAsync([DATAFOLDER]);
            }

            var lockDbPath = Path.Combine(BASEFOLDER, $"locktest-{Guid.NewGuid():N}.sqlite");
            File.Copy(options["dbpath"]!, lockDbPath, true);

            await using var db = await LocalLockDatabase.CreateAsync(lockDbPath, null, CancellationToken.None).ConfigureAwait(false);

            var filesets = new List<KeyValuePair<long, DateTime>>();
            await foreach (var entry in db.FilesetTimesAsync(CancellationToken.None).ConfigureAwait(false))
                filesets.Add(entry);

            var latestFileset = filesets.Last();
            var expectedVolumes = new List<string>();
            await foreach ((var volume, _) in db.GetRemoteVolumesDependingOnFilesetsAsync(new[] { latestFileset.Key }, CancellationToken.None).ConfigureAwait(false))
                expectedVolumes.Add(volume);

            var lockingOptions = new Options(new Dictionary<string, string?>(options.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value))
            {
                ["dbpath"] = lockDbPath,
                ["remote-file-lock-duration"] = "1D",
            });

            var backend = new FakeLockingBackendManager(failFirstLock: true);
            var handler = new SetLocksHandler(lockingOptions, new SetLockResults(), new[] { latestFileset.Value });

            Assert.DoesNotThrowAsync(() => handler.RunAsync(backend, db));
            CollectionAssert.AreEquivalent(expectedVolumes, backend.LockedVolumes.Select(x => x.Name));
            ClassicAssert.True(backend.WaitedForEmpty);
        }

        /// <summary>
        /// The handler resolves each supplied version time exactly and skips the ones that
        /// match nothing. A time that matches no fileset must therefore lock nothing - not
        /// the volumes of the newest fileset.
        /// </summary>
        [Test]
        [Category("LockHandler")]
        public async Task DoesNotLockAnythingForAVersionThatMatchesNoFilesetAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions);
            using (var controller = new Controller("file://" + TARGETFOLDER, options, null))
            {
                await controller.BackupAsync([DATAFOLDER]);
            }

            var lockDbPath = Path.Combine(BASEFOLDER, $"locktest-{Guid.NewGuid():N}.sqlite");
            File.Copy(options["dbpath"]!, lockDbPath, true);

            await using var db = await LocalLockDatabase.CreateAsync(lockDbPath, null, CancellationToken.None).ConfigureAwait(false);

            var filesets = new List<KeyValuePair<long, DateTime>>();
            await foreach (var entry in db.FilesetTimesAsync(CancellationToken.None).ConfigureAwait(false))
                filesets.Add(entry);

            var lockingOptions = new Options(new Dictionary<string, string?>(options.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value))
            {
                ["dbpath"] = lockDbPath,
                ["remote-file-lock-duration"] = "1D",
            });

            var backend = new FakeLockingBackendManager();
            // A day before the only fileset there is no version to lock
            var handler = new SetLocksHandler(lockingOptions, new SetLockResults(), new[] { filesets.Last().Value.AddDays(-1) });

            var error = Assert.ThrowsAsync<UserInformationException>(() => handler.RunAsync(backend, db));
            Assert.That(error!.HelpID, Is.EqualTo("NoVersionForLockOperation"));
            Assert.That(backend.LockedVolumes, Is.Empty, "A version time that matches no fileset must not lock the newest fileset's volumes.");
        }

        /// <summary>
        /// Tests that GetRemoteVolumesDependingOnFilesets works correctly with a large number of fileset IDs
        /// that triggers the temporary table code path (when count > CHUNK_SIZE = 128).
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task GetRemoteVolumesDependingOnFilesets_WithLargeInput_UsesTemporaryTable_Async()
        {
            using var dbfile = new TempFile();
            using var db = await SQLiteLoader.LoadConnectionAsync(dbfile);

            // Use DatabaseUpgrader to create the schema from embedded resources
            DatabaseUpgrader.UpgradeDatabase(db, dbfile, typeof(DatabaseSchemaMarker));

            using var cmd = db.CreateCommand();

            // Insert an operation record (required for LocalDatabase initialization)
            cmd.CommandText = @"INSERT INTO ""Operation"" (""Description"", ""Timestamp"") VALUES ('Test', 0)";
            await cmd.ExecuteNonQueryAsync();

            // Create 150 fileset IDs (exceeds CHUNK_SIZE of 128) to trigger temporary table path
            var filesetIds = new List<long>();
            for (int i = 0; i < 150; i++)
            {
                // Insert a remote volume for each fileset
                cmd.CommandText = $@"
                    INSERT INTO ""Remotevolume"" (""ID"", ""OperationID"", ""Name"", ""Type"", ""State"", ""VerificationCount"", ""DeleteGraceTime"", ""ArchiveTime"", ""LockExpirationTime"")
                    VALUES ({i + 1}, 1, 'volume-{i}.zip', 'Files', 'Verified', 0, 0, 0, 0)";
                await cmd.ExecuteNonQueryAsync();

                // Insert a fileset referencing this volume
                cmd.CommandText = $@"
                    INSERT INTO ""Fileset"" (""ID"", ""OperationID"", ""VolumeID"", ""IsFullBackup"", ""Timestamp"")
                    VALUES ({i + 1}, 1, {i + 1}, 1, {i})";
                await cmd.ExecuteNonQueryAsync();

                filesetIds.Add(i + 1);
            }

            // Close the connection so LocalDatabase can open it
            await db.CloseAsync();

            // Create LocalDatabase instance
            await using var localDb = await LocalDatabase.CreateLocalDatabaseAsync(
                dbfile,
                "TestOperation",
                true,
                null,
                CancellationToken.None
            );

            // Act: Call GetRemoteVolumesDependingOnFilesets with 150 fileset IDs
            // This should trigger the temporary table code path
            var volumes = new List<string>();
            await foreach ((var volume, _) in localDb.GetRemoteVolumesDependingOnFilesetsAsync(filesetIds, CancellationToken.None).ConfigureAwait(false))
                volumes.Add(volume);

            // Assert: Should return all 150 volumes
            Assert.That(volumes.Count, Is.EqualTo(150));
            for (int i = 0; i < 150; i++)
                Assert.That(volumes, Does.Contain($"volume-{i}.zip"));
        }
    }
}
