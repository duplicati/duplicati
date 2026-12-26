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
using System.Net;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the user is told when a backup has not completed for the time set with
/// --notify-when-no-backup-for (#7627)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class NoRecentBackupMonitorTests
{
    /// <summary>
    /// The time the monitor starts in the tests
    /// </summary>
    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private string _tempDataFolder = null!;
    private Connection _connection = null!;
    private readonly FakeQueue _queue = new();
    private readonly List<(string Name, string Message)> _reports = [];

    /// <summary>
    /// A task queue where the test sets the tasks
    /// </summary>
    private sealed class FakeQueue : IQueueRunnerService
    {
        public List<IQueuedTask> Active { get; } = [];
        public List<IQueuedTask> Waiting { get; } = [];

        public IQueuedTask? GetCurrentTask() => Active.FirstOrDefault();
        public IReadOnlyList<IQueuedTask> GetActiveTasks() => Active;
        public List<IQueuedTask> GetCurrentTasks() => Waiting;
        public bool GetIsActive() => Active.Count > 0;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => throw new NotSupportedException();
        public long AddTask(IQueuedTask task, bool skipQueue) => throw new NotSupportedException();
        public void Terminate(bool wait) { }
        public void Resume() { }
        public void Pause() { }
        public IList<Tuple<long, string?>> GetQueueWithIds() => [];
        public void CancelCurrentTaskLockWait(long taskID) { }
        public Task<IList<IQueuedTask>> RemoveWaitingTasksAsync() => Task.FromResult<IList<IQueuedTask>>([]);
        public Task<bool> RemoveWaitingTaskAsync(long taskId) => Task.FromResult(false);
        public bool MoveWaitingTask(long taskId, int position) => false;
        public Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task) => Task.FromResult<IBasicResults?>(null);
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-no-recent-backup-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        _queue.Active.Clear();
        _queue.Waiting.Clear();
        _reports.Clear();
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

    private NoRecentBackupMonitor CreateMonitor(DateTime? start = null)
        => new(_connection, _queue, start ?? Start, (backup, _, _, error) =>
        {
            _reports.Add((backup.Name, error.Message));
            return Task.CompletedTask;
        });

    /// <summary>
    /// Saves a backup
    /// </summary>
    private Backup Save(string name, string? limit, DateTime? lastFinished, bool enabled = true, OperationType type = OperationType.Backup)
    {
        var backup = new Backup
        {
            Name = name,
            Tags = [],
            TargetURL = "file:///tmp/no-recent-backup-test",
            Sources = ["Mock Source"],
            Settings = limit == null ? [] : [new Setting { Name = "--" + NoRecentBackupMonitor.NOTIFY_WHEN_NO_BACKUP_OPTION, Value = limit, Filter = string.Empty }],
            Filters = [],
            Metadata = new Dictionary<string, string>(),
            Enabled = enabled,
            OperationType = type,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
        SetFinished(backup, lastFinished);
        return backup;
    }

    private void SetFinished(Backup backup, DateTime? finished)
        => _connection.SetMetadata(finished == null ? new Dictionary<string, string>() : new Dictionary<string, string>
        {
            [LastRunMetadata.FinishedKey(backup.OperationType)] = Utility.SerializeDateTime(finished.Value)
        }, long.Parse(backup.ID!), null);

    /// <summary>
    /// Makes the checks from one time to another, as the monitor does while the computer is awake
    /// </summary>
    private static async Task CheckUntilAsync(NoRecentBackupMonitor monitor, DateTime from, DateTime to)
    {
        for (var time = from + NoRecentBackupMonitor.CheckInterval; time <= to; time += NoRecentBackupMonitor.CheckInterval)
            await monitor.CheckAsync(time);
    }

    private INotification[] Notifications()
        => _connection.GetNotifications().Where(x => x.MessageID == NoRecentBackupMonitor.NO_RECENT_BACKUP_MESSAGE_ID).ToArray();

    private static IQueuedTask TaskFor(string? backupId, DateTime? started)
    {
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, new Backup { ID = backupId });
        task.TaskStarted = started;
        return task;
    }

    [Test]
    public async Task OnlyABackupWithoutARecentRunIsReported()
    {
        var late = Save("late", "2D", Start.AddDays(-3));
        var sync = Save("late sync", "2D", Start.AddDays(-3), type: OperationType.Sync);
        Save("recent", "2D", Start.AddDays(-1));
        Save("no option", null, Start.AddDays(-30));
        Save("invalid", "not a timespan", Start.AddDays(-30));
        Save("disabled", "2D", Start.AddDays(-30), enabled: false);

        await CheckUntilAsync(CreateMonitor(), Start, Start.AddHours(2));

        Assert.That(_reports.Select(x => x.Name), Is.EquivalentTo(new[] { "late", "late sync" }), "Each is reported once");
        Assert.That(Notifications().Select(x => x.BackupID), Is.EquivalentTo(new[] { late.ID, sync.ID }));
        Assert.That(Notifications().Select(x => x.Type), Is.All.EqualTo(NotificationType.Warning));
        Assert.That(Notifications().Single(x => x.BackupID == late.ID).Message, Does.Contain("late").And.EqualTo(_reports.Single(x => x.Name == "late").Message));
    }

    [Test]
    public async Task ItIsRepeatedUntilTheBackupCompletes()
    {
        var backup = Save("late", "2D", Start.AddDays(-3));
        var monitor = CreateMonitor();

        await CheckUntilAsync(monitor, Start, Start.AddDays(2));
        Assert.That(_reports, Has.Count.EqualTo(1));
        await CheckUntilAsync(monitor, Start.AddDays(2), Start.AddDays(2).AddHours(2));
        Assert.That(_reports, Has.Count.EqualTo(2), "It is repeated when the time has passed again");
        Assert.That(Notifications(), Has.Length.EqualTo(1), "The notification is replaced");

        // A completed run also dismisses the notifications of the backup
        var finished = Start.AddDays(2).AddHours(2);
        SetFinished(backup, finished);
        _connection.DismissNotificationsForBackup(backup.ID!);
        await CheckUntilAsync(monitor, finished, finished.AddHours(47));
        Assert.That(_reports, Has.Count.EqualTo(2));
        await CheckUntilAsync(monitor, finished.AddHours(47), finished.AddHours(49));
        Assert.That(_reports, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task ItIsNotRepeatedWhenTheServerIsRestarted()
    {
        // The notification has the time it was made, so the test runs at the current time
        var now = DateTime.UtcNow;
        Save("late", "2D", now.AddDays(-3));
        await CheckUntilAsync(CreateMonitor(now.AddHours(-2)), now.AddHours(-2), now);
        Assert.That(_reports, Has.Count.EqualTo(1));

        await CheckUntilAsync(CreateMonitor(now), now, now.AddHours(3));
        Assert.That(_reports, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheBackupGetsTimeToRunAfterTheComputerWasOff()
    {
        Save("late", "2D", Start.AddDays(-3));
        var monitor = CreateMonitor();

        await CheckUntilAsync(monitor, Start, Start.AddMinutes(55));
        Assert.That(_reports, Is.Empty, "The server has just started");

        // The computer sleeps for a day, so there are no checks
        var resumed = Start.AddDays(1);
        await CheckUntilAsync(monitor, resumed, resumed.AddMinutes(55));
        Assert.That(_reports, Is.Empty, "The computer has just resumed");

        await CheckUntilAsync(monitor, resumed.AddMinutes(55), resumed.AddMinutes(70));
        Assert.That(_reports, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ABackupThatIsAboutToCompleteIsNotReported()
    {
        var backup = Save("late", "2D", Start.AddDays(-3));
        var monitor = CreateMonitor();

        _queue.Active.Add(TaskFor(backup.ID, Start));
        await CheckUntilAsync(monitor, Start, Start.AddHours(10));
        Assert.That(_reports, Is.Empty, "The backup is running");

        _queue.Active[0] = TaskFor("99", Start.AddHours(10));
        _queue.Waiting.Add(TaskFor(backup.ID, null));
        await CheckUntilAsync(monitor, Start.AddHours(10), Start.AddHours(20));
        Assert.That(_reports, Is.Empty, "The backup waits for another one");

        await CheckUntilAsync(monitor, Start.AddHours(20), Start.AddHours(60));
        Assert.That(_reports, Has.Count.EqualTo(1), "The other backup has been running for more than two days, so it is stuck");
    }

    [Test]
    public async Task ABackupThatWaitsInAPausedQueueIsReported()
    {
        var backup = Save("late", "2D", Start.AddDays(-3));
        _queue.Waiting.Add(TaskFor(backup.ID, null));

        await CheckUntilAsync(CreateMonitor(), Start, Start.AddHours(2));
        Assert.That(_reports, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ABackupThatNeverCompletedIsCountedFromWhenItWasFirstSeen()
    {
        Save("new", "2D", null);
        var monitor = CreateMonitor();

        await CheckUntilAsync(monitor, Start, Start.AddDays(2));
        Assert.That(_reports, Is.Empty);
        await CheckUntilAsync(monitor, Start.AddDays(2), Start.AddDays(2).AddHours(1));
        Assert.That(_reports.Single().Message, Does.Contain("never"));
    }

    [Test]
    public async Task AReportThatCannotBeSentDoesNotHideTheOtherBackups()
    {
        Save("first", "2D", Start.AddDays(-3));
        Save("second", "2D", Start.AddDays(-3));
        var monitor = new NoRecentBackupMonitor(_connection, _queue, Start, (_, _, _, _) => throw new InvalidOperationException("no connection"));

        await CheckUntilAsync(monitor, Start, Start.AddHours(2));
        Assert.That(Notifications(), Has.Length.EqualTo(2));
    }

    [Test]
    public async Task TheReportIsSentWithTheMessageModulesOfTheBackup()
    {
        using var listener = new HttpListener();
        var port = GetFreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var received = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
            context.Response.Close();
            return WebUtility.UrlDecode(body);
        });

        var marker = Path.Combine(_tempDataFolder, "script-ran");
        var script = Path.Combine(_tempDataFolder, OperatingSystem.IsWindows() ? "script.bat" : "script.sh");
        File.WriteAllText(script, OperatingSystem.IsWindows() ? $"echo x > \"{marker}\"" : $"#!/bin/sh\necho x > '{marker}'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var backup = Save("late", "2D", null);
        var options = new Dictionary<string, string?>
        {
            ["backup-name"] = "late",
            ["send-http-form-urls"] = $"http://127.0.0.1:{port}/report",
            ["send-http-message"] = "%PARSEDRESULT% %backup-name% %OPERATIONNAME% %RESULT%",
            ["send-http-level"] = "Fatal",
            ["run-script-before"] = script,
            ["run-script-after"] = script,
        };

        await NoRecentBackupMonitor.SendReportsAsync(backup, options, backup.TargetURL, new UserInformationException("nothing for days", "NoRecentBackup"), null);

        Assert.That(await Task.WhenAny(received, Task.Delay(TimeSpan.FromSeconds(30))), Is.SameAs(received), "The report was not sent");
        Assert.That(await received, Does.Contain("Fatal late Backup").And.Contain("nothing for days"));
        Assert.That(File.Exists(marker), Is.False, "No backup was run, so the scripts must not be");
    }

    private static int GetFreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    [Test]
    public void TheOptionIsOfferedButNotPassedToTheEngine()
    {
        Assert.That(DuplicatiWebserver.ServerOnlyOptions.Select(x => x.Name), Does.Contain(NoRecentBackupMonitor.NOTIFY_WHEN_NO_BACKUP_OPTION));

        var options = new Dictionary<string, string?> { [NoRecentBackupMonitor.NOTIFY_WHEN_NO_BACKUP_OPTION] = "2D" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }
}
