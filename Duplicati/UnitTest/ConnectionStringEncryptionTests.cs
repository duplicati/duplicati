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
using Duplicati.Library.Encryption;
using Duplicati.Library.Main.Database;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The connection strings follow the other sensitive fields when the encryption of the server
/// database is turned on or off, which is also how the encryption key is changed
/// </summary>
[TestFixture]
public class ConnectionStringEncryptionTests
{
    private const string Url = "ftp://user:secret@example.com/folder";
    private static readonly EncryptedFieldHelper.KeyInstance Key1 = EncryptedFieldHelper.KeyInstance.CreateKey("the first encryption key");
    private static readonly EncryptedFieldHelper.KeyInstance Key2 = EncryptedFieldHelper.KeyInstance.CreateKey("the second encryption key");

    private string _dataFolder = null!;

    [SetUp]
    public void SetUp()
    {
        _dataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-connection-string-encryption-{Guid.NewGuid()}");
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

    private static ConnectionString Add(Connection connection, string name = "test")
    {
        var item = new ConnectionString { Name = name, Description = "a description", BaseUrl = Url };
        connection.AddConnectionString(item);
        return item;
    }

    private static string? StoredUrl(Connection connection, long id)
    {
        string? stored = null;
        connection.ExecuteWithCommand(cmd => stored = cmd
            .SetCommandAndParameters(@"SELECT ""BaseUrl"" FROM ""ConnectionString"" WHERE ""ID"" = @Id")
            .SetParameterValue("@Id", id)
            .ExecuteScalar()?.ToString());
        return stored;
    }

    [Test]
    [Category("Targeted")]
    public async Task ConnectionStringsCanBeReadAfterTheKeyIsChangedAsync()
    {
        long[] ids;
        using (var connection = await StartAsync(Key1))
            ids = [Add(connection, "first").ID, Add(connection, "second").ID];

        // The documented way to change the key: start once without encryption, then with the new key
        using (var connection = await StartAsync(Key1, disableEncryption: true))
            Assert.That(ids.Select(x => StoredUrl(connection, x)), Is.All.EqualTo(Url));

        using (var connection = await StartAsync(Key2))
        {
            Assert.That(connection.GetConnectionStrings().Select(x => x.BaseUrl), Is.EqualTo(new[] { Url, Url }));
            Assert.That(ids.Select(x => EncryptedFieldHelper.Decrypt(StoredUrl(connection, x), Key2)), Is.All.EqualTo(Url));
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ConnectionStringsAreEncryptedWhenEncryptionIsTurnedOnAsync()
    {
        ConnectionString added;
        using (var connection = await StartAsync(null))
            added = Add(connection);

        using (var connection = await StartAsync(Key1))
        {
            Assert.That(EncryptedFieldHelper.IsEncryptedString(StoredUrl(connection, added.ID)), Is.True);

            var item = connection.GetConnectionString(added.ID)!;
            Assert.That(item.BaseUrl, Is.EqualTo(Url));
            Assert.That(item.Name, Is.EqualTo(added.Name));
            Assert.That(item.Description, Is.EqualTo(added.Description));
            Assert.That(item.UpdatedAt, Is.EqualTo(added.UpdatedAt).Within(TimeSpan.FromSeconds(1)), "the user did not change it");
        }
    }

    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task ConnectionStringsLeftBehindByAnEarlierChangeAreIncludedAsync(bool encrypt)
    {
        // The database is already marked as encrypted or not, but the connection string was not changed with it
        long id;
        using (var connection = await StartAsync(Key1, disableEncryption: !encrypt))
        {
            id = Add(connection).ID;
            connection.ExecuteWithCommand(cmd => cmd
                .SetCommandAndParameters(@"UPDATE ""ConnectionString"" SET ""BaseUrl"" = @Url WHERE ""ID"" = @Id")
                .SetParameterValue("@Url", encrypt ? Url : EncryptedFieldHelper.Encrypt(Url, Key1))
                .SetParameterValue("@Id", id)
                .ExecuteNonQuery());
        }

        using (var connection = await StartAsync(Key1, disableEncryption: !encrypt))
        {
            Assert.That(EncryptedFieldHelper.IsEncryptedString(StoredUrl(connection, id)), Is.EqualTo(encrypt));
            Assert.That(connection.GetConnectionString(id)!.BaseUrl, Is.EqualTo(Url));
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task AConnectionStringWithAnotherKeyDoesNotStopTheServerAsync()
    {
        // As left behind by a key change with a version that did not store it again
        string? unreadable;
        long unreadableId, readableId;
        using (var connection = await StartAsync(Key2))
        {
            unreadableId = Add(connection, "unreadable").ID;
            readableId = Add(connection, "readable").ID;
            unreadable = EncryptedFieldHelper.Encrypt(Url, Key1);
            connection.ExecuteWithCommand(cmd => cmd
                .SetCommandAndParameters(@"UPDATE ""ConnectionString"" SET ""BaseUrl"" = @Url WHERE ""ID"" = @Id")
                .SetParameterValue("@Url", unreadable)
                .SetParameterValue("@Id", unreadableId)
                .ExecuteNonQuery());
        }

        using (var connection = await StartAsync(Key2, disableEncryption: true))
        {
            Assert.That(StoredUrl(connection, unreadableId), Is.EqualTo(unreadable), "the key may be found again, so it is kept");
            Assert.That(StoredUrl(connection, readableId), Is.EqualTo(Url), "the others are still stored again");
        }
    }
}
