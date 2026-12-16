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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.AutoUpdater;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Running a backup when the drive that holds its destination is connected (#6304)
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class RunWhenDestinationConnectedTests
{
    private string _folder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that records the tasks the scheduler adds
    /// </summary>
    private sealed class RecordingQueueRunnerService : IQueueRunnerService
    {
        public ConcurrentQueue<IQueuedTask> Added { get; } = new();

        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => Added.ToList();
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
        public Task<IBasicResults?> RunImmediatelyAsync(IQueuedTask task) => Task.FromResult<IBasicResults?>(null);
        public Task<IList<IQueuedTask>> RemoveWaitingTasksAsync() => Task.FromResult<IList<IQueuedTask>>([]);
        public Task<bool> RemoveWaitingTaskAsync(long taskId) => Task.FromResult(false);
        public bool MoveWaitingTask(long taskId, int position) => false;
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-destination-connected-test-{Guid.NewGuid()}");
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

    private Backup SaveBackup(string name, string targetUrl, bool runWhenConnected, bool enabled = true)
    {
        var settings = new List<ISetting> { new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty } };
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
            Enabled = enabled,
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
        return backup;
    }

    [Test]
    public void ABackupRunsWhenItsDestinationIsConnectedAndOnlyThen()
    {
        var watched = SaveBackup("watched", "file:///drive-e/backup", runWhenConnected: true);
        SaveBackup("not watched", "file:///drive-f/backup", runWhenConnected: false);
        SaveBackup("disabled", "file:///drive-g/backup", runWhenConnected: true, enabled: false);
        SaveBackup("remote", "s3://bucket/backup", runWhenConnected: true);

        var connected = new HashSet<string>();
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: (url, _) => connected.Contains(url));

        Assert.Multiple(() =>
        {
            Assert.That(scheduler.QueueRunsOnConnectedDestinations(), Is.True, "a backup waits for its destination");
            Assert.That(queue.Added, Is.Empty, "nothing is connected");

            // Every drive is connected now
            connected.UnionWith(["file:///drive-e/backup", "file:///drive-f/backup", "file:///drive-g/backup", "s3://bucket/backup"]);
            scheduler.QueueRunsOnConnectedDestinations();
            Assert.That(queue.Added.Select(x => x.BackupID), Is.EqualTo(new[] { watched.ID }), "only the enabled backup that asks for it runs");

            // Still connected: the backup does not run again
            scheduler.QueueRunsOnConnectedDestinations();
            Assert.That(queue.Added, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ABackupRunsAgainAfterItsDestinationWasDisconnected()
    {
        var watched = SaveBackup("watched", "file:///drive-e/backup", runWhenConnected: true);
        var connected = false;
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: (_, _) => connected);

        scheduler.QueueRunsOnConnectedDestinations();
        connected = true;
        scheduler.QueueRunsOnConnectedDestinations();
        queue.Added.Clear();

        connected = false;
        scheduler.QueueRunsOnConnectedDestinations();
        connected = true;
        scheduler.QueueRunsOnConnectedDestinations();

        Assert.That(queue.Added.Select(x => x.BackupID), Is.EqualTo(new[] { watched.ID }));
    }

    [Test]
    public void ADestinationThatIsConnectedWhenFirstCheckedDoesNotStartABackup()
    {
        SaveBackup("watched", "file:///drive-e/backup", runWhenConnected: true);
        var queue = new RecordingQueueRunnerService();
        var scheduler = new Scheduler(_connection, queue, isDestinationAvailable: (_, _) => true);

        scheduler.QueueRunsOnConnectedDestinations();
        scheduler.QueueRunsOnConnectedDestinations();

        Assert.That(queue.Added, Is.Empty);
    }

    [Test]
    public void NoBackupIsWatchedWithoutTheOption()
    {
        SaveBackup("not watched", "file:///drive-f/backup", runWhenConnected: false);
        var scheduler = new Scheduler(_connection, new RecordingQueueRunnerService(), isDestinationAvailable: (_, _) => true);

        Assert.That(scheduler.QueueRunsOnConnectedDestinations(), Is.False, "the destinations need not be checked");
    }

    [Test]
    public void TheOptionIsNotPassedToTheBackup()
    {
        var options = new Dictionary<string, string?> { [Scheduler.RUN_WHEN_DESTINATION_CONNECTED_OPTION] = "true" };
        Scheduler.RemoveSchedulerOptions(options);
        Assert.That(options, Is.Empty);
    }

    private string Folder(params string[] parts) => Path.Combine([_folder, .. parts]);

    private static string Url(string path) => "file://" + path;

    [Test]
    public void AFolderIsAvailableWhenItExists()
    {
        var target = Folder("target");
        Assert.That(DestinationAvailability.IsAvailable(Url(target), new Dictionary<string, string?>()), Is.False);

        Directory.CreateDirectory(target);
        Assert.That(DestinationAvailability.IsAvailable(Url(target), new Dictionary<string, string?>()), Is.True);
    }

    [Test]
    public void WithAMarkerTheFolderMustHoldIt()
    {
        var target = Folder("target");
        Directory.CreateDirectory(target);
        var options = new Dictionary<string, string?> { ["alternate-destination-marker"] = "backup-disk.txt" };

        Assert.That(DestinationAvailability.IsAvailable(Url(target), options), Is.False, "another drive at the same path");

        File.WriteAllText(Path.Combine(target, "backup-disk.txt"), "");
        Assert.That(DestinationAvailability.IsAvailable(Url(target), options), Is.True);
    }

    [Test]
    public void AnAlternatePathIsAvailableToo()
    {
        var other = Folder("other");
        Directory.CreateDirectory(other);
        var options = new Dictionary<string, string?> { ["alternate-target-paths"] = Folder("missing") + Path.PathSeparator + other };

        Assert.That(DestinationAvailability.IsAvailable(Url(Folder("target")), options), Is.True);
    }

    [Test]
    [Platform("Win")]
    public void AnyDriveLetterIsTried()
    {
        // "*:" stands for every drive; the drives are given, as the test cannot add one
        var root = Path.GetPathRoot(_folder)!;
        var relative = _folder[root.Length..];
        var target = Folder("target");
        Directory.CreateDirectory(target);
        var options = new Dictionary<string, string?>
        {
            ["alternate-target-paths"] = "*:" + Path.DirectorySeparatorChar + Path.Combine(relative, "target"),
        };

        Assert.That(DestinationAvailability.IsAvailable(Url(Folder("missing")), options, ["Q:\\", root]), Is.True,
            "the drive letter of the folder is found among the drives");
    }

    [Test]
    public void OnlyALocalFolderIsChecked()
    {
        Assert.That(DestinationAvailability.IsLocalFolder("file:///backup"), Is.True);
        Assert.That(DestinationAvailability.IsLocalFolder("s3://bucket/backup"), Is.False);
        Assert.That(DestinationAvailability.IsLocalFolder(""), Is.False);
        Assert.That(DestinationAvailability.IsAvailable("s3://bucket/backup", new Dictionary<string, string?>()), Is.False);
    }
}
