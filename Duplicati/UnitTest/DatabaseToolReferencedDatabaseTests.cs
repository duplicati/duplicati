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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.CommandLine.DatabaseTool;
using Duplicati.CommandLine.DatabaseTool.Commands;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation;
using Duplicati.Library.Main.Operation.RemoteSynchronization;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The cleanup command deletes the databases that nothing refers to. These tests check
/// that it finds every way a database is referred to, and that it deletes nothing when it
/// cannot read the references.
/// </summary>
[TestFixture]
[Category("DatabaseTool")]
public class DatabaseToolReferencedDatabaseTests
{
    private const string LocalSchema = @"
        CREATE TABLE ""Version"" (""ID"" INTEGER PRIMARY KEY, ""Version"" INTEGER NOT NULL);
        INSERT INTO ""Version"" (""Version"") VALUES (12);
        CREATE TABLE ""Remotevolume"" (""ID"" INTEGER PRIMARY KEY, ""Name"" TEXT NOT NULL);
    ";

    private const string SyncSchema = @"
        CREATE TABLE ""Version"" (""ID"" INTEGER PRIMARY KEY, ""Version"" INTEGER NOT NULL);
        INSERT INTO ""Version"" (""Version"") VALUES (1);
        CREATE TABLE ""RemoteInventory"" (""ID"" INTEGER PRIMARY KEY, ""Name"" TEXT NOT NULL);
    ";

    private Library.Utility.TempFolder m_folder = null!;

    private string DataFolder => Path.GetFullPath((string)m_folder);

    [SetUp]
    public void SetUp()
        => m_folder = new Library.Utility.TempFolder();

    [TearDown]
    public void TearDown()
        => m_folder.Dispose();

    /// <summary>
    /// Creates a database in the data folder, and returns its path
    /// </summary>
    private async Task<string> CreateAsync(string name, string schema = LocalSchema)
    {
        var path = Path.Combine(DataFolder, name);
        await using var con = await SQLiteLoader.LoadConnectionAsync(path);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = schema;
        await cmd.ExecuteNonQueryAsync();
        return path;
    }

    /// <summary>
    /// Creates the server database with a single backup
    /// </summary>
    /// <param name="dbpath">The path stored for the backup</param>
    /// <param name="options">The advanced options of the backup</param>
    private async Task CreateServerDatabaseAsync(string dbpath, params (string Name, string Value)[] options)
    {
        var path = Path.Combine(DataFolder, Library.AutoUpdater.DataFolderManager.SERVER_DATABASE_FILENAME);
        await using var con = await SQLiteLoader.LoadConnectionAsync(path);
        DatabaseUpgrader.UpgradeDatabase(con, path, typeof(DatabaseSchemaMarker));
        await using var cmd = con.CreateCommand();
        cmd.CommandText = @"INSERT INTO ""Backup"" (""ID"", ""Name"", ""Tags"", ""TargetURL"", ""DBPath"") VALUES (1, 'Job', '', 'file://x', @Path)";
        cmd.Parameters.AddWithValue("@Path", dbpath);
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = @"INSERT INTO ""Option"" (""BackupID"", ""Filter"", ""Name"", ""Value"") VALUES (1, '', @Name, @Value)";
        foreach (var (name, value) in options)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Value", value);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Adds an additional destination to the backup in the server database
    /// </summary>
    /// <param name="options">The options of the destination, as JSON</param>
    private async Task AddAdditionalDestinationAsync(string options)
    {
        var path = Path.Combine(DataFolder, Library.AutoUpdater.DataFolderManager.SERVER_DATABASE_FILENAME);
        await using var con = await SQLiteLoader.LoadConnectionAsync(path);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = @"INSERT INTO ""BackupTargetUrl"" (""BackupID"", ""TargetUrlKey"", ""TargetURL"", ""Options"") VALUES (1, 'key', 'file://second', @Options)";
        cmd.Parameters.AddWithValue("@Options", options);
        await cmd.ExecuteNonQueryAsync();
    }

    private Task WriteDbConfigAsync(string databasePath)
        => File.WriteAllTextAsync(Path.Combine(DataFolder, "dbconfig.json"), System.Text.Json.JsonSerializer.Serialize(new[] {
            new { Type = "file", Server = "", Path = "x", Prefix = "duplicati", Username = (string?)null, Port = -1, Databasepath = databasePath, ParameterFile = (string?)null, IsSyncDb = false }
        }));

    private Task<int> CleanupAsync()
        => Program.MainAsync(["cleanup", "--datafolder", DataFolder, "--force"]);

    /// <summary>
    /// Gets the name of the sync database a destination of a job uses
    /// </summary>
    private static string SyncDatabaseName(string jobDatabase, string url)
        => Path.GetFileName(RemoteSyncConfig.LocateSyncDatabase(
            new RemoteReplicationTarget(url, [], null, false, false), new Options(new Dictionary<string, string?>()), jobDatabase));

    [Test]
    public async Task KeepsTheSyncDatabaseOfAnAdditionalDestinationAsync([Values] bool fromServer)
    {
        var job = await CreateAsync("JOBJOBJOBA.sqlite");
        var sync = await CreateAsync(SyncDatabaseName(job, "file://second"), SyncSchema);
        var leftover = await CreateAsync(SyncDatabaseName(Path.Combine(DataFolder, "GONEGONEGO.sqlite"), "file://second"), SyncSchema);
        if (fromServer)
            await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite");
        else
            await WriteDbConfigAsync(job);

        Assert.That(await CleanupAsync(), Is.EqualTo(0));

        Assert.That(File.Exists(job), Is.True, "the database of the job");
        Assert.That(File.Exists(sync), Is.True, "the sync database of the job");
        Assert.That(File.Exists(leftover), Is.False, "the sync database of a job that is gone");
    }

    [Test]
    public async Task KeepsTheDatabaseFromTheDbPathOptionAsync()
    {
        var used = await CreateAsync("my-backup.sqlite");
        var sync = await CreateAsync(SyncDatabaseName(used, "file://second"), SyncSchema);
        var unused = await CreateAsync("OTHEROTHER.sqlite");
        await CreateServerDatabaseAsync("NEVERMADEX.sqlite", ("--dbpath", used));

        Assert.That(await CleanupAsync(), Is.EqualTo(0));

        Assert.That(File.Exists(used), Is.True, "the database named by --dbpath");
        Assert.That(File.Exists(sync), Is.True, "the sync database next to it");
        Assert.That(File.Exists(unused), Is.False, "a database that nothing refers to");
    }

    [Test]
    public async Task KeepsTheSyncDatabaseNamedInTheConfigurationAsync([Values] bool inFile)
    {
        var sync = await CreateAsync("named.sqlite", SyncSchema);
        var config = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> {
            ["destinations"] = new[] { new Dictionary<string, object> { ["url"] = "file://second", ["sync-database-path"] = sync } }
        });
        if (inFile)
        {
            var file = Path.Combine(DataFolder, "sync.json");
            await File.WriteAllTextAsync(file, config);
            config = file;
        }
        await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite", ("--remote-sync-json-config", config));

        Assert.That(await CleanupAsync(), Is.EqualTo(0));
        Assert.That(File.Exists(sync), Is.True);
    }

    [Test]
    public async Task KeepsTheSyncDatabaseNamedByAnAdditionalDestinationAsync()
    {
        var sync = await CreateAsync("named.sqlite", SyncSchema);
        var unused = await CreateAsync("other.sqlite", SyncSchema);
        await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite");
        await AddAdditionalDestinationAsync(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { ["sync-database-path"] = sync, ["force"] = true }));

        Assert.That(await CleanupAsync(), Is.EqualTo(0));

        Assert.That(File.Exists(sync), Is.True, "the sync database the destination names");
        Assert.That(File.Exists(unused), Is.False, "a sync database that nothing refers to");
    }

    [Test]
    public async Task KeepsTheDatabaseWithARelativePathInTheDataFolderAsync()
    {
        var used = await CreateAsync("my-backup.sqlite");
        await CreateServerDatabaseAsync("NEVERMADEX.sqlite", ("--dbpath", "my-backup.sqlite"));

        Assert.That(await CleanupAsync(), Is.EqualTo(0));
        Assert.That(File.Exists(used), Is.True);
    }

    [Test]
    public async Task DeletesNothingWhenASyncConfigurationCannotBeReadAsync([Values] bool inAdditionalDestination)
    {
        var job = await CreateAsync("JOBJOBJOBA.sqlite");
        var other = await CreateAsync("OTHEROTHER.sqlite");
        var used = await CreateAsync("my-backup.sqlite");
        if (inAdditionalDestination)
        {
            await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite", ("--dbpath", used));
            await AddAdditionalDestinationAsync("{ not json");
        }
        else
        {
            // The configuration is read before the option that names the database
            await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite", ("--remote-sync-json-config", Path.Combine(DataFolder, "missing.json")), ("--dbpath", used));
        }

        Assert.That(await CleanupAsync(), Is.Not.EqualTo(0));
        Assert.That(File.Exists(other), Is.True, "nothing is deleted");

        // The upgrade still finds the databases that could be read
        var found = await Helper.FindAllDatabasesAsync([], DataFolder, false);
        Assert.That(found, Is.SupersetOf(new[] { job, used }));
    }

    [Test]
    public async Task ReadsAServerDatabaseWithoutAdditionalDestinationsAsync()
    {
        var job = await CreateAsync("JOBJOBJOBA.sqlite");
        var unused = await CreateAsync("OTHEROTHER.sqlite");
        await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite");
        var path = Path.Combine(DataFolder, Library.AutoUpdater.DataFolderManager.SERVER_DATABASE_FILENAME);
        await using (var con = await SQLiteLoader.LoadConnectionAsync(path))
        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = @"DROP TABLE ""BackupTargetUrl""";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.That(await CleanupAsync(), Is.EqualTo(0));
        Assert.That(File.Exists(job), Is.True);
        Assert.That(File.Exists(unused), Is.False);
    }

    [TestCase("dbconfig.json")]
    [TestCase("Duplicati-server.sqlite")]
    public async Task DeletesNothingWhenTheReferencesCannotBeReadAsync(string unreadable)
    {
        var job = await CreateAsync("JOBJOBJOBA.sqlite");
        await File.WriteAllTextAsync(Path.Combine(DataFolder, unreadable), new string('x', 5000));

        Assert.That(await CleanupAsync(), Is.Not.EqualTo(0));
        Assert.That(File.Exists(job), Is.True);
    }

    [Test]
    public async Task FindsTheDatabasesToUpgradeAsync()
    {
        var stored = await CreateAsync("JOBJOBJOBA.sqlite");
        var used = await CreateAsync("my-backup.sqlite");
        var sync = await CreateAsync(SyncDatabaseName(used, "file://second"), SyncSchema);
        await CreateServerDatabaseAsync("JOBJOBJOBA.sqlite", ("--dbpath", used));

        var found = await Helper.FindAllDatabasesAsync([], DataFolder, false);
        Assert.That(found, Is.SupersetOf(new[] { stored, used, sync }));
    }
}
