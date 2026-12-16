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
/// Tests that the scheduler shows a notification before a scheduled run of a backup with
/// --notify-before-scheduled-run (#3551)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerNotifyBeforeRunTests
{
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-notify-test-{Guid.NewGuid()}");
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
    /// Saves a backup with a daily schedule whose first run is at <paramref name="firstRun"/>
    /// </summary>
    private Backup SaveBackup(string name, string? notifyBefore, DateTime firstRun)
    {
        var settings = new List<ISetting>
        {
            new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty },
        };
        if (notifyBefore != null)
            settings.Add(new Setting { Name = "--" + Scheduler.NOTIFY_BEFORE_SCHEDULED_RUN_OPTION, Value = notifyBefore, Filter = string.Empty });

        var backup = new Backup
        {
            Name = name,
            Description = "Notify before run test",
            Tags = Array.Empty<string>(),
            TargetURL = "file:///tmp/notify-before-run-test",
            Sources = new[] { "Mock Source" },
            Settings = settings.ToArray(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>(),
        };
        var schedule = new Schedule
        {
            Tags = Array.Empty<string>(),
            Time = firstRun,
            Repeat = "1D",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, schedule);
        return backup;
    }

    private INotification[] UpcomingRunNotifications()
        => _connection.GetNotifications().Where(x => x.MessageID == Scheduler.UPCOMING_SCHEDULED_RUN_MESSAGE_ID).ToArray();

    private static void WaitFor(Func<bool> condition, string message, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
            Thread.Sleep(10);
        Assert.That(condition(), Is.True, message);
    }

    [Test]
    public void ARunWithinTheTimeIsAnnouncedOnceAndOnlyForTheBackupWithTheOption()
    {
        var firstRun = DateTime.UtcNow.AddMinutes(10);
        var announced = SaveBackup("announced", "30m", firstRun);
        SaveBackup("no option", null, firstRun);
        SaveBackup("too far away", "5m", firstRun);
        SaveBackup("invalid value", "not a timespan", firstRun);

        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            scheduler.Reschedule();
            WaitFor(() => UpcomingRunNotifications().Length >= 1, "The backup whose run is within the time should be announced.");

            // More passes must not announce the same run again
            for (var i = 0; i < 3; i++)
            {
                scheduler.Reschedule();
                Thread.Sleep(200);
            }
        }
        finally
        {
            // Terminating waits for the scheduler pass to finish, so every notification it registers is recorded
            scheduler.Terminate(true);
        }

        var notifications = UpcomingRunNotifications();
        Assert.That(notifications.Select(x => x.BackupID), Is.EqualTo(new[] { announced.ID }),
            "Only the backup with the option and a run within the time should be announced, and only once.");
        Assert.That(notifications[0].Type, Is.EqualTo(Duplicati.Server.Serialization.NotificationType.Information));
        Assert.That(notifications[0].Message, Does.Contain("announced"), "The notification should name the backup.");
        Assert.That(queue.Added, Is.Empty, "No backup is due yet, so none should be queued.");
    }

    [Test]
    public void TheSchedulerWakesUpWhenTheNotificationIsDue()
    {
        // The scheduler would otherwise sleep until the run, a minute and a few seconds away
        var announced = SaveBackup("announced", "1m", DateTime.UtcNow.AddMinutes(1).AddSeconds(3));

        var scheduler = new Scheduler(_connection, new RecordingQueueRunnerService());
        try
        {
            scheduler.Reschedule();
            WaitFor(() => UpcomingRunNotifications().Length >= 1,
                "The scheduler should wake up and announce the run when the notification is due.", seconds: 20);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(UpcomingRunNotifications().Single().BackupID, Is.EqualTo(announced.ID));
    }

    [Test]
    public void TheOptionIsRemovedBeforeTheEngineSeesIt()
    {
        var options = new Dictionary<string, string?> { [Scheduler.NOTIFY_BEFORE_SCHEDULED_RUN_OPTION] = "30m" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }
}
