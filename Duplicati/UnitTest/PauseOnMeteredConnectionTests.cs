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
/// With the "pause-on-metered-connection" setting, the server pauses, transfers included, when
/// the connection becomes metered, and resumes when it is no longer metered (#5482). A pause or
/// resume from the user is not undone.
/// The state of the connection is given by the test; the timer of the server can check it too,
/// so the tests look at the state of the server, which is the same whoever checked.
/// </summary>
public class PauseOnMeteredConnectionTests
{
    private string _folder = null!;
    private Connection _connection = null!;
    private bool? _metered;

    private sealed class IdleQueueRunnerService : IQueueRunnerService
    {
        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => new();
        public bool GetIsActive() => false;
        public CachedTaskResult? GetCachedTaskResults(long taskID) => null;
        public long AddTask(IQueuedTask task) => 0;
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
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-pause-metered-{Guid.NewGuid()}");
        Directory.CreateDirectory(_folder);
        var databasePath = Path.Combine(_folder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var db = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(db, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(db, true, null, _folder, () => { });
        _connection.ApplicationSettings.PauseOnMeteredConnection = true;
        _metered = false;
    }

    [TearDown]
    public void TearDown()
    {
        _connection.Dispose();
        try { Directory.Delete(_folder, true); } catch { }
    }

    private LiveControls CreateLiveControls()
        => new LiveControls(_connection, () => _metered);

    /// <summary>
    /// Sets the state of the connection and lets the server check it
    /// </summary>
    private void SetMetered(LiveControls liveControls, bool? metered)
    {
        _metered = metered;
        liveControls.ApplyMeteredConnection();
    }

    private static void AssertRunning(LiveControls liveControls, string message)
        => Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Running), message);

    private static void AssertPaused(LiveControls liveControls, string message)
        => Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Paused), message);

    [Test]
    public void TheServerPausesOnAMeteredConnectionAndResumesAfterIt()
    {
        var liveControls = CreateLiveControls();
        var events = new List<LiveControls.LiveControlEvent>();
        liveControls.StateChanged = events.Add;

        SetMetered(liveControls, false);
        AssertRunning(liveControls, "The server should run on a connection that is not metered");

        SetMetered(liveControls, true);
        AssertPaused(liveControls, "The server should pause when the connection becomes metered");
        Assert.That(liveControls.TransfersPaused, Is.True, "The transfers should be paused too");
        Assert.That(liveControls.EstimatedPauseEnd.Ticks, Is.Zero, "The pause should last until the connection is no longer metered");
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].PausedForMeteredConnection, Is.True);

        SetMetered(liveControls, false);
        AssertRunning(liveControls, "The server should resume when the connection is no longer metered");
        Assert.That(liveControls.TransfersPaused, Is.False);
    }

    [Test]
    public void WithoutTheSettingTheServerRunsOnAMeteredConnection()
    {
        _connection.ApplicationSettings.PauseOnMeteredConnection = false;
        var liveControls = CreateLiveControls();

        SetMetered(liveControls, true);

        AssertRunning(liveControls, "The server should not pause without the setting");
    }

    [Test]
    public void TurningTheSettingOffResumesThePause()
    {
        var liveControls = CreateLiveControls();
        SetMetered(liveControls, true);
        AssertPaused(liveControls, "The server should pause on a metered connection");

        _connection.ApplicationSettings.PauseOnMeteredConnection = false;
        liveControls.ApplyMeteredConnection();

        AssertRunning(liveControls, "The server should resume when the setting is turned off");
    }

    [Test]
    public void AnUnknownStateKeepsTheServerAsItIs()
    {
        var liveControls = CreateLiveControls();
        SetMetered(liveControls, true);

        SetMetered(liveControls, null);
        AssertPaused(liveControls, "The server should stay paused while the state of the connection is not known");

        SetMetered(liveControls, false);
        AssertRunning(liveControls, "The server should resume when the connection is known not to be metered");
    }

    [Test]
    public void APauseFromTheUserIsNotResumed()
    {
        var liveControls = CreateLiveControls();
        liveControls.Pause(false);

        SetMetered(liveControls, true);
        SetMetered(liveControls, false);

        AssertPaused(liveControls, "A pause from the user should not be resumed when the connection is no longer metered");
        Assert.That(liveControls.TransfersPaused, Is.False, "The pause from the user should be kept as it is");
    }

    [Test]
    public void APauseFromTheUserTakesOverThePauseForTheConnection()
    {
        var liveControls = CreateLiveControls();
        SetMetered(liveControls, true);

        liveControls.Pause(false);
        SetMetered(liveControls, false);

        AssertPaused(liveControls, "The pause the user set should last after the connection is no longer metered");
    }

    [Test]
    public void TheServerPausesWhenAnEarlierPauseEndsOnAMeteredConnection()
    {
        var liveControls = CreateLiveControls();
        liveControls.Pause(false);
        SetMetered(liveControls, true);

        liveControls.Resume();
        liveControls.ApplyMeteredConnection();

        AssertPaused(liveControls, "The server should pause once the earlier pause ends on a metered connection");
        Assert.That(liveControls.TransfersPaused, Is.True);
    }

    [Test]
    public void AResumeOnAMeteredConnectionLastsUntilTheConnectionIsMeteredAgain()
    {
        var liveControls = CreateLiveControls();
        SetMetered(liveControls, true);

        liveControls.Resume();
        liveControls.ApplyMeteredConnection();
        AssertRunning(liveControls, "A resume from the user should last while the connection stays metered");

        SetMetered(liveControls, false);
        SetMetered(liveControls, true);
        AssertPaused(liveControls, "The server should pause when the connection becomes metered again");
    }

    [Test]
    public void APauseForAMeteredConnectionIsNotStoredForTheNextStart()
    {
        var liveControls = CreateLiveControls();
        var queue = new IdleQueueRunnerService();
        liveControls.StateChanged = e => Duplicati.Server.Program.LiveControl_StateChanged(queue, _connection, new EventPollNotify(), null!, e);

        SetMetered(liveControls, true);
        AssertPaused(liveControls, "The server should pause on a metered connection");
        Assert.That(_connection.ApplicationSettings.PausedUntil, Is.Null,
            "A pause stored with no end would keep the server paused after a restart on a connection that is not metered");

        // A pause from the user is stored as before
        liveControls.Pause(false);
        Assert.That(_connection.ApplicationSettings.PausedUntil, Is.Not.Null);
        Assert.That(_connection.ApplicationSettings.PausedUntil!.Value.Ticks, Is.Zero);
    }
}
