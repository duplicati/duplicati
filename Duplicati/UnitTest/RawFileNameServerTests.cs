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
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Common.IO;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server.Database;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server database keeps source paths and filters, which are brought to the form of
/// <see cref="RawFileName"/> once, as the local database does with its paths (issue #6621)
/// </summary>
[TestFixture]
[Category("ServerDatabase")]
public class RawFileNameServerTests
{
    /// <summary>A real name with a character in the range used for bytes, as an older version stored it</summary>
    private const string LegacyPath = "/data/M\uEFFCller/";

    private string _tempDataFolder = null!;
    private SqliteConnection _db = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-raw-file-name-server-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var path = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        _db = await SQLiteLoader.LoadConnectionAsync(path);
        DatabaseUpgrader.UpgradeDatabase(_db, path, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
        _connection = new Connection(_db, true, null, _tempDataFolder, () => { });
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Dispose();
        try { Directory.Delete(_tempDataFolder, true); }
        catch { /* Best effort cleanup */ }
    }

    [Test]
    public void SourcesAndFiltersAreRewrittenOnceOnLinuxAndMacOS()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO ""Source"" (""BackupID"", ""Path"") VALUES (1, @Legacy), (1, '/data/plain/'), (1, @Special);
                INSERT INTO ""Filter"" (""BackupID"", ""Order"", ""Include"", ""Expression"") VALUES
                    (1, 0, 0, @LegacyFilter), (1, 1, 0, @Regex), (1, 2, 1, '*.txt');";
            cmd.Parameters.AddWithValue("@Legacy", LegacyPath);
            cmd.Parameters.AddWithValue("@Special", "@" + LegacyPath + "|s3://bucket/\uEFFC");
            cmd.Parameters.AddWithValue("@LegacyFilter", LegacyPath + "*");
            cmd.Parameters.AddWithValue("@Regex", "[.*\uEFFC.*]");
            cmd.ExecuteNonQuery();
        }

        _connection.RewriteRawFileNames();

        var newForm = RawFileName.IsInUse ? RawFileName.FromLegacy(LegacyPath) : LegacyPath;
        Assert.That(ReadColumn(@"SELECT ""Path"" FROM ""Source"" ORDER BY ""rowid"""),
            Is.EqualTo(new[] { newForm, "/data/plain/", "@" + newForm + "|s3://bucket/\uEFFC" }), "The URL of a special source is left as it is");
        Assert.That(ReadColumn(@"SELECT ""Expression"" FROM ""Filter"" ORDER BY ""Order"""),
            Is.EqualTo(new[] { newForm + "*", "[.*\uEFFC.*]", "*.txt" }), "A regular expression is left as it is");
        Assert.That(_connection.ApplicationSettings.HasRawFileNames, Is.EqualTo(RawFileName.IsInUse));
    }

    /// <summary>
    /// Returns the first column of a query
    /// </summary>
    private List<string> ReadColumn(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }
}
