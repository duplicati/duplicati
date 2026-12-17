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
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.RestAPI;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The runner sends progress updates while a task runs. They were never told to stop: after the task
/// had finished, one more was sent, and the loop then ended with an unobserved exception in the log.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ProgressUpdatesStopTests : BasicSetupHelper
{
    private string _serverFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task CreateServerDatabaseAsync()
    {
        _serverFolder = Path.Combine(Path.GetTempPath(), $"duplicati-progress-updates-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_serverFolder);
        var databasePath = Path.Combine(_serverFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _serverFolder, () => { });
    }

    [TearDown]
    public void RemoveServerDatabase()
    {
        _connection?.Dispose();
        try { Directory.Delete(_serverFolder, true); }
        catch { }
    }

    /// <summary>
    /// Application settings where nothing is set
    /// </summary>
    public class EmptySettings : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void) ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }

    private Runner.IRunnerData CreateBackupTask()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "data");
        var backup = new Backup
        {
            Name = "Progress updates",
            Description = "",
            Tags = [],
            TargetURL = "file://" + TARGETFOLDER,
            Sources = [DATAFOLDER],
            Settings = [new Setting { Name = "no-encryption", Value = "true", Filter = "" }],
            Filters = [],
            Metadata = new Dictionary<string, string>()
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, null);
        return Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("Targeted")]
    public async Task NoProgressIsSentAfterTheTaskHasFinishedAsync(bool backup)
    {
        // The custom task runs past the first regular update, so the updates are known to be sent
        var task = backup
            ? CreateBackupTask()
            : Runner.CreateCustomTask(_ => Thread.Sleep(Library.Main.ProgressReporting.Interval * 1.5));

        var updates = 0;
        var events = new EventPollNotify();
        events.ProgressUpdate += (_, _) => Interlocked.Increment(ref updates);

        var result = await Runner.RunAsync(_connection, events, new NotificationUpdateService(), new ProgressStateProviderService(), DispatchProxy.Create<IApplicationSettings, EmptySettings>(), null, task, true);

        var updatesWhenFinished = Volatile.Read(ref updates);
        if (backup)
            Assert.That(result?.ParsedResult, Is.EqualTo(ParsedResultType.Success));
        else
            Assert.That(updatesWhenFinished, Is.GreaterThanOrEqualTo(4), "The start, a regular update, the last progress and the end");

        await Task.Delay(Library.Main.ProgressReporting.Interval * 2.5);
        Assert.That(Volatile.Read(ref updates), Is.EqualTo(updatesWhenFinished), "Progress was sent after the task had finished");
    }
}
