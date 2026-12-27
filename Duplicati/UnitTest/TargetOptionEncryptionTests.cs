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
    private async Task<Connection> StartAsync(EncryptedFieldHelper.KeyInstance? key, bool disableEncryption = false)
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
        using var connection = await StartAsync(Key1);
        var id = Add(connection);

        var stored = StoredOptions(connection, "second");
        Assert.That(stored, Does.Not.Contain(Secret));
        Assert.That(EncryptedFieldHelper.IsEncryptedString(stored), Is.True);
        Assert.That(StoredOptions(connection, "third"), Is.Null, "a destination without options has nothing to encrypt");
        AssertOptionsAreRead(connection, id);
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsAreStoredAsTextWithoutEncryptionAsync()
    {
        using var connection = await StartAsync(null);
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
        using (var connection = await StartAsync(null))
        {
            id = Add(connection);
            text = StoredOptions(connection, "second")!;
        }

        using (var connection = await StartAsync(Key1))
            // An earlier version encrypted the other fields and left the options as text
            StoreOptionsAsText(connection, "second", text);

        using (var connection = await StartAsync(Key1))
        {
            var stored = StoredOptions(connection, "second");
            Assert.That(stored, Does.Not.Contain(Secret));
            Assert.That(EncryptedFieldHelper.IsEncryptedString(stored), Is.True);
            Assert.That(StoredOptions(connection, "third"), Is.Null);
            AssertOptionsAreRead(connection, id);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TargetOptionsCanBeReadAfterTheKeyIsChangedAsync()
    {
        long id;
        using (var connection = await StartAsync(Key1))
            id = Add(connection);

        // The documented way to change the key: start once without encryption, then with the new key
        using (var connection = await StartAsync(Key1, disableEncryption: true))
        {
            Assert.That(EncryptedFieldHelper.IsEncryptedString(StoredOptions(connection, "second")), Is.False);
            AssertOptionsAreRead(connection, id);
        }

        using (var connection = await StartAsync(Key2))
        {
            Assert.That(EncryptedFieldHelper.Decrypt(StoredOptions(connection, "second"), Key2), Does.Contain(Secret));
            AssertOptionsAreRead(connection, id);
        }
    }
}
