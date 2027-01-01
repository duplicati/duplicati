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
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Encryption;
using Duplicati.Library.Main.Database;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The options of an additional destination can hold passwords, so they are stored
/// like the other sensitive fields when the server database encrypts its fields
/// </summary>
[TestFixture]
public class TargetOptionEncryptionTests
{
    private const string Secret = "destination-secret";
    private const long NumberSecret = 987654321;
    private const string NestedSecret = "nested-secret";
    private const string ListSecret = "list-secret";
    private static readonly EncryptedFieldHelper.KeyInstance Key1 = EncryptedFieldHelper.KeyInstance.CreateKey("the first encryption key");
    private static readonly EncryptedFieldHelper.KeyInstance Key2 = EncryptedFieldHelper.KeyInstance.CreateKey("the second encryption key");

    private string _dataFolder = null!;

    [SetUp]
    public void SetUp()
    {
        _dataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-target-option-encryption-{Guid.NewGuid()}");
        Directory.CreateDirectory(_dataFolder);
    }

    [TearDown]
    public void TearDown()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dataFolder, true);
    }

    /// <summary>
    /// Opens the server database as the server does when it starts
    /// </summary>
    /// <param name="key">The key, or null to start without one</param>
    /// <param name="disableEncryption">Whether the server is started with --disable-db-encryption</param>
    private async Task<Connection> StartAsync(EncryptedFieldHelper.KeyInstance? key, bool disableEncryption)
    {
        var path = Path.Combine(_dataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var db = await SQLiteLoader.LoadConnectionAsync(path);
        DatabaseUpgrader.UpgradeDatabase(db, path, typeof(DatabaseSchemaMarker));
        var connection = new Connection(db, disableEncryption || key == null, key, _dataFolder, () => { });
        connection.ReWriteAllFieldsIfEncryptionChanged();
        return connection;
    }

    /// <summary>
    /// Adds a backup with two additional destinations, one with options and one without
    /// </summary>
    private static long Add(Connection connection)
    {
        var backup = new Backup
        {
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "file:///primary",
            AdditionalTargetURLs =
            [
                new TargetUrlEntry
                {
                    TargetUrlKey = "second", TargetUrl = "file:///secondary", Mode = "inline",
                    Options = new Dictionary<string, object> { ["auth-password"] = Secret, ["count"] = "3" }
                },
                new TargetUrlEntry { TargetUrlKey = "third", TargetUrl = "file:///third", Mode = "inline" }
            ],
            Sources = ["/source"],
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };
        connection.AddOrUpdateBackupAndSchedule(backup, null);
        return long.Parse(backup.ID!);
    }

    /// <summary>
    /// Reads the options of a destination as they are stored
    /// </summary>
    private static string? StoredOptions(Connection connection, string key)
    {
        object? stored = null;
        connection.ExecuteWithCommand(cmd => stored = cmd
            .SetCommandAndParameters(@"SELECT ""Options"" FROM ""BackupTargetUrl"" WHERE ""TargetUrlKey"" = @Key")
            .SetParameterValue("@Key", key)
            .ExecuteScalar());
        return stored is null or DBNull ? null : stored.ToString();
    }

    /// <summary>
    /// Stores the options of a destination as an earlier version did, without encryption
    /// </summary>
    private static void StoreOptionsAsText(Connection connection, string key, string json)
        => connection.ExecuteWithCommand(cmd => cmd
            .SetCommandAndParameters(@"UPDATE ""BackupTargetUrl"" SET ""Options"" = @Options WHERE ""TargetUrlKey"" = @Key")
            .SetParameterValue("@Options", json)
            .SetParameterValue("@Key", key)
            .ExecuteNonQuery());

    /// <summary>
    /// Reads the options of the destinations of a backup as the server uses them
    /// </summary>
    private static Dictionary<string, Dictionary<string, string?>?> ReadOptions(Connection connection, long id)
        => connection.GetBackupTargetUrls(id).ToDictionary(
            x => x.TargetUrlKey,
            x => x.Options?.ToDictionary(o => o.Key, o => o.Value is JsonElement element ? element.GetString() : o.Value?.ToString()));

    /// <summary>
    /// Reads the stored options as an earlier version does, which parses them as JSON without decrypting
    /// </summary>
    private static Dictionary<string, string> StoredValues(Connection connection, string key)
        => JsonSerializer.Deserialize<Dictionary<string, string>>(StoredOptions(connection, key)!)!;

    private static void AssertValuesAreEncrypted(Connection connection, EncryptedFieldHelper.KeyInstance key)
    {
        Assert.That(StoredOptions(connection, "second"), Does.Not.Contain(Secret));
        var values = StoredValues(connection, "second");
        Assert.That(values.Keys, Is.EquivalentTo(new[] { "auth-password", "count" }), "an earlier version must still find the options");
        Assert.That(values.Values.All(EncryptedFieldHelper.IsEncryptedString), Is.True);
        // The JSON text of a value is encrypted, so a value that is not text keeps its type
        Assert.That(JsonSerializer.Deserialize<string>(EncryptedFieldHelper.Decrypt(values["auth-password"], key)!), Is.EqualTo(Secret));
    }

    /// <summary>
    /// Stores options with values that are not text, as a client can send them, and returns them as JSON
    /// </summary>
    private static string StoreOptionsThatAreNotText(Connection connection, long id)
    {
        var options = JsonSerializer.Deserialize<Dictionary<string, object>>(
            $@"{{""auth-password"":{NumberSecret},""nested"":{{""inner"":""{NestedSecret}""}},""list"":[""{ListSecret}"",7],""flag"":true,""empty"":null}}")!;
        var targets = connection.GetBackupTargetUrls(id);
        targets.Single(x => x.TargetUrlKey == "second").Options = options;
        connection.SetBackupTargetUrls(id, targets, null);
        return JsonSerializer.Serialize(options);
    }

    private static void AssertOptionsThatAreNotTextAreEncrypted(Connection connection)
    {
        var stored = StoredOptions(connection, "second")!;
        Assert.That(stored, Does.Not.Contain(NumberSecret.ToString()));
        Assert.That(stored, Does.Not.Contain(NestedSecret));
        Assert.That(stored, Does.Not.Contain(ListSecret));

        // An earlier version must still find the options, and reads each of them as text
        var values = JsonSerializer.Deserialize<Dictionary<string, string?>>(stored)!;
        Assert.That(values.Keys, Is.EquivalentTo(new[] { "auth-password", "nested", "list", "flag", "empty" }));
        Assert.That(values.Where(x => x.Key != "empty").All(x => EncryptedFieldHelper.IsEncryptedString(x.Value)), Is.True);
        Assert.That(values["empty"], Is.Null);
    }

    /// <summary>
    /// Reads the options of a destination as the server uses them, as JSON
    /// </summary>
    private static string ReadOptionsAsJson(Connection connection, long id)
        => JsonSerializer.Serialize(connection.GetBackupTargetUrls(id).Single(x => x.TargetUrlKey == "second").Options);

    private static void AssertOptionsAreRead(Connection connection, long id)
    {
        var options = ReadOptions(connection, id);
        Assert.That(options["second"], Is.EquivalentTo(new Dictionary<string, string?> { ["auth-password"] = Secret, ["count"] = "3" }));
        Assert.That(options["third"], Is.Null);
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsAreStoredEncryptedAsync()
    {
        using var connection = await StartAsync(Key1, false);
        var id = Add(connection);

        AssertValuesAreEncrypted(connection, Key1);
        Assert.That(StoredOptions(connection, "third"), Is.Null, "a destination without options has nothing to encrypt");
        AssertOptionsAreRead(connection, id);
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsAreStoredAsTextWithoutEncryptionAsync()
    {
        using var connection = await StartAsync(null, false);
        var id = Add(connection);

        Assert.That(JsonSerializer.Deserialize<Dictionary<string, string>>(StoredOptions(connection, "second")!)!["auth-password"], Is.EqualTo(Secret));
        AssertOptionsAreRead(connection, id);
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsStoredByAnEarlierVersionAreEncryptedAsync()
    {
        long id;
        string text;
        using (var connection = await StartAsync(null, false))
        {
            id = Add(connection);
            text = StoredOptions(connection, "second")!;
        }

        using (var connection = await StartAsync(Key1, false))
            // An earlier version encrypted the other fields and left the options as text
            StoreOptionsAsText(connection, "second", text);

        using (var connection = await StartAsync(Key1, false))
        {
            AssertValuesAreEncrypted(connection, Key1);
            Assert.That(StoredOptions(connection, "third"), Is.Null);
            AssertOptionsAreRead(connection, id);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsCanBeReadAfterTheKeyIsChangedAsync()
    {
        long id;
        using (var connection = await StartAsync(Key1, false))
            id = Add(connection);

        // The documented way to change the key: start once without encryption, then with the new key
        using (var connection = await StartAsync(Key1, true))
        {
            Assert.That(StoredValues(connection, "second")["auth-password"], Is.EqualTo(Secret));
            AssertOptionsAreRead(connection, id);
        }

        using (var connection = await StartAsync(Key2, false))
        {
            AssertValuesAreEncrypted(connection, Key2);
            AssertOptionsAreRead(connection, id);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsSavedByAnEarlierVersionKeepTheirValuesAsync()
    {
        long id;
        using (var connection = await StartAsync(Key1, false))
        {
            id = Add(connection);

            // An earlier version reads the options as JSON and stores them again as they are,
            // with a value that the user changed stored as text next to the encrypted one
            var values = StoredValues(connection, "second");
            values["count"] = "3";
            StoreOptionsAsText(connection, "second", JsonSerializer.Serialize(values));
            AssertOptionsAreRead(connection, id);
        }

        using (var connection = await StartAsync(Key1, false))
        {
            AssertValuesAreEncrypted(connection, Key1);
            AssertOptionsAreRead(connection, id);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsThatAreNotTextAreStoredEncryptedAsync()
    {
        long id;
        string expected;
        using (var connection = await StartAsync(Key1, false))
        {
            id = Add(connection);
            expected = StoreOptionsThatAreNotText(connection, id);

            AssertOptionsThatAreNotTextAreEncrypted(connection);
            Assert.That(ReadOptionsAsJson(connection, id), Is.EqualTo(expected), "the values must keep their type");
        }

        // Turning the encryption off gives the values as they were sent
        using (var connection = await StartAsync(Key1, true))
        {
            Assert.That(StoredOptions(connection, "second"), Is.EqualTo(expected));
            Assert.That(ReadOptionsAsJson(connection, id), Is.EqualTo(expected));
        }

        using (var connection = await StartAsync(Key2, false))
        {
            AssertOptionsThatAreNotTextAreEncrypted(connection);
            Assert.That(ReadOptionsAsJson(connection, id), Is.EqualTo(expected));
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsThatAreNotTextStoredByAnEarlierVersionAreEncryptedAsync()
    {
        long id;
        string expected;
        using (var connection = await StartAsync(null, false))
        {
            id = Add(connection);
            expected = StoreOptionsThatAreNotText(connection, id);
            Assert.That(StoredOptions(connection, "second"), Is.EqualTo(expected));
        }

        using (var connection = await StartAsync(Key1, false))
        {
            AssertOptionsThatAreNotTextAreEncrypted(connection);
            Assert.That(ReadOptionsAsJson(connection, id), Is.EqualTo(expected));
        }
    }
}
