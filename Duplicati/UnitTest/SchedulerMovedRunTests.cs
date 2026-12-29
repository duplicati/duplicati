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
/// When daylight saving time starts, an hour is skipped. A schedule with a time in that hour
/// runs later on that day, and is back at its own time on the next run. In the same way, a monthly
/// schedule for a day that a month does not have runs on the last day of that month.
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerMovedRunTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that does nothing
    /// </summary>
    private sealed class IdleQueueRunnerService : IQueueRunnerService
    {
        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => new();
        public bool GetIsActive() => false;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => 1;
        public long AddTask(IQueuedTask task, bool skipQueue) => 1;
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-skipped-hour-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        UseTimeZone(NewYork);
    }

    /// <summary>
    /// Sets the time zone of the server. Saving a setting signals services
    /// that these tests do not have, so the services are set after it.
    /// </summary>
    private void UseTimeZone(TimeZoneInfo tz)
    {
        _connection.SetServiceProvider(null!);
        _connection.ApplicationSettings.Timezone = tz;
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
            // Best effort cleanup
        }
    }

    private static DateTime Utc(string local, TimeZoneInfo tz)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), tz);

    private static string Local(DateTime utc, TimeZoneInfo tz)
        => TimeZoneInfo.ConvertTimeFromUtc(utc, tz).ToString("s");

    /// <summary>
    /// Saves a backup with a schedule and returns its ID
    /// </summary>
    private string Save(string localTime, string repeat, TimeZoneInfo tz)
    {
        var backup = new Backup
        {
            Name = "Skipped hour",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "file:///mock_target",
            Sources = new[] { "Mock Source" },
            Settings = new ISetting[] { new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty } },
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>(),
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, new Schedule
        {
            Tags = Array.Empty<string>(),
            Time = Utc(localTime, tz),
            Repeat = repeat,
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
            AllowedDays = Enum.GetValues<DayOfWeek>()
        });
        return backup.ID!;
    }

    /// <summary>
    /// Moves the schedule to its next time with a new scheduler, as after a restart
    /// </summary>
    private string SkipAfterRestart(string backupId, TimeZoneInfo tz)
    {
        var scheduler = new Scheduler(_connection, new IdleQueueRunnerService());
        try
        {
            return Local(scheduler.SkipNextRun(backupId)!.Value, tz);
        }
        finally
        {
            scheduler.Terminate(true);
        }
    }

    private ISchedule Stored(string backupId)
        => _connection.GetSchedule(_connection.GetScheduleIDsFromTags(["ID=" + backupId]).Single())!;

    [TestCase("America/New_York", "1D", "2031-03-08T02:30:00", "2031-03-09T03:30:00", "2031-03-10T02:30:00")]
    [TestCase("America/New_York", "1W", "2031-03-02T02:00:00", "2031-03-09T03:00:00", "2031-03-16T02:00:00")]
    [TestCase("Europe/Berlin", "1D", "2031-03-29T02:30:00", "2031-03-30T03:30:00", "2031-03-31T02:30:00")]
    [TestCase("Europe/Berlin", "1D", "2031-10-25T02:30:00", "2031-10-26T02:30:00", "2031-10-27T02:30:00")]
    [TestCase("Australia/Lord_Howe", "1D", "2031-10-04T02:15:00", "2031-10-05T02:45:00", "2031-10-06T02:15:00")]
    public void AMissedTransitionKeepsTheTime(string zone, string repeat, string start, string moved, string after)
    {
        // The server was off when the time changed, so the next time is found in one step
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var from = Utc(start, tz);
        var onTheDay = Scheduler.GetNextValidTime(from, from.AddSeconds(1), repeat, null, tz);
        Assert.That(Local(onTheDay, tz), Is.EqualTo(moved));
        Assert.That(Local(Scheduler.GetNextValidTime(from, onTheDay.AddSeconds(1), repeat, null, tz), tz), Is.EqualTo(after));
    }

    [Test]
    public void TheTimeIsKeptWhenTheMovedRunIsStored()
    {
        var id = Save("2031-03-08T02:30:00", "1D", NewYork);
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-03-09T03:30:00"));
        Assert.That(Stored(id).AllowedDays, Has.Length.EqualTo(7), "The days are kept");
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-03-10T02:30:00"));
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-03-11T02:30:00"));
        Assert.That(Stored(id).Rule, Does.StartWith("AllowedWeekDays=").And.Not.Contain(";"), "Nothing is left of the moved run");
    }

    [TestCase("1D", "2030-03-29T23:30:00", "2030-03-31T00:30:00", "2030-03-31T23:30:00", "2030-04-01T23:30:00")]
    [TestCase("1M", "2030-01-30T23:30:00", "2030-02-28T23:30:00", "2030-03-31T00:30:00", "2030-04-30T23:30:00", "2030-05-30T23:30:00")]
    public void TheTimeIsKeptWhenTheSkippedHourEndsAtMidnight(string repeat, string start, params string[] expected)
    {
        // The clock goes from 23:00 to 00:00 on March 30, so the moved run is on the next day
        var nuuk = TimeZoneInfo.FindSystemTimeZoneById("America/Nuuk");
        UseTimeZone(nuuk);

        var id = Save(start, repeat, nuuk);
        foreach (var time in expected)
            Assert.That(SkipAfterRestart(id, nuuk), Is.EqualTo(time));
    }

    [Test]
    public void TheTimeIsKeptWhenTheRunBeforeTheMovedOneFinishes()
    {
        var id = Save("2031-03-08T02:30:00", "1D", NewYork);
        var queued = Stored(id);
        // This branch stores the times of a finished run in the scheduler, without UpdateScheduleAfterRun
        var lastRun = queued.Time;
        ScheduleClock.SetNextTime(queued, Utc("2031-03-09T03:30:00", NewYork), NewYork);
        queued.LastRun = lastRun;
        _connection.AddOrUpdateSchedule(queued);

        Assert.That(Local(Stored(id).Time, NewYork), Is.EqualTo("2031-03-09T03:30:00"));
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-03-10T02:30:00"));
    }

    [Test]
    public void ATimeThatIsEditedOnTheDayIsUsed()
    {
        var id = Save("2031-03-08T02:30:00", "1D", NewYork);
        SkipAfterRestart(id, NewYork);

        var edited = Stored(id);
        edited.Time = Utc("2031-03-09T05:00:00", NewYork);
        _connection.AddOrUpdateSchedule(edited);
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-03-10T05:00:00"));
    }

    [TestCase("1M", "2031-01-31T22:00:00", "2031-02-28T22:00:00", "2031-03-31T22:00:00", "2031-04-30T22:00:00", "2031-05-31T22:00:00")]
    [TestCase("1M", "2031-01-30T01:00:00", "2031-02-28T01:00:00", "2031-03-30T01:00:00", "2031-04-30T01:00:00", "2031-05-30T01:00:00")]
    [TestCase("2M", "2030-12-31T01:00:00", "2031-02-28T01:00:00", "2031-04-30T01:00:00", "2031-06-30T01:00:00", "2031-08-31T01:00:00")]
    [TestCase("1Y", "2028-02-29T01:00:00", "2029-02-28T01:00:00", "2030-02-28T01:00:00", "2031-02-28T01:00:00", "2032-02-29T01:00:00")]
    [TestCase("1M", "2031-02-28T01:00:00", "2031-03-28T01:00:00", "2031-04-28T01:00:00", "2031-05-28T01:00:00", "2031-06-28T01:00:00")]
    public void ADayThatAMonthDoesNotHaveIsKept(string repeat, string start, params string[] expected)
    {
        // In one step, as when the server was off
        var from = Utc(start, NewYork);
        foreach (var time in expected)
            Assert.That(Local(Scheduler.GetNextValidTime(from, Utc(time, NewYork).AddHours(-1), repeat, null, NewYork), NewYork), Is.EqualTo(time));

        // And stored after each run
        var id = Save(start, repeat, NewYork);
        foreach (var time in expected)
            Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo(time));
    }

    [Test]
    public void ADateThatIsEditedIsUsed()
    {
        var id = Save("2031-01-31T01:00:00", "1M", NewYork);
        SkipAfterRestart(id, NewYork);

        // Also the last day of a month
        var edited = Stored(id);
        edited.Time = Utc("2031-04-30T01:00:00", NewYork);
        _connection.AddOrUpdateSchedule(edited);
        Assert.That(SkipAfterRestart(id, NewYork), Is.EqualTo("2031-05-30T01:00:00"));
    }

    [Test]
    public void AnHourlyScheduleIsNotMoved()
    {
        var from = Utc("2031-03-09T01:30:00", NewYork);
        Assert.That(Scheduler.GetNextValidTime(from, from.AddSeconds(1), "1h", null, NewYork), Is.EqualTo(from.AddHours(1)));
    }
}
