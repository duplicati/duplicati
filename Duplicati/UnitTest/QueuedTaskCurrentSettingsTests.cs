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
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A task ran with the settings the backup had when the task was queued, and stored the metadata from then
/// </summary>
[TestFixture]
[Category("Targeted")]
public class QueuedTaskCurrentSettingsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private string _folder = null!;
    private Connection _connection = null!;
    private QueueRunnerService _queue = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-queued-settings-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(Folder("source"));
        File.WriteAllText(Path.Combine(Folder("source"), "file.txt"), "content");

        var databasePath = Path.Combine(_folder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _folder, () => { });

        var events = new EventPollNotify();
        var notifications = new NotificationUpdateService();
        _queue = new QueueRunnerService(_connection, events, notifications, new ProgressStateProviderService(), new ApplicationSettings(), new DatabaseLockTracker(), null!);
        _connection.SetServiceProvider(new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(notifications)
            .AddSingleton(events)
            .AddSingleton<IQueueRunnerService>(_queue)
            .AddSingleton(new LiveControls(_connection))
            .BuildServiceProvider());
        _queue.Pause();
    }

    [TearDown]
    public void TearDown()
    {
        _queue?.Terminate(true);
        _queue?.Dispose();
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

    private string Folder(string name)
        => Path.Combine(_folder, name);

    private string AddBackup()
    {
        var backup = new Backup
        {
            Name = "job",
            Description = string.Empty,
            Tags = [],
            TargetURL = "file://" + Folder("old"),
            Sources = [Folder("source") + Path.DirectorySeparatorChar],
            Settings = [new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty }],
            Filters = [],
            Metadata = new Dictionary<string, string>()
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
        return backup.ID!;
    }

    /// <summary>
    /// Queues an operation
    /// </summary>
    /// <returns>A task that completes with the exception of the operation, if any</returns>
    private Task<Exception?> Queue(string id, DuplicatiOperation operation, Action? started = null)
    {
        var finished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = (IQueuedTask)Runner.CreateTask(operation, _connection.GetBackup(id)!);
        task.OnStarting = () => { started?.Invoke(); return Task.CompletedTask; };
        task.OnFinished = ex => { finished.TrySetResult(ex); return Task.CompletedTask; };
        _queue.AddTask(task);
        return finished.Task;
    }

    private string? LastBackupFinished(string id)
        => _connection.GetBackup(id)!.Metadata!.TryGetValue("LastBackupFinished", out var value) ? value : null;

    [Test]
    public async Task ABackupThatIsEditedWhileItWaitsUsesTheNewDestinationAsync()
    {
        var id = AddBackup();
        var run = Queue(id, DuplicatiOperation.BackupOrSync);
        var edited = (Backup)_connection.GetBackup(id)!;
        edited.TargetURL = "file://" + Folder("new");
        _connection.AddOrUpdateBackupAndSchedule(edited, null);

        _queue.Resume();

        Assert.That(await run.WaitAsync(Timeout), Is.Null);
        Assert.That(Directory.Exists(Folder("old")), Is.False, "The backup went to the old destination");
        Assert.That(Directory.GetFiles(Folder("new")), Is.Not.Empty);
    }

    [TestCase(DuplicatiOperation.DeleteVersions, "old")]
    [TestCase(DuplicatiOperation.PurgeFiles, "old")]
    [TestCase(DuplicatiOperation.Delete, "old")]
    [TestCase(DuplicatiOperation.Verify, "new")]
    public void ATaskWithChosenVersionsKeepsItsDestination(DuplicatiOperation operation, string expected)
    {
        var id = AddBackup();
        var task = Runner.CreateTask(operation, _connection.GetBackup(id)!);
        var edited = (Backup)_connection.GetBackup(id)!;
        edited.TargetURL = "file://" + Folder("new");
        _connection.AddOrUpdateBackupAndSchedule(edited, null);

        Runner.ReloadBackup(_connection, (IQueuedTask)task);

        Assert.That(task.Backup?.TargetURL, Is.EqualTo("file://" + Folder(expected)));
    }

    [TestCase(DuplicatiOperation.DeleteVersions, "old")]
    [TestCase(DuplicatiOperation.Restore, "old")]
    [TestCase(DuplicatiOperation.Verify, "new")]
    public void ATaskWithChosenVersionsKeepsTheDatabaseOfTheAdvancedOption(DuplicatiOperation operation, string expected)
    {
        var id = AddBackup();
        SetDatabaseOption(id, Folder("old"));
        var task = Runner.CreateTask(operation, _connection.GetBackup(id)!);
        SetDatabaseOption(id, Folder("new"));

        Runner.ReloadBackup(_connection, (IQueuedTask)task);

        Assert.That(Runner.GetEffectiveDBPath(task), Is.EqualTo(Folder(expected)));
    }

    private void SetDatabaseOption(string id, string path)
    {
        var backup = (Backup)_connection.GetBackup(id)!;
        backup.Settings = [.. backup.Settings.Where(x => x.Name != "--dbpath"), new Setting { Name = "--dbpath", Value = path, Filter = string.Empty }];
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
    }

    [Test]
    public async Task ABackupThatIsEditedWhileItWaitsUsesTheNewDatabaseAsync()
    {
        var id = AddBackup();
        var oldPath = _connection.GetBackup(id)!.DBPath;
        var newPath = Path.Combine(_folder, "moved.sqlite");
        var run = Queue(id, DuplicatiOperation.BackupOrSync);
        _connection.UpdateBackupDBPath(_connection.GetBackup(id)!, newPath);

        _queue.Resume();

        Assert.That(await run.WaitAsync(Timeout), Is.Null);
        Assert.That(File.Exists(newPath), Is.True);
        Assert.That(File.Exists(oldPath), Is.False);
    }

    [Test]
    public async Task ACommandFromTheCommandlinePageRunsAsync()
    {
        var ran = false;
        var finished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = (IQueuedTask)Runner.CreateCustomTask(_ => ran = true);
        task.OnFinished = ex => { finished.TrySetResult(ex); return Task.CompletedTask; };
        _queue.AddTask(task);

        _queue.Resume();

        Assert.That(await finished.Task.WaitAsync(Timeout), Is.Null);
        Assert.That(ran, Is.True, "The command was not run");
    }

    [Test]
    public async Task ATaskQueuedBehindABackupKeepsTheResultOfTheBackupAsync()
    {
        var id = AddBackup();
        string? afterBackup = null;
        var backup = Queue(id, DuplicatiOperation.BackupOrSync);
        var verify = Queue(id, DuplicatiOperation.Verify, () => afterBackup = LastBackupFinished(id));

        _queue.Resume();

        Assert.That(await backup.WaitAsync(Timeout), Is.Null);
        Assert.That(await verify.WaitAsync(Timeout), Is.Null);
        Assert.That(afterBackup, Is.Not.Null);
        Assert.That(LastBackupFinished(id), Is.EqualTo(afterBackup));
    }
}
