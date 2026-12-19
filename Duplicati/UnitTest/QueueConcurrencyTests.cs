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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.RestAPI;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the queue runs as many tasks at a time as the server settings allow, and never two
/// tasks for the same backup or a task that must run alone beside another
/// </summary>
[TestFixture]
[Category("Targeted")]
public class QueueConcurrencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A task that stays in its start until it is let go. The queue then fails to run it, as it is
    /// not a runner task, which finishes it.
    /// </summary>
    private sealed class GateTask : IQueuedTask
    {
        private static long _nextId = 1000;

        public GateTask(string? backupId)
        {
            BackupID = backupId;
            OnStarting = async () =>
            {
                Started.TrySetResult();
                await Release.Task.ConfigureAwait(false);
            };
        }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long TaskID { get; } = System.Threading.Interlocked.Increment(ref _nextId);
        public string? BackupID { get; }
        public Duplicati.Server.Serialization.DuplicatiOperation Operation => Duplicati.Server.Serialization.DuplicatiOperation.BackupOrSync;
        public Func<Task>? OnStarting { get; set; }
        public Func<Exception?, Task>? OnFinished { get; set; }
        public DateTime? TaskStarted { get; set; }
        public DateTime? TaskFinished { get; set; }
        public int ThrottleShares { get; set; } = 1;
        /// <summary>
        /// The shares and the server's upload limit at each update of the speed limits
        /// </summary>
        public System.Collections.Concurrent.ConcurrentQueue<(int Shares, string? Upload)> ThrottleUpdates { get; } = new();
        public Task UpdateThrottleSpeedsAsync(string? uploadSpeed, string? downloadSpeed)
        {
            ThrottleUpdates.Enqueue((ThrottleShares, uploadSpeed));
            return Task.CompletedTask;
        }
        public Task StopAsync() => Task.CompletedTask;
        public Task AbortAsync() => Task.CompletedTask;
        public Task PauseAsync(bool alsoTransfers) => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
    }

    private string _tempDataFolder = null!;
    private Connection _connection = null!;
    private QueueRunnerService _queue = null!;
    private EventPollNotify _events = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-queue-concurrency-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        _events = new EventPollNotify();
        _queue = new QueueRunnerService(_connection, _events, null!, new ProgressStateProviderService(), null!, new DatabaseLockTracker(), null!);
    }

    [TearDown]
    public void TearDown()
    {
        _queue?.Terminate(false);
        _queue?.Dispose();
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

    /// <summary>
    /// Lets go of the tasks, so the queue can finish them
    /// </summary>
    private static void ReleaseAll(params GateTask[] tasks)
    {
        foreach (var task in tasks)
            task.Release.TrySetResult();
    }

    private long[] ActiveIds() => ((IQueueRunnerService)_queue).GetActiveTasks().Select(x => x.TaskID).ToArray();

    [Test]
    public async Task WithoutTheSettingOneTaskRunsAtATimeAsync()
    {
        var first = new GateTask("1");
        var second = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(second);

        await first.Started.Task.WaitAsync(Timeout);
        await Task.Delay(200);
        Assert.That(second.Started.Task.IsCompleted, Is.False, "The second task should wait while the first runs.");
        Assert.That(ActiveIds(), Is.EqualTo(new[] { first.TaskID }));

        first.Release.SetResult();
        await second.Started.Task.WaitAsync(Timeout);
        ReleaseAll(second);
    }

    [Test]
    public async Task TasksForDifferentBackupsRunTogetherAsync()
    {
        _connection.ApplicationSettings.MaxConcurrentTasks = 2;
        var first = new GateTask("1");
        var second = new GateTask("2");
        var third = new GateTask("3");
        _queue.AddTask(first);
        _queue.AddTask(second);
        _queue.AddTask(third);

        await Task.WhenAll(first.Started.Task, second.Started.Task).WaitAsync(Timeout);
        await Task.Delay(200);
        Assert.That(third.Started.Task.IsCompleted, Is.False, "No more tasks than the setting allows should run.");
        Assert.That(ActiveIds(), Is.EqualTo(new[] { first.TaskID, second.TaskID }));
        Assert.That(_queue.GetCurrentTask()?.TaskID, Is.EqualTo(first.TaskID), "The current task should be the one that started first.");

        second.Release.SetResult();
        await third.Started.Task.WaitAsync(Timeout);
        ReleaseAll(first, third);
    }

    [Test]
    public async Task ATaskForARunningBackupWaitsAndALaterTaskGoesFirstAsync()
    {
        _connection.ApplicationSettings.MaxConcurrentTasks = 2;
        var first = new GateTask("1");
        var sameBackup = new GateTask("1");
        var otherBackup = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(sameBackup);
        _queue.AddTask(otherBackup);

        await Task.WhenAll(first.Started.Task, otherBackup.Started.Task).WaitAsync(Timeout);
        Assert.That(sameBackup.Started.Task.IsCompleted, Is.False, "Two tasks for the same backup should not run together.");
        Assert.That(_queue.GetCurrentTasks().Select(x => x.TaskID), Is.EqualTo(new[] { sameBackup.TaskID }), "The waiting task should keep its place.");

        first.Release.SetResult();
        await sameBackup.Started.Task.WaitAsync(Timeout);
        ReleaseAll(sameBackup, otherBackup);
    }

    [Test]
    public async Task ATaskThatMustRunAloneWaitsInItsPlaceAndRunsAloneAsync()
    {
        _connection.ApplicationSettings.MaxConcurrentTasks = 2;
        var first = new GateTask("1");
        var alone = new GateTask(null);
        var later = new GateTask("2");
        _queue.AddTask(first);
        await first.Started.Task.WaitAsync(Timeout);
        _queue.AddTask(alone);
        _queue.AddTask(later);

        await Task.Delay(200);
        Assert.That(alone.Started.Task.IsCompleted, Is.False, "A task without a backup should not start beside another task.");
        Assert.That(later.Started.Task.IsCompleted, Is.False, "A task after it should not go first.");

        first.Release.SetResult();
        await alone.Started.Task.WaitAsync(Timeout);
        await Task.Delay(200);
        Assert.That(later.Started.Task.IsCompleted, Is.False, "Nothing should start beside a task that must run alone.");
        Assert.That(ActiveIds(), Is.EqualTo(new[] { alone.TaskID }));

        alone.Release.SetResult();
        await later.Started.Task.WaitAsync(Timeout);
        ReleaseAll(later);
    }

    [Test]
    public async Task RaisingTheSettingStartsAWaitingTaskAsync()
    {
        _connection.SetServiceProvider(new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(new NotificationUpdateService())
            .AddSingleton(_events)
            .AddSingleton<IQueueRunnerService>(_queue)
            .AddSingleton(new LiveControls(_connection))
            .BuildServiceProvider());
        var first = new GateTask("1");
        var second = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(second);
        await first.Started.Task.WaitAsync(Timeout);

        _connection.ApplicationSettings.MaxConcurrentTasks = 2;

        await second.Started.Task.WaitAsync(Timeout);
        Assert.That(ActiveIds(), Is.EqualTo(new[] { first.TaskID, second.TaskID }));
        ReleaseAll(first, second);
    }

    [Test]
    public async Task TerminatingWaitsForEveryRunningTaskAsync()
    {
        _connection.ApplicationSettings.MaxConcurrentTasks = 2;
        var first = new GateTask("1");
        var second = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(second);
        await Task.WhenAll(first.Started.Task, second.Started.Task).WaitAsync(Timeout);

        var terminate = Task.Run(() => _queue.Terminate(true));
        first.Release.SetResult();
        await Task.Delay(200);
        Assert.That(terminate.IsCompleted, Is.False, "Terminating should wait for the second task too.");

        second.Release.SetResult();
        await terminate.WaitAsync(Timeout);
        Assert.That(((IQueueRunnerService)_queue).GetActiveTasks(), Is.Empty);
    }

    /// <summary>
    /// Waits until a condition holds
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail(message);
            await Task.Delay(20);
        }
    }

    [Test]
    public async Task TheRunningOutOfProcessTasksShareTheServerSpeedLimitsAsync()
    {
        // Only the controllers in another process need a part of the limits
        _connection.ApplicationSettings.UpdateSettings(new()
        {
            [Duplicati.Server.Database.ServerSettings.CONST.USE_OUT_OF_PROCESS_CONTROLLER] = "true",
            [Duplicati.Server.Database.ServerSettings.CONST.MAX_CONCURRENT_TASKS] = "2",
            [Duplicati.Server.Database.ServerSettings.CONST.UPLOAD_SPEED_LIMIT] = "10KB"
        }, false);
        var first = new GateTask("1");
        var second = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(second);
        await Task.WhenAll(first.Started.Task, second.Started.Task).WaitAsync(Timeout);

        await WaitUntilAsync(() => first.ThrottleUpdates.Contains((2, "10KB")) && second.ThrottleUpdates.Contains((2, "10KB")),
            "Both tasks should get half of the server's limits while they run together.");

        first.Release.SetResult();
        await WaitUntilAsync(() => second.ThrottleShares == 1 && second.ThrottleUpdates.Contains((1, "10KB")),
            "The task left running should get all of the server's limits again.");
        ReleaseAll(second);
    }

    [Test]
    public async Task TheRunningInProcessTasksAreNotGivenAPartOfTheLimitsAsync()
    {
        _connection.ApplicationSettings.UpdateSettings(new()
        {
            [Duplicati.Server.Database.ServerSettings.CONST.MAX_CONCURRENT_TASKS] = "2",
            [Duplicati.Server.Database.ServerSettings.CONST.UPLOAD_SPEED_LIMIT] = "10KB"
        }, false);
        var first = new GateTask("1");
        var second = new GateTask("2");
        _queue.AddTask(first);
        _queue.AddTask(second);
        await Task.WhenAll(first.Started.Task, second.Started.Task).WaitAsync(Timeout);
        // Give the queue the time it would take to send out the parts
        await Task.Delay(500);

        Assert.Multiple(() =>
        {
            Assert.That(first.ThrottleShares, Is.EqualTo(1), "The controllers in this process take from the same limits.");
            Assert.That(second.ThrottleShares, Is.EqualTo(1), "The controllers in this process take from the same limits.");
            Assert.That(first.ThrottleUpdates, Is.Empty, "The queue should not change the limits of the running tasks.");
            Assert.That(second.ThrottleUpdates, Is.Empty, "The queue should not change the limits of the running tasks.");
        });
        ReleaseAll(first, second);
    }

    [TestCase("0")]
    [TestCase("-3")]
    [TestCase("two")]
    public void AValueThatIsNotAPositiveNumberCountsAsOne(string value)
    {
        _connection.ApplicationSettings.UpdateSettings(new() { [Duplicati.Server.Database.ServerSettings.CONST.MAX_CONCURRENT_TASKS] = value }, false);

        Assert.That(_connection.ApplicationSettings.MaxConcurrentTasks, Is.EqualTo(1));
    }
}
