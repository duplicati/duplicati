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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;
using UpdateInfo = Duplicati.Library.AutoUpdater.UpdateInfo;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that an update found by the update check is installed without asking when the
/// "auto-install-updates" setting is on, and only once no task is running
/// </summary>
[TestFixture]
[Category("UpdateInstall")]
public class AutoInstallUpdateTests
{
    /// <summary>
    /// The time to wait for something that is expected to happen
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The time to wait before concluding that nothing is installed
    /// </summary>
    private static readonly TimeSpan QuietTime = TimeSpan.FromMilliseconds(500);

    private string _tempDataFolder = null!;
    private Connection _connection = null!;
    private FakeApplicationSettings _applicationSettings = null!;
    private FakeQueueRunnerService _queue = null!;
    private UpdatePollThread _poller = null!;
    private readonly List<string?> _installed = new();
    private readonly SemaphoreSlim _installStarted = new(0);

    /// <summary>
    /// A newer update with a package for the installation running the tests
    /// </summary>
    private static readonly UpdateInfo Update = new(
        MinimumCompatibleVersion: 0,
        IncompatibleUpdateUrl: null,
        Displayname: "Duplicati 99.0.0.0",
        Version: "99.0.0.0",
        ReleaseTime: DateTime.UtcNow,
        ReleaseType: "stable",
        UpdateSeverity: null,
        ChangeInfo: null,
        PackageUpdaterVersion: 0,
        Packages: [new PackageEntry(["http://127.0.0.1/package"], 1, "", "", UpdaterManager.PackageTypeId)],
        GenericUpdatePageUrl: "");

    /// <summary>
    /// Application settings that do not touch the data folder of the computer running the tests
    /// </summary>
    private sealed class FakeApplicationSettings : IApplicationSettings
    {
        private readonly CancellationTokenSource _exit = new();
        public FakeApplicationSettings(string dataFolder) => DataFolder = dataFolder;
        public bool SettingsEncryptionKeyProvidedExternally { get; set; }
        public Action? StartOrStopUsageReporter { get; set; }
        public string DataFolder { get; }
        public string Origin { get; set; } = "Server";
        public CancellationToken ApplicationExit => _exit.Token;
        public void SignalApplicationExit() => _exit.Cancel();
        public ISecretProvider? SecretProvider { get; set; }
        public ISecretProvider? DefaultSecretProvider { get; set; }
    }

    /// <summary>
    /// A task that only carries an ID
    /// </summary>
    private sealed class FakeQueuedTask : IQueuedTask
    {
        public long TaskID { get; set; }
        public string? BackupID { get; set; }
        public DuplicatiOperation Operation { get; set; }
        public Func<Task>? OnStarting { get; set; }
        public Func<Exception?, Task>? OnFinished { get; set; }
        public DateTime? TaskStarted { get; set; }
        public DateTime? TaskFinished { get; set; }

        public int ThrottleShares { get; set; } = 1;
        public Task UpdateThrottleSpeedsAsync(string? uploadSpeed, string? downloadSpeed) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task AbortAsync() => Task.CompletedTask;
        public Task PauseAsync(bool alsoTransfers) => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// Queue runner where the test decides whether a task is running
    /// </summary>
    private sealed class FakeQueueRunnerService : IQueueRunnerService
    {
        private volatile IQueuedTask? _current;
        private volatile IQueuedTask? _sideBySide;

        public void SetRunning(IQueuedTask? task) => _current = task;

        /// <summary>
        /// Sets a task that runs beside the one in the queue's slot, as a task started side by side would
        /// </summary>
        public void SetRunningSideBySide(IQueuedTask? task) => _sideBySide = task;

        public IReadOnlyList<IQueuedTask> GetActiveTasks()
            => new[] { _current, _sideBySide }.OfType<IQueuedTask>().ToList();

        public IQueuedTask? GetCurrentTask() => _current;
        public List<IQueuedTask> GetCurrentTasks() => [];
        public bool GetIsActive() => GetCurrentTask() != null;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => AddTask(task, false);
        public long AddTask(IQueuedTask task, bool skipQueue) => task.TaskID;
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
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-autoinstall-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        _applicationSettings = new FakeApplicationSettings(_tempDataFolder);
        _queue = new FakeQueueRunnerService();
        _installed.Clear();

        _poller = new UpdatePollThread(_connection, new EventPollNotify())
        {
            CheckForUpdate = _ => (Update, null)
        };
    }

    [TearDown]
    public void TearDown()
    {
        _poller?.Terminate();
        _applicationSettings?.SignalApplicationExit();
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
    /// Creates the install service, recording the installs instead of downloading anything
    /// </summary>
    private UpdateInstallService CreateService(bool supported = true)
        => new(_connection, _poller, _queue, new LiveControls(_connection), _applicationSettings,
            supported ? new UpdateInstallSupport(true, null, "zip") : new UpdateInstallSupport(false, "Docker images are updated by pulling a new image", "docker"),
            (update, package, token) =>
            {
                lock (_installed)
                    _installed.Add(update.Version);
                _installStarted.Release();
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(50));

    /// <summary>
    /// Runs one update check on the poll thread and waits for it to finish
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        _poller.Init(false);
        _poller.CheckNow();

        var deadline = DateTime.UtcNow + Timeout;
        while (_poller.LastCheckFinished == null)
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "The update check should finish");
            await Task.Delay(20);
        }
        Assert.That(_connection.ApplicationSettings.UpdatedVersion?.Version, Is.EqualTo(Update.Version), "The check should record the update");
    }

    private List<string?> Installed
    {
        get { lock (_installed) return [.. _installed]; }
    }

    [Test]
    public async Task AFoundUpdateIsInstalledWhenAutomaticInstallsAreOn()
    {
        _connection.ApplicationSettings.AutoInstallUpdates = true;
        CreateService();

        await CheckForUpdatesAsync();

        Assert.That(await _installStarted.WaitAsync(Timeout), Is.True, "The update should be installed");
        Assert.That(Installed, Is.EqualTo(new[] { Update.Version }));
    }

    [Test]
    public async Task AFoundUpdateIsOnlyOfferedByDefault()
    {
        Assert.That(_connection.ApplicationSettings.AutoInstallUpdates, Is.False, "Automatic installs should be off by default");
        CreateService();

        await CheckForUpdatesAsync();

        Assert.That(await _installStarted.WaitAsync(QuietTime), Is.False, "The update should not be installed");
        Assert.That(Installed, Is.Empty);
    }

    [Test]
    public async Task TheInstallWaitsForTheRunningTask()
    {
        _connection.ApplicationSettings.AutoInstallUpdates = true;
        _queue.SetRunning(new FakeQueuedTask { TaskID = 1 });
        CreateService();

        await CheckForUpdatesAsync();

        Assert.That(await _installStarted.WaitAsync(QuietTime), Is.False, "The update should not be installed while a task runs");

        _queue.SetRunning(null);
        Assert.That(await _installStarted.WaitAsync(Timeout), Is.True, "The update should be installed once the task has finished");
        Assert.That(Installed, Is.EqualTo(new[] { Update.Version }));
    }

    [Test]
    public async Task TheInstallWaitsForATaskRunningSideBySide()
    {
        _connection.ApplicationSettings.AutoInstallUpdates = true;
        _queue.SetRunningSideBySide(new FakeQueuedTask { TaskID = 2 });
        CreateService();

        await CheckForUpdatesAsync();

        Assert.That(await _installStarted.WaitAsync(QuietTime), Is.False, "The update should not be installed while a task runs side by side");

        _queue.SetRunningSideBySide(null);
        Assert.That(await _installStarted.WaitAsync(Timeout), Is.True, "The update should be installed once the task has finished");
    }

    [Test]
    public async Task AnInstallationThatCannotInstallUpdatesIsLeftAlone()
    {
        _connection.ApplicationSettings.AutoInstallUpdates = true;
        CreateService(supported: false);

        await CheckForUpdatesAsync();

        Assert.That(await _installStarted.WaitAsync(QuietTime), Is.False, "The update should not be installed");
        Assert.That(Installed, Is.Empty);
    }
}
