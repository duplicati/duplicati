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
using Duplicati.Library.RestAPI;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that a schedule that runs several backups by tag moves on only when every run it queued
/// has finished, as the runs can finish in any order when tasks run together
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerTagGroupTests
{
    private const string Tag = "tag-group";

    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that records the tasks the scheduler adds
    /// </summary>
    private sealed class RecordingQueueRunnerService : IQueueRunnerService
    {
        public ConcurrentQueue<IQueuedTask> Added { get; } = new();

        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => new();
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-tag-group-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        _connection.SetServiceProvider(new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(new NotificationUpdateService())
            .AddSingleton(new EventPollNotify())
            .BuildServiceProvider());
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
        }
    }

    private void SaveBackup(string name)
    {
        var backup = new Backup
        {
            Name = name,
            Description = "Tag group test",
            Tags = [Tag],
            TargetURL = "file:///mock_tag_group_target",
            Sources = ["Mock Source"],
            Settings = [new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty }],
            Filters = [],
            Metadata = new Dictionary<string, string>(),
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
    }

    /// <summary>
    /// Saves a daily schedule for the tag that was due an hour ago
    /// </summary>
    /// <returns>The ID and the due time of the schedule</returns>
    private (long Id, DateTime FirstRun) SaveOverdueSchedule()
    {
        var due = DateTime.UtcNow.AddHours(-1);
        var schedule = new Schedule
        {
            ID = -1,
            Tags = [Tag],
            Time = new DateTime(due.Ticks - due.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc),
            Repeat = "1D",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        };
        _connection.AddOrUpdateSchedule(schedule);
        return (schedule.ID, schedule.Time);
    }

    private DateTime StoredTime(long scheduleId)
        => (_connection.GetSchedule(scheduleId) ?? throw new Exception("The schedule is gone")).Time.ToUniversalTime();

    /// <summary>
    /// Lets the scheduler queue the runs of the overdue schedule
    /// </summary>
    /// <returns>The queued runs, in the order they were queued</returns>
    private static Runner.IRunnerData[] QueueRuns(Scheduler scheduler, RecordingQueueRunnerService queue)
    {
        scheduler.Reschedule();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (queue.Added.Count < 2 && DateTime.UtcNow < deadline)
            Thread.Sleep(20);
        Assert.That(queue.Added.Count, Is.EqualTo(2), "The scheduler should queue a run for each backup with the tag.");
        return queue.Added.Cast<Runner.IRunnerData>().ToArray();
    }

    private static void Run(Runner.IRunnerData job)
        => job.OnStarting!().GetAwaiter().GetResult();

    private static void Finish(Runner.IRunnerData job)
        => job.OnFinished!(null).GetAwaiter().GetResult();

    [Test]
    public void TheScheduleMovesOnWhenTheLastRunOfTheGroupFinishesLast()
    {
        SaveBackup("first");
        SaveBackup("second");
        var (scheduleId, firstRun) = SaveOverdueSchedule();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            var jobs = QueueRuns(scheduler, queue);
            Run(jobs[0]);
            Finish(jobs[0]);
            Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun), "The schedule should wait for the last run.");

            Run(jobs[1]);
            Finish(jobs[1]);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun.AddDays(1)), "The schedule should move on after its runs.");
    }

    [Test]
    public void TheScheduleWaitsForEveryRunWhenTheLastQueuedRunFinishesFirst()
    {
        SaveBackup("first");
        SaveBackup("second");
        var (scheduleId, firstRun) = SaveOverdueSchedule();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            var jobs = QueueRuns(scheduler, queue);
            Run(jobs[0]);
            Run(jobs[1]);
            Finish(jobs[1]);
            Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun),
                "The schedule should not move on while another of its runs is still going.");

            Finish(jobs[0]);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun.AddDays(1)), "The schedule should move on once every run has finished.");
    }

    /// <summary>
    /// Removes the tag from the backup of a queued run, so the schedule no longer covers it
    /// </summary>
    private void RemoveTag(Runner.IRunnerData job)
    {
        var backup = _connection.GetBackup(job.BackupID!)!;
        backup.Tags = [];
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
    }

    [Test]
    public void TheScheduleIsNotChangedWhenNoRunOfTheGroupIsScheduledAnyMore()
    {
        SaveBackup("first");
        SaveBackup("second");
        var (scheduleId, firstRun) = SaveOverdueSchedule();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            var jobs = QueueRuns(scheduler, queue);
            RemoveTag(jobs[0]);
            RemoveTag(jobs[1]);
            AssertIsNotRun(jobs[1]);
            AssertIsNotRun(jobs[0]);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        var after = _connection.GetSchedule(scheduleId)!;
        Assert.That(after.Time.ToUniversalTime(), Is.EqualTo(firstRun));
        Assert.That(after.LastRun.Ticks, Is.LessThan(firstRun.Ticks), "Nothing has run");
    }

    private static void AssertIsNotRun(Runner.IRunnerData job)
        => Assert.Throws<Scheduler.RunNoLongerScheduledException>(() => Run(job));

    [Test]
    public void AnEditIsKeptWhenTheLastWaitingRunIsNoLongerScheduled()
    {
        SaveBackup("first");
        SaveBackup("second");
        var (scheduleId, firstRun) = SaveOverdueSchedule();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            var jobs = QueueRuns(scheduler, queue);
            Run(jobs[1]);
            Finish(jobs[1]);

            RemoveTag(jobs[0]);
            var edited = _connection.GetSchedule(scheduleId)!;
            edited.Time = firstRun.AddDays(3);
            edited.Repeat = "1W";
            _connection.AddOrUpdateSchedule(edited);

            AssertIsNotRun(jobs[0]);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun.AddDays(3)), "The edited time should be kept.");
        Assert.That(_connection.GetSchedule(scheduleId)!.Repeat, Is.EqualTo("1W"), "The edited interval should be kept.");
        Assert.That(_connection.GetSchedule(scheduleId)!.LastRun.ToUniversalTime(), Is.GreaterThan(firstRun), "The run should still be recorded.");
    }

    [TestCase(true, TestName = "TheScheduleMovesOnWhenItsLastRunIsSkippedBeforeTheOthersFinish")]
    [TestCase(false, TestName = "TheScheduleMovesOnWhenItsLastRunIsSkippedAfterTheOthersFinish")]
    public void TheScheduleMovesOnWhenItsLastRunIsNoLongerScheduled(bool skippedFirst)
    {
        SaveBackup("first");
        SaveBackup("second");
        var (scheduleId, firstRun) = SaveOverdueSchedule();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            var jobs = QueueRuns(scheduler, queue);
            RemoveTag(jobs[1]);

            Run(jobs[0]);
            if (skippedFirst)
                AssertIsNotRun(jobs[1]);
            Finish(jobs[0]);
            if (!skippedFirst)
                AssertIsNotRun(jobs[1]);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(StoredTime(scheduleId), Is.EqualTo(firstRun.AddDays(1)), "The other backup has run, so it should not run again after a restart.");
    }
}
