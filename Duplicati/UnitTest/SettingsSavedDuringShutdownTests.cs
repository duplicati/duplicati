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
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.RestAPI;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server stops its services before the last background threads are gone. The update check
/// saves the time of its check on such a thread, and the exception from the disposed services
/// was unhandled there, which ended the process (and a whole test run in CI).
/// </summary>
[TestFixture]
[Category("Server")]
public class SettingsSavedDuringShutdownTests
{
    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-settings-shutdown-test-{Guid.NewGuid()}");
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
        }
    }

    [Test]
    public void ASettingIsSavedAfterTheServicesAreGone()
    {
        var services = new ServiceCollection()
            .AddSingleton<INotificationUpdateService>(new NotificationUpdateService())
            .AddSingleton(new EventPollNotify())
            .BuildServiceProvider();
        _connection.SetServiceProvider(services);
        services.Dispose();

        // What the update check does on its own thread
        var checkedAt = new DateTime(2026, 12, 31, 5, 0, 0, DateTimeKind.Utc);
        Assert.DoesNotThrow(() => _connection.ApplicationSettings.LastUpdateCheck = checkedAt);
        Assert.That(_connection.ApplicationSettings.LastUpdateCheck, Is.EqualTo(checkedAt));
    }
}
