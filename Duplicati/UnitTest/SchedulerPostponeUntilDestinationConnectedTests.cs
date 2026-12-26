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
/// Postponing a scheduled run until the drive that holds its destination is connected,
/// instead of letting the run fail (#996)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerPostponeUntilDestinationConnectedTests
{
    private const string DriveE = "file:///drive-e/backup";
    private const string DriveF = "file:///drive-f/backup";
    private const string Remote = "s3://bucket/backup";

    private string _folder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that records the tasks the scheduler adds. No task stays queued, as if each run had finished.
    /// </summary>
    private sealed class RecordingQueueRunnerService : IQueueRunnerService
    {
        public ConcurrentQueue<IQueuedTask> Added { get; } = new();

        public string?[] AddedIds => Added.Select(x => x.BackupID).ToArray();

        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => [];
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
    /// Destinations that are connected or not, and that count how often each is checked
    /// </summary>
    private sealed class FakeDestinations
    {
        private readonly ConcurrentDictionary<string, int> _checks = new();
        public volatile bool Connected;

        public bool IsAvailable(string url, IReadOnlyDictionary<string, string?> options)
        {
            _checks.AddOrUpdate(url, 1, (_, n) => n + 1);
            return Connected;
        }

        public int Checks(string url) => _checks.TryGetValue(url, out var n) ? n : 0;
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-postpone-destination-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_folder);

        var databasePath = Path.Combine(_folder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _folder, () => { });
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Dispose();
        try
        {
            Directory.Delete(_folder, true);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    /// <summary>
    /// Saves a backup with a daily schedule that is due
    /// </summary>
    private (Backup Backup, Schedule Schedule) SaveDueBackup(string name, string targetUrl, bool postpone, bool runWhenConnected = false)
    {
        var settings = new List<ISetting> { new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty } };
        if (postpone)
            settings.Add(new Setting { Name = "--" + Scheduler.POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION, Value = "true", Filter = string.Empty });
        if (runWhenConnected)
            settings.Add(new Setting { Name = "--" + Scheduler.RUN_WHEN_DESTINATION_CONNECTED_OPTION, Value = "true", Filter = string.Empty });

        var backup = new Backup
        {
            Name = name,
            Description = "",
            Tags = [],
            TargetURL = targetUrl,
            Sources = ["Mock Source"],
            Settings = settings.ToArray(),
            Filters = [],
            Metadata = new Dictionary<string, string>(),
        };
        var schedule = new Schedule
        {
            Tags = [],
            Time = DateTime.UtcNow.AddHours(-1),
            Repeat = "1D",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, schedule);
        return (backup, schedule);
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            Thread.Sleep(10);
        Assert.That(condition(), Is.True, message);
    }

    [Test]
    public void AScheduledRunWaitsForItsDestinationOnlyWithTheOption()
    {
        var (postponed, _) = SaveDueBackup("postponed", DriveE, postpone: true);
        var (failsAsBefore, _) = SaveDueBackup("fails as before", DriveF, postpone: false);
        var (remote, _) = SaveDueBackup("remote", Remote, postpone: true);

        var destinations = new FakeDestinations();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: destinations.IsAvailable);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => destinations.Checks(DriveE) > 0 && queue.Added.Count >= 2, "the scheduler should handle every due backup");
            Assert.That(queue.AddedIds, Is.EquivalentTo(new[] { failsAsBefore.ID, remote.ID }),
                "without the option, and for a destination that is not a local folder, the run starts as before");

            destinations.Connected = true;
            scheduler.Reschedule();
            WaitFor(() => queue.Added.Count >= 3, "the postponed run should start once the destination is connected");
        }
        finally
        {
            // Terminating waits for the scheduler pass to finish, so every task it queues is recorded
            scheduler.Terminate(true);
        }

        Assert.That(queue.AddedIds.Skip(2), Is.EqualTo(new[] { postponed.ID }), "the postponed backup runs once");
    }

    [Test]
    public void AConnectedDestinationRunsAtOnce()
    {
        var (backup, _) = SaveDueBackup("connected", DriveE, postpone: true);

        var destinations = new FakeDestinations { Connected = true };
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: destinations.IsAvailable);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => !queue.Added.IsEmpty, "the run should start at once");
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(queue.AddedIds, Is.EqualTo(new[] { backup.ID }));
    }

    /// <summary>
    /// With both options, connecting the drive runs the backup once, whichever of the two notices the connection first
    /// </summary>
    [Test]
    public void APostponedRunIsNotRunAgainByRunWhenDestinationConnected([Values(true, false)] bool watcherFirst)
    {
        var (backup, _) = SaveDueBackup("both options", DriveE, postpone: true, runWhenConnected: true);

        var destinations = new FakeDestinations();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: destinations.IsAvailable);
        try
        {
            // The first pass checks the destination for --run-when-destination-connected, then postpones the scheduled run
            scheduler.Reschedule();
            WaitFor(() => destinations.Checks(DriveE) >= 2, "the destination should be checked by both options");
        }
        finally
        {
            scheduler.Terminate(true);
        }
        Assert.That(queue.Added, Is.Empty, "nothing runs while the destination is not connected");

        // The scheduler thread has stopped, so the two checks are called here in a set order
        destinations.Connected = true;
        if (watcherFirst)
        {
            scheduler.QueueRunsOnConnectedDestinations();
            scheduler.QueueRunsPostponedUntilConnected();
        }
        else
        {
            scheduler.QueueRunsPostponedUntilConnected();
            scheduler.QueueRunsOnConnectedDestinations();
        }
        scheduler.QueueRunsOnConnectedDestinations();
        scheduler.QueueRunsPostponedUntilConnected();

        Assert.That(queue.AddedIds, Is.EqualTo(new[] { backup.ID }), "connecting the drive runs the backup once");
    }

    [Test]
    public void APostponedRunIsDroppedWhenTheBackupIsDisabledMeanwhile()
    {
        var (disabled, disabledSchedule) = SaveDueBackup("disabled meanwhile", DriveE, postpone: true);
        var (sentinel, _) = SaveDueBackup("sentinel", DriveF, postpone: true);

        var destinations = new FakeDestinations();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: destinations.IsAvailable);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => destinations.Checks(DriveE) > 0 && destinations.Checks(DriveF) > 0, "both runs should be postponed");
        }
        finally
        {
            scheduler.Terminate(true);
        }
        Assert.That(queue.Added, Is.Empty, "nothing runs while the destinations are not connected");

        // The scheduler thread has stopped, so it cannot read the backup as enabled just before it is
        // disabled and then find the destination connected
        var edited = (Backup)(_connection.GetBackup(disabled.ID!) ?? throw new Exception("Backup not found"));
        edited.Enabled = false;
        // Passing the schedule keeps it, as saving a backup without one removes its schedule
        _connection.AddOrUpdateBackupAndSchedule(edited, disabledSchedule);

        destinations.Connected = true;
        scheduler.QueueRunsPostponedUntilConnected();

        Assert.That(queue.AddedIds, Is.EqualTo(new[] { sentinel.ID }), "a backup disabled while it waited does not run");
    }

    [Test]
    public void TheOptionIsNotPassedToTheBackup()
    {
        var options = new Dictionary<string, string?> { [Scheduler.POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION] = "true" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }
}
