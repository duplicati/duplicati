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
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup started by hand recreates a missing or empty local database, unless the option
/// is set on the backup or in the server-wide settings
/// </summary>
[TestFixture]
public class ManualBackupOptionsTests
{
    private const string Option = "auto-recreate-missing-db";

    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-manual-backup-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });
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

    private static Backup MakeBackup(params (string Name, string Value)[] settings)
        => new Backup
        {
            ID = "1",
            Name = "test",
            TargetURL = "file://test",
            Sources = [],
            Settings = settings.Select(s => (ISetting)new Setting { Name = s.Name, Value = s.Value, Filter = string.Empty }).ToArray()
        };

    [Test]
    public void ABackupStartedByHandRecreatesTheDatabase()
    {
        var options = Runner.GetManualBackupOptions(_connection, MakeBackup());

        Assert.That(options, Is.Not.Null);
        Assert.That(options![Option], Is.EqualTo("true"));
    }

    [Test]
    public void TheTaskOfABackupStartedByHandHasTheOption()
    {
        var backup = MakeBackup();
        var task = Runner.CreateTask(Duplicati.Server.Serialization.DuplicatiOperation.BackupOrSync, backup, Runner.GetManualBackupOptions(_connection, backup));

        Assert.That(task.ExtraOptions![Option], Is.EqualTo("true"));
    }

    [TestCase("--auto-recreate-missing-db")]
    [TestCase("auto-recreate-missing-db")]
    public void TheOptionOfTheBackupIsLeftAsItIs(string name)
        => Assert.That(Runner.GetManualBackupOptions(_connection, MakeBackup((name, "false"))), Is.Null);

    [Test]
    public void TheServerWideOptionIsLeftAsItIs()
    {
        _connection.Settings = [new Setting { Name = "--" + Option, Value = "false", Filter = "" }];

        Assert.That(Runner.GetManualBackupOptions(_connection, MakeBackup()), Is.Null);
    }

    [Test]
    public void ASyncJobDoesNotGetTheOption()
    {
        var backup = MakeBackup();
        backup.OperationType = Duplicati.Server.Serialization.OperationType.Sync;

        Assert.That(Runner.GetManualBackupOptions(_connection, backup), Is.Null);
    }
}
