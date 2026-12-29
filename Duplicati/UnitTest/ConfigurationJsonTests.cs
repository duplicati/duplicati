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


using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.Library.RestAPI;
using Duplicati.Server.Database;
using Duplicati.Server.Serializable;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Endpoints.V1;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Pins the format of the exported backup configurations, which are kept by users and
/// have to be readable by later versions
/// </summary>
[TestFixture]
[Category("ImportExport")]
public class ConfigurationJsonTests
{
    private static T? Read<T>(string json) => Serializer.Deserialize<T>(new StringReader(json));

    private static string Write(object value)
    {
        using var sw = new StringWriter { NewLine = "\n" };
        Serializer.SerializeJson(sw, value, true);
        return sw.ToString().ReplaceLineEndings("\n");
    }

    private static ImportExportStructure Example() => new()
    {
        CreatedByVersion = "2.0.0.7",
        Schedule = new Schedule
        {
            ID = 3,
            Tags = ["ID=5"],
            Time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Repeat = "1D",
            LastRun = new DateTime(2026, 1, 1, 3, 4, 5, DateTimeKind.Utc),
            Rule = "AllowedWeekDays=Monday,Friday"
        },
        Backup = new Backup
        {
            ID = "5",
            Name = "日本 <a> & 'b' + \"c\"",
            Description = "",
            Tags = [],
            TargetURL = "file:///x?auth-username=a%40b&y=1",
            Sources = ["C:\\data\\"],
            Settings = [new Server.Serialization.Implementations.Setting { Filter = "", Name = "blocksize", Value = "1MB" }],
            Filters = [new Server.Serialization.Implementations.Filter { Order = 1, Include = false, Expression = "*.tmp" }],
        },
        DisplayNames = new() { ["C:\\data\\"] = "data" }
    };

    [Test]
    public void AnExportKeepsItsFormat()
    {
        var text = Write(Example());
        Assert.That(text, Does.StartWith("{\n  \"CreatedByVersion\": \"2.0.0.7\",\n  \"Schedule\": {\n    \"ID\": 3,\n"));
        // Kept readable, as users look into these files
        Assert.That(text, Does.Contain("日本 <a> & 'b' + \\\"c\\\""));
        Assert.That(text, Does.Contain("auth-username=a%40b&y=1"));

        using var doc = JsonDocument.Parse(text);
        var schedule = doc.RootElement.GetProperty("Schedule");
        Assert.That(schedule.GetProperty("Time").GetString(), Is.EqualTo("2026-01-02T03:04:05Z"));
        Assert.That(schedule.GetProperty("AllowedDays").EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "mon", "fri" }));

        var backup = doc.RootElement.GetProperty("Backup");
        Assert.That(backup.GetProperty("OperationType").GetString(), Is.EqualTo("Backup"));
        Assert.That(backup.GetProperty("DBPath").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(backup.GetProperty("Settings")[0].GetRawText().Replace(" ", "").Replace("\n", ""), Is.EqualTo("{\"Filter\":\"\",\"Name\":\"blocksize\",\"Value\":\"1MB\",\"Argument\":null}"));
        Assert.That(backup.GetProperty("Filters")[0].GetProperty("Expression").GetString(), Is.EqualTo("*.tmp"));
    }

    [Test]
    public void AnExportIsReadBack()
    {
        var text = Write(new[] { Example() });
        var read = Read<ImportExportStructure[]>(text)!.Single();
        Assert.That(Write(new[] { read }), Is.EqualTo(text));
        Assert.That(read.Schedule!.AllowedDays, Is.EqualTo(new[] { DayOfWeek.Monday, DayOfWeek.Friday }));
        Assert.That(read.Schedule.Time.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    /// <summary>
    /// A file can be written by hand, by a script or by an old version
    /// </summary>
    [Test]
    public void ALooselyWrittenConfigurationIsAccepted()
    {
        var read = Read<ImportExportStructure>("""
            {
              // Only what is needed
              "backup": {
                "ID": 7,
                "name": "loose",
                "targetURL": "file:///x",
                "ConnectionStringID": "12",
                "OperationType": "backup",
                "Enabled": "false",
                "DBPath": "/database.sqlite",
                "IsTemporary": true,
                "NoLongerUsed": { "x": [1] },
                "Sources": ["/data"],
                "Settings": [
                  { "Name": "number", "Value": 5 },
                  { "Name": "decimal", "Value": 1.50 },
                  { "Name": "switch", "Value": true },
                  { "Name": "none", "Value": null, "Argument": null },
                ],
                "Filters": [{ "Order": "2", "Include": 1, "Expression": "*.x" }],
                "Metadata": { "count": 3 }
              },
              "schedule": { "Repeat": "1D", "Time": "2026-01-02 03:04:05", "AllowedDays": ["mon", "Tuesday", "WED", "4"] }
            }
            """)!;

        Assert.Multiple(() =>
        {
            Assert.That(read.CreatedByVersion, Is.Null);
            Assert.That(read.Backup.ID, Is.EqualTo("7"));
            Assert.That(read.Backup.Name, Is.EqualTo("loose"));
            Assert.That(read.Backup.TargetURL, Is.EqualTo("file:///x"));
            Assert.That(read.Backup.ConnectionStringID, Is.EqualTo(12));
            Assert.That(read.Backup.Enabled, Is.False);
            Assert.That(read.Backup.DBPath, Is.EqualTo("/database.sqlite"));
            Assert.That(read.Backup.AdditionalTargetURLs, Is.Empty);
            Assert.That(read.Backup.Settings.Select(x => x.Value), Is.EqualTo(new[] { "5", "1.50", "true", null }));
            Assert.That(read.Backup.Filters.Single().Order, Is.EqualTo(2));
            Assert.That(read.Backup.Filters.Single().Include, Is.True);
            Assert.That(read.Backup.Metadata!["count"], Is.EqualTo("3"));
            Assert.That(read.Schedule!.Time, Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5)));
            Assert.That(read.Schedule.AllowedDays, Is.EqualTo(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LoadingConfigurationKeepsTheDatabasePathOnlyWhenRequested(bool keepDatabasePath)
    {
        using var folder = new Library.Utility.TempFolder();
        var filename = Path.Combine(folder, "config.json");
        const string databasePath = "/database.sqlite";
        File.WriteAllText(filename, """{ "Backup": { "Name": "loose", "DBPath": "/database.sqlite" } }""");

        var read = keepDatabasePath
            ? BackupImportExportHandler.LoadConfiguration(filename, false, () => "", keepDatabasePath: true)
            : BackupImportExportHandler.LoadConfiguration(filename, false, () => "");

        Assert.That(read.Backup.DBPath, Is.EqualTo(keepDatabasePath ? databasePath : null));
    }

    [Test]
    public void AnEmptyFileHoldsNothing()
        => Assert.That(Read<ImportExportStructure>(" "), Is.Null);

    [TestCase("not json")]
    [TestCase("{ \"Backup\": { \"Name\": ")]
    [TestCase("{ \"Backup\": { \"ConnectionStringID\": null } }")]
    [TestCase("{ \"Schedule\": { \"AllowedDays\": [\"someday\"] } }")]
    public void AnInvalidFileIsRefused(string text)
        => Assert.That(() => Read<ImportExportStructure>(text), Throws.Exception);

    /// <summary>
    /// The options of an additional destination can be of any type, and are stored as JSON in the database
    /// </summary>
    [Test]
    public void TheOptionsOfADestinationKeepTheirTypes()
    {
        const string options = "{\"text\":\"2026-01-02T03:04:05Z\",\"number\":5,\"switch\":true,\"list\":[\"--a=1\",\"--b=2\"]}";
        var read = Read<Backup>("{ \"AdditionalTargetURLs\": [{ \"TargetUrlKey\": \"k\", \"Options\": " + options + " }] }")!;
        var target = read.AdditionalTargetURLs.Single();
        Assert.That(target, Is.InstanceOf<Server.Serialization.Implementations.TargetUrlEntry>());
        Assert.That(JsonSerializer.Serialize(target.Options, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Is.EqualTo(options));
    }

    /// <summary>
    /// The options read from the database were exported without their values
    /// </summary>
    [Test]
    public async Task TheOptionsOfADestinationSurviveAnExport()
    {
        const string options = "{\"text\":\"a b\",\"number\":5,\"switch\":true,\"list\":[\"--a=1\",\"--b=2\"]}";
        using var folder = new Library.Utility.TempFolder();
        var path = Path.Combine(folder, "server.sqlite");
        var db = await Library.SQLiteHelper.SQLiteLoader.LoadConnectionAsync();
        await Library.SQLiteHelper.SQLiteLoader.OpenDatabaseAsync(db, path, null);
        Library.SQLiteHelper.DatabaseUpgrader.UpgradeDatabase(db, path, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));

        using var connection = new Connection(db, true, null, folder, null);
        var backup = Example().Backup;
        backup.ID = null;
        backup.AdditionalTargetURLs = Read<Backup>("{ \"AdditionalTargetURLs\": [{ \"TargetUrlKey\": \"k\", \"TargetUrl\": \"file:///y\", \"Options\": " + options + " }] }")!.AdditionalTargetURLs;
        connection.AddOrUpdateBackupAndSchedule(backup, null);

        var stored = connection.GetBackup(connection.Backups.Single().ID!)!;
        using var doc = JsonDocument.Parse(BackupImportExportHandler.ExportToJSON(connection, stored, null!));
        var exported = doc.RootElement.GetProperty("Backup").GetProperty("AdditionalTargetURLs")[0].GetProperty("Options");
        Assert.That(JsonSerializer.Serialize(exported), Is.EqualTo(options));
    }

    [Test]
    public void DefaultsAreMerged()
    {
        var target = BackupDefaults.Parse("""{ "Backup": { "Settings": [1], "Name": "a", "Other": true }, "Kept": 1 }""");
        BackupDefaults.Merge(target, BackupDefaults.Parse("""
            {
              // An installation can add its own file
              "Backup": { "Settings": [{ "Name": "x" }], "Name": "b", "Other": null, "New": null },
              "Schedule": { "Repeat": "1W" },
            }
            """));
        Assert.That(target.ToJsonString(), Is.EqualTo("""{"Backup":{"Settings":[1,{"Name":"x"}],"Name":"b","Other":true,"New":null},"Kept":1,"Schedule":{"Repeat":"1W"}}"""));
    }

    [Test]
    public void NotificationsAreReadByTheirInterface()
    {
        var read = Read<INotification[]>("[{ \"ID\": 4, \"Type\": \"Warning\", \"Title\": \"t\" }]")!.Single();
        Assert.That((read.ID, read.Type, read.Title), Is.EqualTo((4L, NotificationType.Warning, "t")));
    }
}
