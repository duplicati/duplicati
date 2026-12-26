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
/// Tests that the scheduler postpones a scheduled backup with --postpone-on-metered-connection while the
/// connection is metered, and runs it once the connection is no longer metered (#1705)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerMeteredConnectionTests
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
    /// A switchable connection that counts how often it is read
    /// </summary>
    private sealed class FakeConnection
    {
        private int _reads;
        private int _state = 1;
        public int Reads => Volatile.Read(ref _reads);

        /// <summary>
        /// True if metered, false if not, null if not known
        /// </summary>
        public bool? Metered
        {
            get => Volatile.Read(ref _state) switch { 1 => true, 0 => false, _ => null };
            set => Volatile.Write(ref _state, value switch { true => 1, false => 0, null => -1 });
        }

        public bool? Get()
        {
            var metered = Metered;
            Interlocked.Increment(ref _reads);
            return metered;
        }
    }

    /// <summary>
    /// A queued task reported by the fake queue runner
    /// </summary>
    private sealed class QueuedBackup(string backupId) : IQueuedTask
    {
        public long TaskID => 1;
        public string? BackupID => backupId;
        public Duplicati.Server.Serialization.DuplicatiOperation Operation => Duplicati.Server.Serialization.DuplicatiOperation.BackupOrSync;
        public Func<Task>? OnStarting { get; set; }
        public Func<Exception?, Task>? OnFinished { get; set; }
        public DateTime? TaskStarted { get; set; }
        public DateTime? TaskFinished { get; set; }
        public int ThrottleShares { get; set; } = 1;
        public Task UpdateThrottleSpeedsAsync(string? uploadSpeed, string? downloadSpeed) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task AbortAsync() => Task.CompletedTask;
        public Task PauseAsync(bool alsoTransfers) => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-metered-test-{Guid.NewGuid()}");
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
    private Backup SaveBackup(string name, bool postpone, string targetUrl = "ssh://example.invalid/backups")
    {
        var settings = new List<ISetting>
        {
            new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty },
        };
        if (postpone)
            settings.Add(new Setting { Name = "--" + Scheduler.POSTPONE_ON_METERED_CONNECTION_OPTION, Value = "true", Filter = string.Empty });

        var backup = new Backup
        {
            Name = name,
            Description = "Metered connection test",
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

    /// <summary>
    /// Starts the scheduler with the connection as it is, waits until it has queued
    /// <paramref name="queuedAtOnce"/> backups and read the connection, runs
    /// <paramref name="whileMetered"/>, then makes the connection not metered and waits until
    /// <paramref name="queuedInAll"/> backups are queued
    /// </summary>
    private string?[] RunThenLeaveMeteredConnection(RecordingQueueRunnerService queue, FakeConnection connection, int queuedAtOnce, int queuedInAll, Action? whileMetered = null)
    {
        var scheduler = new Scheduler(_connection, queue, isMeteredConnection: connection.Get);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => connection.Reads >= 1 && queue.Added.Count >= queuedAtOnce, "The scheduler should read the connection of a due backup.");

            // A few more passes while the connection is metered
            var reads = connection.Reads;
            scheduler.Reschedule();
            WaitFor(() => connection.Reads > reads, "The scheduler should check the connection again.");
            Assert.That(queue.Added.Count, Is.EqualTo(queuedAtOnce), "No postponed backup should run while the connection is metered.");

            whileMetered?.Invoke();

            connection.Metered = false;
            scheduler.Reschedule();
            WaitFor(() => queue.Added.Count >= queuedInAll, "The postponed backup should run once the connection is not metered.");
        }
        finally
        {
            // Terminating waits for the scheduler pass to finish, so every task it queues is recorded
            scheduler.Terminate(true);
        }

        return queue.Added.Select(x => x.BackupID).ToArray();
    }

    [Test]
    public void APostponedBackupRunsOnceTheConnectionIsNotMetered()
    {
        var postponed = SaveBackup("postponed", postpone: true);
        var notPostponed = SaveBackup("not postponed", postpone: false);

        var queued = RunThenLeaveMeteredConnection(new RecordingQueueRunnerService(), new FakeConnection { Metered = true }, 1, 2);

        Assert.That(queued, Is.EqualTo(new[] { notPostponed.ID, postponed.ID }),
            "Only the backup with the option should wait, and it should run once after the connection is not metered.");
    }

    [Test]
    public void APostponedBackupRunsWithTheSettingsAtTheTimeOfTheRun()
    {
        var backup = SaveBackup("before edit", postpone: true);
        var queue = new RecordingQueueRunnerService();

        RunThenLeaveMeteredConnection(queue, new FakeConnection { Metered = true }, 0, 1, () =>
        {
            var edited = (Backup)(_connection.GetBackup(backup.ID!) ?? throw new Exception("Backup not found"));
            edited.Name = "after edit";
            var schedule = _connection.GetSchedule(_connection.GetScheduleIDsFromTags(["ID=" + backup.ID]).Single());
            _connection.AddOrUpdateBackupAndSchedule(edited, schedule);
        });

        var task = queue.Added.Single() as Duplicati.Server.Runner.IRunnerData;
        Assert.That(task?.Backup?.Name, Is.EqualTo("after edit"),
            "A backup edited while waiting for the connection should run with its current settings.");
    }

    [Test]
    public void APostponedBackupIsNotQueuedTwice()
    {
        var alreadyQueued = SaveBackup("already queued", postpone: true);
        var sentinel = SaveBackup("sentinel", postpone: true);
        var queue = new RecordingQueueRunnerService();

        var queued = RunThenLeaveMeteredConnection(queue, new FakeConnection { Metered = true }, 0, 1,
            () => queue.Pending.Enqueue(new QueuedBackup(alreadyQueued.ID!)));

        Assert.That(queued, Is.EqualTo(new[] { sentinel.ID }),
            "A postponed backup that is already in the queue should not be queued again.");
    }

    [TestCase(null, "ssh://example.invalid/backups", TestName = "ABackupRunsWhenTheConnectionIsNotKnown")]
    [TestCase(false, "ssh://example.invalid/backups", TestName = "ABackupRunsWhenTheConnectionIsNotMetered")]
    [TestCase(true, "file:///mock_local_target", TestName = "ABackupToALocalFolderIsNotPostponed")]
    public void ABackupThatIsNotPostponedRunsAtOnce(bool? metered, string targetUrl)
    {
        var backup = SaveBackup("runs", postpone: true, targetUrl: targetUrl);
        var queue = new RecordingQueueRunnerService();
        var connection = new FakeConnection { Metered = metered };

        var scheduler = new Scheduler(_connection, queue, isMeteredConnection: connection.Get);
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

    [TestCase(1u, true)]
    [TestCase(3u, true)]
    [TestCase(2u, false)]
    [TestCase(4u, false)]
    [TestCase(0u, null)]
    [TestCase(9u, null)]
    public void NetworkManagerValuesAreRead(uint value, bool? metered)
    {
        Assert.That(MeteredConnection.Linux.FromNetworkManager(value), Is.EqualTo(metered));
    }

    [TestCase(1, false, false, false)]
    [TestCase(2, false, false, true)]
    [TestCase(3, false, false, true)]
    [TestCase(1, true, false, true)]
    [TestCase(1, false, true, true)]
    [TestCase(0, false, false, null)]
    public void WindowsHintsAreRead(int cost, bool roaming, bool overDataLimit, bool? metered)
    {
        var hint = new MeteredConnection.Windows.ConnectivityHint { ConnectivityCost = (MeteredConnection.Windows.CostHint)cost, Roaming = roaming, OverDataLimit = overDataLimit };
        Assert.That(MeteredConnection.Windows.IsMetered(hint), Is.EqualTo(metered));
    }

    [Test]
    public void TheOperatingSystemAnswers()
    {
        // The answer depends on the network of the machine; this checks the call itself works
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var metered = MeteredConnection.IsMetered();
        TestContext.Progress.WriteLine($"Metered connection: {(metered?.ToString() ?? "not known")}, in {watch.ElapsedMilliseconds} ms");
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public void TheOptionIsNotPassedToTheEngine()
    {
        var options = new Dictionary<string, string?> { [Scheduler.POSTPONE_ON_METERED_CONNECTION_OPTION] = "true" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }
}
