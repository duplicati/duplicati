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
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// An error of the scheduler is written to the server log with the ID of the backup it concerns,
/// not with the ID of the schedule, which is a different number
/// </summary>
[TestFixture]
[Category("Scheduler")]
public class SchedulerErrorLogTests
{
    private string _folder = null!;
    private Connection _connection = null!;

    /// <summary>
    /// Queue runner that takes no tasks
    /// </summary>
    private sealed class EmptyQueueRunnerService : IQueueRunnerService
    {
        public IQueuedTask? GetCurrentTask() => null;
        public List<IQueuedTask> GetCurrentTasks() => [];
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
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-scheduler-errorlog-test-{Guid.NewGuid()}");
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

    private Backup SaveBackup(string name, Schedule? schedule)
    {
        var backup = new Backup
        {
            Name = name,
            Description = "",
            Tags = [],
            TargetURL = "file:///backup-" + name,
            Sources = ["Mock Source"],
            Settings = [new Setting { Name = "passphrase", Value = "secret", Filter = string.Empty }],
            Filters = [],
            Metadata = new Dictionary<string, string>(),
        };
        _connection.AddOrUpdateBackupAndSchedule(backup, schedule);
        return backup;
    }

    private List<(long BackupId, string Message)> ReadServerLog()
    {
        var rows = new List<(long, string)>();
        _connection.ExecuteWithCommand(cmd =>
        {
            cmd.CommandText = @"SELECT ""BackupID"", ""Message"" FROM ""ErrorLog""";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetInt64(0), reader.GetString(1)));
        });
        return rows;
    }

    [Test]
    public void AScheduleErrorIsLoggedWithTheIdOfItsBackup()
    {
        // The first backup has no schedule, so the ID of the schedule of the second backup is not the ID of that backup
        var first = SaveBackup("first", null);
        var second = SaveBackup("second", new Schedule
        {
            Tags = [],
            Time = DateTime.UtcNow.AddHours(-1),
            // A repetition that cannot be read, so the next run time cannot be found
            Repeat = "not-a-time",
            LastRun = new DateTime(0, DateTimeKind.Utc),
            Rule = string.Empty,
        });
        var schedule = _connection.Schedules.Single();
        Assert.That(schedule.ID.ToString(), Is.Not.EqualTo(second.ID), "the test needs a schedule ID that differs from the backup ID");

        var scheduler = new Scheduler(_connection, new EmptyQueueRunnerService());
        try
        {
            scheduler.Reschedule();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (ReadServerLog().Count == 0 && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
        }
        finally
        {
            scheduler.Terminate(true);
        }

        var rows = ReadServerLog().Where(x => x.Message == "Scheduler failed to find next date").ToList();
        Assert.That(rows, Is.Not.Empty, "the scheduler should log that it cannot find the next run time");
        Assert.That(rows.Select(x => x.BackupId).Distinct(), Is.EqualTo(new[] { long.Parse(second.ID!) }),
            "the error is logged for the backup of the schedule");
        Assert.That(first.ID, Is.Not.EqualTo(second.ID));
    }
}
