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

using System.IO;
using System.Threading.Tasks;
using Duplicati.CommandLine.DatabaseTool;
using Duplicati.Library.Encryption;
using Duplicati.Library.SQLiteHelper;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
public class DatabaseToolWipeEncryptionTests
{
    /// <summary>
    /// The server decrypts every option that is encrypted, whatever its name is, so reading the options
    /// of a backup fails without the key as long as one of them is left encrypted
    /// </summary>
    /// <param name="name">The name of the option</param>
    [Test]
    [Category("DatabaseTool")]
    [TestCase("passphrase")]
    [TestCase("--Passphrase")]
    [TestCase("--password-option-of-an-earlier-version")]
    public async Task WipeEncryptionClearsEveryEncryptedOptionAsync(string name)
    {
        using var folder = new Library.Utility.TempFolder();
        var database = Path.Combine(folder, "Duplicati-server.sqlite");
        var encrypted = EncryptedFieldHelper.Encrypt("secret", EncryptedFieldHelper.KeyInstance.CreateKey("a good and long password"));

        await using (var con = await SQLiteLoader.LoadConnectionAsync(database))
        {
            DatabaseUpgrader.UpgradeDatabase(con, database, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
            await using var cmd = con.CreateCommand();
            cmd.CommandText = $@"
                INSERT INTO ""Option"" (""BackupID"", ""Filter"", ""Name"", ""Value"") VALUES (1, '', '{name}', '{encrypted}');
                INSERT INTO ""Option"" (""BackupID"", ""Filter"", ""Name"", ""Value"") VALUES (1, '', 'dblock-size', '50mb');
            ";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.That(await Program.MainAsync(["wipe-encryption", database, "--no-backups"]), Is.EqualTo(0));

        await using (var con = await SQLiteLoader.LoadConnectionAsync(database))
        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = $@"SELECT ""Value"" FROM ""Option"" WHERE ""Name"" = '{name}'";
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(""));
            cmd.CommandText = @"SELECT ""Value"" FROM ""Option"" WHERE ""Name"" = 'dblock-size'";
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("50mb"));
        }
    }

    /// <summary>
    /// The values in the options of an additional destination are encrypted one by one, and reading
    /// the destinations of a backup fails without the key as long as one of them is left encrypted
    /// </summary>
    [Test]
    [Category("DatabaseTool")]
    public async Task WipeEncryptionClearsTheEncryptedOptionsOfADestinationAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        var database = Path.Combine(folder, "Duplicati-server.sqlite");
        var encrypted = $@"{{""auth-password"":""{EncryptedFieldHelper.Encrypt("secret", EncryptedFieldHelper.KeyInstance.CreateKey("a good and long password"))}"",""count"":""3""}}";

        await using (var con = await SQLiteLoader.LoadConnectionAsync(database))
        {
            DatabaseUpgrader.UpgradeDatabase(con, database, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
            await using var cmd = con.CreateCommand();
            cmd.CommandText = $@"
                INSERT INTO ""Backup"" (""ID"", ""Name"", ""Tags"", ""TargetURL"", ""DBPath"") VALUES (1, 'Test', '', 'file:///primary', 'test.sqlite');
                INSERT INTO ""BackupTargetUrl"" (""BackupID"", ""TargetUrlKey"", ""TargetURL"", ""Options"") VALUES (1, 'encrypted', 'file:///second', '{encrypted}');
                INSERT INTO ""BackupTargetUrl"" (""BackupID"", ""TargetUrlKey"", ""TargetURL"", ""Options"") VALUES (1, 'text', 'file:///third', '{{""count"":""3""}}');
            ";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.That(await Program.MainAsync(["wipe-encryption", database, "--no-backups"]), Is.EqualTo(0));

        await using (var con = await SQLiteLoader.LoadConnectionAsync(database))
        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = @"SELECT ""Options"" FROM ""BackupTargetUrl"" WHERE ""TargetUrlKey"" = 'encrypted'";
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(@"{""auth-password"":"""",""count"":""3""}"));
            cmd.CommandText = @"SELECT ""Options"" FROM ""BackupTargetUrl"" WHERE ""TargetUrlKey"" = 'text'";
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(@"{""count"":""3""}"));
        }
    }
}
