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
using WebserverCore.Services;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the clients learn the next runs the scheduler works out after a change.
/// The status pushed to the clients on an event carries the proposed schedule of that moment.
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerServiceSignalTests
{
    private string _tempDataFolder = null!;
    private Connection _connection = null!;
    private EventPollNotify _eventPollNotify = null!;
    private NotificationUpdateService _notificationUpdateService = null!;

    /// <summary>
    /// Queue runner that runs nothing; the schedules in these tests are not due
    /// </summary>
    private sealed class IdleQueueRunnerService : IQueueRunnerService
    {
        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => new();
        public bool GetIsActive() => false;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => AddTask(task, false);
        public long AddTask(IQueuedTask task, bool skipQueue) => 0;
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-signal-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });

        // Saving a backup announces the change through these, as in the server
        _eventPollNotify = new EventPollNotify();
        _notificationUpdateService = new NotificationUpdateService();
        _connection.SetServiceProvider(new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(_notificationUpdateService)
            .AddSingleton(_eventPollNotify)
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

    [Test]
    public void TheNextRunOfASavedScheduleReachesTheClients()
    {
        var service = new SchedulerService(_connection, _eventPollNotify, _notificationUpdateService, new IdleQueueRunnerService());
        // The websocket builds the status it pushes from the proposed schedule when the event is signalled
        var signalled = new ConcurrentQueue<string[]>();
        _eventPollNotify.NewEvent += (_, _) => signalled.Enqueue(service.GetProposedSchedule().Select(x => x.Item1).ToArray());

        try
        {
            var firstRun = DateTime.UtcNow.AddHours(1);
            var backup = new Backup
            {
                Name = "signal",
                Description = "Scheduler signal test",
                Tags = Array.Empty<string>(),
                TargetURL = "file:///mock_signal_target",
                Sources = new[] { "Mock Source" },
                Settings = new ISetting[] { new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty } },
                Filters = Array.Empty<IFilter>(),
                Metadata = new Dictionary<string, string>(),
            };
            var schedule = new Schedule
            {
                Tags = Array.Empty<string>(),
                Time = new DateTime(firstRun.Ticks - firstRun.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc),
                Repeat = "1D",
                LastRun = new DateTime(0, DateTimeKind.Utc),
                Rule = string.Empty,
            };

            // The save signals the change before the scheduler has worked out the new runs
            _connection.AddOrUpdateBackupAndSchedule(backup, schedule);

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!signalled.Any(x => x.Contains(backup.ID)) && DateTime.UtcNow < deadline)
                Thread.Sleep(50);
            Assert.That(signalled.Any(x => x.Contains(backup.ID)), Is.True,
                "A status with the next run of the saved schedule should be signalled to the clients.");
        }
        finally
        {
            service.Terminate(true);
        }
    }
}
