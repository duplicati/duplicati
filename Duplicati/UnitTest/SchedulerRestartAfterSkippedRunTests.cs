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
using Duplicati.Library.Utility.Power;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that a scheduled run that was skipped, or that ran later, is not due again after the server
/// is restarted, and that a run that is still postponed is
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerRestartAfterSkippedRunTests
{
    private string _tempDataFolder = null!;
    private Connection _connection = null!;
    private Scheduler _scheduler = null!;
    private RecordingQueueRunnerService _queue = null!;

    /// <summary>
    /// The runs that are in the queue when the next server starts
    /// </summary>
    private readonly List<IQueuedTask> _queuedAtStart = new();

    /// <summary>
    /// Whether the local folder of the backup can be reached
    /// </summary>
    private volatile bool _destinationAvailable = true;

    /// <summary>
    /// Queue runner that records the tasks the scheduler adds
    /// </summary>
    private sealed class RecordingQueueRunnerService : IQueueRunnerService
    {
        public ConcurrentQueue<IQueuedTask> Added { get; } = new();
        public List<IQueuedTask> Current { get; } = new();

        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => Current;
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

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-restart-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        // Without daylight saving time a day always has 24 hours
        _connection.ApplicationSettings.Timezone = TimeZoneInfo.Utc;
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
    /// Saves a backup with a daily schedule that was due an hour ago
    /// </summary>
    private Backup SaveDueBackup(bool enabled, params string[] options)
        => SaveDueBackup(enabled, "1D", options);

    /// <summary>
    /// Saves a backup with a schedule that was due an hour ago
    /// </summary>
    /// <param name="enabled">Whether the backup is enabled</param>
    /// <param name="repeat">The interval of the schedule</param>
    /// <param name="options">The options that are set on the backup</param>
    private Backup SaveDueBackup(bool enabled, string repeat, string[] options)
    {
        var backup = new Backup
        {
            Name = "restart",
            Description = "Restart test",
            Tags = Array.Empty<string>(),
            TargetURL = "file:///mock_restart_target",
            Sources = new[] { "Mock Source" },
            Settings = options.Select(x => (ISetting)new Setting { Name = x, Value = "true", Filter = string.Empty })
                .Prepend(new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty })
                .ToArray(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>(),
            Enabled = enabled,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, new Schedule
        {
            Tags = Array.Empty<string>(),
            Time = DateTime.UtcNow.AddHours(-1),
            Repeat = repeat,
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        });
        return backup;
    }

    /// <summary>
    /// Starts a scheduler as a new server process does, lets it make the given passes, and returns the runs it queued
    /// </summary>
    private IQueuedTask[] RunServer(params PowerSupply.Source[] powerInPasses)
        => RunServer(null, powerInPasses);

    /// <summary>
    /// Starts a scheduler as a new server process does, lets it make the given passes, and returns the runs it queued
    /// </summary>
    /// <param name="betweenPasses">Called after each pass but the last one</param>
    /// <param name="powerInPasses">The power source in each pass</param>
    private IQueuedTask[] RunServer(Action<RecordingQueueRunnerService>? betweenPasses, PowerSupply.Source[] powerInPasses)
    {
        var queue = _queue = new RecordingQueueRunnerService();
        queue.Current.AddRange(_queuedAtStart);
        _queuedAtStart.Clear();
        var pass = 0;
        using var done = new ManualResetEventSlim(false);
        var scheduler = _scheduler = new Scheduler(_connection, queue, () => powerInPasses[Math.Min(Volatile.Read(ref pass), powerInPasses.Length - 1)], (_, _) => _destinationAvailable);
        scheduler.AfterScheduleSet = () =>
        {
            if (Interlocked.Increment(ref pass) >= powerInPasses.Length)
                done.Set();
            else
            {
                betweenPasses?.Invoke(queue);
                scheduler.Reschedule();
            }
        };
        try
        {
            scheduler.Reschedule();
            Assert.That(done.Wait(TimeSpan.FromSeconds(30)), Is.True, "The scheduler should make its passes.");
        }
        finally
        {
            scheduler.Terminate(true);
        }

        return queue.Added.ToArray();
    }

    [Test]
    public void ARunSkippedWhileTheBackupWasDisabledIsNotRunAfterARestart()
    {
        var backup = SaveDueBackup(enabled: false);
        var before = _connection.Schedules.Single();
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);

        var after = _connection.Schedules.Single();
        Assert.That(after.Time, Is.EqualTo(before.Time.AddDays(1)), "The next run keeps the time of day");
        Assert.That(after.LastRun, Is.EqualTo(before.LastRun), "The backup did not run");

        backup.Enabled = true;
        _connection.AddOrUpdateBackupAndSchedule(backup, after);
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);
    }

    [Test]
    public void ARunSkippedOnBatteryIsRunAfterARestartOnlyWhenItIsPostponed([Values] bool postponed)
    {
        var backup = SaveDueBackup(true, postponed ? ["--disable-on-battery", "--run-skipped-on-ac-power"] : ["--disable-on-battery"]);
        Assert.That(RunServer(PowerSupply.Source.Battery), Is.Empty);

        Assert.That(RunServer(PowerSupply.Source.AC).Select(x => x.BackupID), Is.EqualTo(postponed ? new[] { backup.ID } : []));
    }

    [Test]
    public async Task APostponedRunThatHasFinishedIsNotRunAgainAfterARestartAsync()
    {
        SaveDueBackup(true, "--disable-on-battery", "--run-skipped-on-ac-power");
        var run = RunServer(PowerSupply.Source.Battery, PowerSupply.Source.AC).Single();

        // The queue calls these around the run
        await run.OnStarting!();
        await run.OnFinished!(null);

        var schedule = _connection.Schedules.Single();
        Assert.That(schedule.Time, Is.GreaterThan(DateTime.UtcNow));
        Assert.That(schedule.LastRun, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);
    }

    /// <summary>
    /// The next run comes due while a run of the schedule is queued or running. It is passed over,
    /// and must not be started after a restart once that run has finished.
    /// </summary>
    [Test]
    public async Task ARunPassedOverDuringARunIsNotStartedAfterItAsync([Values] bool postponed)
    {
        // The interval is short, so the next run comes due during the test
        SaveDueBackup(true, "5s", postponed ? ["--disable-on-battery", "--run-skipped-on-ac-power"] : []);

        var passedOver = DateTime.MaxValue;
        var queued = RunServer(queue =>
        {
            // The run that was queued is now waiting in the queue, until the next run is due
            if (queue.Added.IsEmpty || queue.Current.Count > 0)
                return;

            queue.Current.AddRange(queue.Added);
            passedOver = _scheduler.Schedule.Single().Key;
            while (DateTime.UtcNow <= passedOver)
                Thread.Sleep(100);
        }, postponed ? [PowerSupply.Source.Battery, PowerSupply.Source.AC, PowerSupply.Source.AC] : [PowerSupply.Source.AC, PowerSupply.Source.AC]);

        var run = queued.Single();
        await run.OnStarting!();
        await run.OnFinished!(null);

        Assert.That(passedOver, Is.LessThan(DateTime.UtcNow), "The next run came due while the run was queued");
        Assert.That(_connection.Schedules.Single().Time, Is.GreaterThan(passedOver), "The run that was passed over is not due after a restart");
    }

    /// <summary>
    /// The run comes due while a run of the backup that the schedule did not start is queued.
    /// No run saves the next time, so it is saved when the scheduled run is passed over.
    /// </summary>
    [Test]
    public void ARunPassedOverForARunStartedByHandIsNotRunAfterARestart()
    {
        var backup = SaveDueBackup(enabled: true);
        _queuedAtStart.Add(Server.Runner.CreateTask(Server.Serialization.DuplicatiOperation.BackupOrSync, backup));
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);

        Assert.That(_connection.Schedules.Single().Time, Is.GreaterThan(DateTime.UtcNow));
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);
    }

    /// <summary>
    /// A run that is started because the destination was connected replaces the postponed run. The queue
    /// is not kept over a restart, so the postponed run stays due until the run that replaces it has finished.
    /// </summary>
    [Test]
    public async Task ARunThatReplacesAPostponedRunSavesTheNextRunWhenItHasFinishedAsync()
    {
        SaveDueBackup(true, "--postpone-until-destination-connected", "--run-when-destination-connected");
        var before = _connection.Schedules.Single();

        _destinationAvailable = false;
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty, "The run is postponed");

        // The scheduler thread has stopped, so the check it makes can be made here
        _destinationAvailable = true;
        _scheduler.QueueRunsOnConnectedDestinations();
        var run = _queue.Added.Single();
        Assert.That(_connection.Schedules.Single().Time, Is.EqualTo(before.Time), "The run is still due if the server restarts before it has run");

        await run.OnFinished!(null);
        Assert.That(_connection.Schedules.Single().Time, Is.GreaterThan(DateTime.UtcNow));
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);
    }

    /// <summary>
    /// A postponed run is dropped when the backup is disabled, or when another run of it is queued
    /// </summary>
    [Test]
    public void APostponedRunThatIsDroppedIsNotRunAfterARestart([Values] bool disabled)
    {
        var backup = SaveDueBackup(true, "--disable-on-battery", "--run-skipped-on-ac-power");
        var queued = RunServer(queue =>
        {
            if (disabled)
            {
                backup.Enabled = false;
                _connection.AddOrUpdateBackupAndSchedule(backup, _connection.Schedules.Single());
            }
            else
                queue.Current.Add(Server.Runner.CreateTask(Server.Serialization.DuplicatiOperation.BackupOrSync, backup));
        }, [PowerSupply.Source.Battery, PowerSupply.Source.AC]);
        Assert.That(queued, Is.Empty);
        Assert.That(_connection.Schedules.Single().Time, Is.GreaterThan(DateTime.UtcNow));

        backup.Enabled = true;
        _connection.AddOrUpdateBackupAndSchedule(backup, _connection.Schedules.Single());
        Assert.That(RunServer(PowerSupply.Source.AC), Is.Empty);
    }
}
