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
/// Tests that a schedule for tags finds the backups that have the tags. The lookup failed on every
/// pass once its parameters were cleared before the query ran, so such a schedule ran nothing.
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class ScheduleTagLookupTests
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-tag-lookup-test-{Guid.NewGuid()}");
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

    private long SaveBackup(string name, params string[] tags)
    {
        var backup = new Backup
        {
            Name = name,
            Description = "Tag lookup test",
            Tags = tags,
            TargetURL = "file:///mock_tag_lookup_target",
            Sources = ["Mock Source"],
            Settings = [new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty }],
            Filters = [],
            Metadata = new Dictionary<string, string>(),
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
        return long.Parse(backup.ID ?? throw new AssertionException("Expected an ID after saving the backup."));
    }

    [Test]
    public void TheBackupsWithTheTagsAreFound()
    {
        var nightly = SaveBackup("nightly", "nightly");
        var both = SaveBackup("both", "nightly", "weekly");
        var weekly = SaveBackup("weekly", "weekly");
        SaveBackup("untagged");

        Assert.That(_connection.GetBackupIDsForTags(["nightly"]), Is.EquivalentTo(new[] { nightly, both }));
        Assert.That(_connection.GetBackupIDsForTags(["nightly", "weekly"]), Is.EquivalentTo(new[] { nightly, both, weekly }));
        Assert.That(_connection.GetBackupIDsForTags(["night"]), Is.Empty, "Only a whole tag should match.");
    }

    [Test]
    public void AScheduleForATagQueuesEachBackupWithTheTag()
    {
        var first = SaveBackup("first", "nightly");
        var second = SaveBackup("second", "nightly");
        SaveBackup("other", "weekly");
        var due = DateTime.UtcNow.AddHours(-1);
        _connection.AddOrUpdateSchedule(new Schedule
        {
            ID = -1,
            Tags = ["nightly"],
            Time = new DateTime(due.Ticks - due.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc),
            Repeat = "1D",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        });

        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue);
        try
        {
            scheduler.Reschedule();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (queue.Added.Count < 2 && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(queue.Added.Select(x => x.BackupID), Is.EquivalentTo(new[] { first.ToString(), second.ToString() }),
            "The schedule should queue the backups with the tag and no other.");
    }

    [Test]
    public void TheBackupsOfATagAreListedInTheOrderTheyWereCreated()
    {
        var first = SaveBackup("first", "group");
        SaveBackup("other");
        var second = SaveBackup("second", "group");

        Assert.That(_connection.GetBackupIDsForTags(["group"]), Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void TheProposedScheduleListsEachBackupOfAScheduleForATagOnce()
    {
        var first = SaveBackup("first", "group");
        var second = SaveBackup("second", "group");
        SaveBackup("other");

        static DateTime Future(int days)
        {
            var t = DateTime.UtcNow.AddDays(days);
            return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        }

        // The second backup also has a schedule of its own that runs earlier than the one for the tag
        var groupTime = Future(3);
        var ownTime = Future(2);
        _connection.AddOrUpdateSchedule(new Schedule { ID = -1, Tags = ["group"], Time = groupTime, Repeat = "1W", LastRun = new DateTime(0, DateTimeKind.Utc), Rule = string.Empty });
        _connection.AddOrUpdateSchedule(new Schedule { ID = -1, Tags = ["ID=" + second], Time = ownTime, Repeat = "1W", LastRun = new DateTime(0, DateTimeKind.Utc), Rule = string.Empty });

        var scheduler = new Scheduler(_connection, new RecordingQueueRunnerService());
        IList<Tuple<string, DateTime>> proposed;
        try
        {
            scheduler.Reschedule();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (scheduler.Schedule.Count < 2 && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            proposed = scheduler.GetProposedSchedule();
        }
        finally
        {
            scheduler.Terminate(true);
        }

        Assert.That(proposed.Select(x => (x.Item1, x.Item2)), Is.EqualTo(new[]
        {
            (second.ToString(), ownTime),
            (first.ToString(), groupTime),
        }), "Each backup of the tag should be listed once, with its earliest run.");
    }
}
