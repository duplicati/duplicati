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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the scheduler postpones a scheduled backup with --postpone-while-offline while the
/// computer has no network connection, and runs it once the computer is connected again (#5553)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerOfflineTests
{
    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that records the tasks the scheduler adds
    /// </summary>
    private sealed class RecordingQueueRunnerService : IQueueRunnerService
    {
        public ConcurrentQueue<IQueuedTask> Added { get; } = new();
        public ConcurrentQueue<IQueuedTask> Pending { get; } = new();

        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => Pending.ToList();
        public bool GetIsActive() => false;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => AddTask(task, false);
        public long AddTask(IQueuedTask task, bool skipQueue)
        {
            Added.Enqueue(task);
            return Added.Count;
        }
        public void Terminate(bool wait) { }
        public void Resume() { }
        public void Pause() { }
        public IList<Tuple<long, string?>> GetQueueWithIds() => new List<Tuple<long, string?>>();
        public void CancelCurrentTaskLockWait(long taskID) { }
        public Task<IList<IQueuedTask>> RemoveWaitingTasksAsync() => Task.FromResult<IList<IQueuedTask>>([]);
        public Task<bool> RemoveWaitingTaskAsync(long taskId) => Task.FromResult(false);
        public bool MoveWaitingTask(long taskId, int position) => false;
        public Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task) => Task.FromResult<IBasicResults?>(null);
    }

    /// <summary>
    /// A switchable network state that counts how often it is read
    /// </summary>
    private sealed class FakeNetwork
    {
        private int _reads;
        private int _state = 1;
        public int Reads => Volatile.Read(ref _reads);

        /// <summary>
        /// True if offline, false if connected, null if not known
        /// </summary>
        public bool? Offline
        {
            get => Volatile.Read(ref _state) switch { 1 => true, 0 => false, _ => null };
            set => Volatile.Write(ref _state, value switch { true => 1, false => 0, null => -1 });
        }

        public bool? Get()
        {
            var offline = Offline;
            Interlocked.Increment(ref _reads);
            return offline;
        }
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-offline-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Dispose();
        try
        {
            if (Directory.Exists(_tempDataFolder))
                Directory.Delete(_tempDataFolder, true);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    /// <summary>
    /// Saves a backup with a daily schedule that is due
    /// </summary>
    private Backup SaveBackup(string name, bool postpone, string targetUrl = "ssh://example.invalid/backups", bool postponeOnMetered = false)
    {
        var settings = new List<ISetting>
        {
            new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty },
        };
        if (postpone)
            settings.Add(new Setting { Name = "--" + Scheduler.POSTPONE_WHILE_OFFLINE_OPTION, Value = "true", Filter = string.Empty });
        if (postponeOnMetered)
            settings.Add(new Setting { Name = "--" + Scheduler.POSTPONE_ON_METERED_CONNECTION_OPTION, Value = "true", Filter = string.Empty });

        var backup = new Backup
        {
            Name = name,
            Description = "Offline test",
            Tags = Array.Empty<string>(),
            TargetURL = targetUrl,
            Sources = new[] { "Mock Source" },
            Settings = settings.ToArray(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>(),
        };
        var schedule = new Schedule
        {
            Tags = Array.Empty<string>(),
            Time = DateTime.UtcNow.AddHours(-1),
            Repeat = "1D",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, schedule);
        return backup;
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            Thread.Sleep(10);
        Assert.That(condition(), Is.True, message);
    }

    [Test]
    public void APostponedBackupRunsOnceTheComputerIsOnline()
    {
        var postponed = SaveBackup("postponed", postpone: true);
        var notPostponed = SaveBackup("not postponed", postpone: false);
        var queue = new RecordingQueueRunnerService();
        var network = new FakeNetwork { Offline = true };

        // The metered check answers "not metered", so only the offline check can hold the backup back
        var scheduler = new Scheduler(_connection, queue, isMeteredConnection: () => false, isOffline: network.Get);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => network.Reads >= 1 && queue.Added.Count >= 1, "The scheduler should read the network state of a due backup.");

            // A few more passes while offline
            var reads = network.Reads;
            scheduler.Reschedule();
            WaitFor(() => network.Reads > reads, "The scheduler should check the network state again.");
            Assert.That(queue.Added.Count, Is.EqualTo(1), "No postponed backup should run while offline.");

            network.Offline = false;
            scheduler.Reschedule();
            WaitFor(() => queue.Added.Count >= 2, "The postponed backup should run once the computer is online.");
        }
        finally
        {
            // Terminating waits for the scheduler pass to finish, so every task it queues is recorded
            scheduler.Terminate(true);
        }

        Assert.That(queue.Added.Select(x => x.BackupID), Is.EqualTo(new[] { notPostponed.ID, postponed.ID }),
            "Only the backup with the option should wait, and it should run once after the computer is online.");
    }

    [Test]
    public void ABackupWithBothOptionsWaitsForTheMeteredConnectionAfterComingOnline()
    {
        var backup = SaveBackup("both options", postpone: true, postponeOnMetered: true);

        var queue = new RecordingQueueRunnerService();
        var network = new FakeNetwork { Offline = true };
        var metered = new FakeNetwork { Offline = true };

        var scheduler = new Scheduler(_connection, queue, isMeteredConnection: metered.Get, isOffline: network.Get);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => network.Reads >= 1, "The scheduler should read the network state of a due backup.");

            // Online again, but the connection is metered
            network.Offline = false;
            var reads = metered.Reads;
            scheduler.Reschedule();
            WaitFor(() => metered.Reads > reads, "The scheduler should check whether the connection is metered when the computer is online.");
            reads = metered.Reads;
            scheduler.Reschedule();
            WaitFor(() => metered.Reads > reads, "The scheduler should keep checking the metered connection.");
            Assert.That(queue.Added, Is.Empty, "The backup should keep waiting while the connection is metered.");

            metered.Offline = false;
            scheduler.Reschedule();
            WaitFor(() => queue.Added.Count >= 1, "The backup should run once the connection is not metered.");
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(queue.Added.Select(x => x.BackupID), Is.EqualTo(new[] { backup.ID }), "The backup should run once.");
    }

    [TestCase(null, "ssh://example.invalid/backups", TestName = "ABackupRunsWhenTheNetworkStateIsNotKnown")]
    [TestCase(false, "ssh://example.invalid/backups", TestName = "ABackupRunsWhenTheComputerIsOnline")]
    [TestCase(true, "file:///mock_local_target", TestName = "ABackupToALocalFolderIsNotPostponedWhileOffline")]
    public void ABackupThatIsNotPostponedRunsAtOnce(bool? offline, string targetUrl)
    {
        var backup = SaveBackup("runs", postpone: true, targetUrl: targetUrl);
        var queue = new RecordingQueueRunnerService();
        var network = new FakeNetwork { Offline = offline };

        var scheduler = new Scheduler(_connection, queue, isMeteredConnection: () => false, isOffline: network.Get);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => queue.Added.Count >= 1, "The backup should be queued when it is due.");
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(queue.Added.Select(x => x.BackupID), Is.EqualTo(new[] { backup.ID }));
    }

    [TestCase(10u, true)]
    [TestCase(20u, true)]
    [TestCase(30u, true)]
    [TestCase(40u, true)]
    [TestCase(50u, false)]
    [TestCase(60u, false)]
    [TestCase(70u, false)]
    [TestCase(0u, null)]
    public void NetworkManagerStatesAreRead(uint state, bool? offline)
    {
        Assert.That(MeteredConnection.Linux.IsOfflineState(state), Is.EqualTo(offline));
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(4, false)]
    [TestCase(0, null)]
    [TestCase(5, null)]
    public void WindowsLevelsAreRead(int level, bool? offline)
    {
        var hint = new MeteredConnection.Windows.ConnectivityHint { ConnectivityLevel = (MeteredConnection.Windows.LevelHint)level };
        Assert.That(MeteredConnection.Windows.IsOffline(hint), Is.EqualTo(offline));
    }

    [Test]
    public void TheOperatingSystemDoesNotReportOfflineWhileOnline()
    {
        // The test machines are online, as they fetch the code and the packages
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var offline = MeteredConnection.IsOffline();
        TestContext.Progress.WriteLine($"Offline: {(offline?.ToString() ?? "not known")}, in {watch.ElapsedMilliseconds} ms");
        Assert.That(offline, Is.Not.True);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public void TheOptionIsNotPassedToTheEngine()
    {
        var options = new Dictionary<string, string?> { [Scheduler.POSTPONE_WHILE_OFFLINE_OPTION] = "true" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }
}
