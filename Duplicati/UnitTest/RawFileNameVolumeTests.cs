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
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// How the dlist file and the local database mark and keep the text form of file names whose
/// bytes are not valid UTF-8 (issue #6621)
/// </summary>
[TestFixture]
public class RawFileNameVolumeTests
{
    /// <summary>A real name with a character in the range used for bytes, as an older version wrote it</summary>
    private const string LegacyPath = "/data/Mller/";

    /// <summary>The same name in the text form of <see cref="RawFileName"/></summary>
    private const string NewFormPath = "/data/Mller/";

    /// <summary>
    /// Writes a dlist file with one folder, copies it to <paramref name="target"/>, and returns its manifest
    /// </summary>
    private static JObject WriteDlist(Options options, string path, string target, bool rawFileNames)
    {
        using (var writer = new FilesetVolumeWriter(options, DateTime.UtcNow, rawFileNames))
        {
            writer.AddDirectory(path, "metahash", 1, "metablockhash", null);
            writer.Close();
            File.Copy(writer.LocalFilename, target, true);
        }

        using var zip = ZipFile.OpenRead(target);
        using var reader = new StreamReader(zip.GetEntry("manifest")!.Open());
        return JObject.Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// Replaces the manifest of a dlist file
    /// </summary>
    private static void ReplaceManifest(string file, JObject manifest)
    {
        using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
        zip.GetEntry("manifest")!.Delete();
        using var writer = new StreamWriter(zip.CreateEntry("manifest").Open());
        writer.Write(manifest.ToString());
    }

    /// <summary>
    /// Returns the paths in a dlist file
    /// </summary>
    private static List<string> ReadPaths(Options options, string file)
    {
        using var reader = new FilesetVolumeReader("zip", file, options);
        return reader.Files.Select(x => x.Path).ToList();
    }

    [Test]
    public void ADlistIsMarkedAsTheDatabaseSaysAndReadBackUnchanged([Values] bool rawFileNames)
    {
        var options = new Options(new Dictionary<string, string?>());
        using var file = new TempFile();

        var manifest = WriteDlist(options, NewFormPath, file, rawFileNames);

        Assert.That(manifest.Value<long?>("PathEncoding"), Is.EqualTo(rawFileNames ? 1 : null));
        if (rawFileNames)
            Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { NewFormPath }));
    }

    [Test]
    public void AnOldDlistIsReadInTheNewForm()
    {
        var options = new Options(new Dictionary<string, string?>());
        using var file = new TempFile();
        WriteDlist(options, LegacyPath, file, false);

        Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { NewFormPath }));
    }

    [Test]
    public void TheMarkIsReadWhenTheManifestIsNotVerified()
    {
        var options = new Options(new Dictionary<string, string?>() { ["dont-read-manifests"] = "true" });
        using var file = new TempFile();
        WriteDlist(options, NewFormPath, file, true);

        Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { NewFormPath }));
    }

    [Test]
    public void AnEmptyManifestIsIgnoredWhenManifestsAreNotRead()
    {
        var options = new Options(new Dictionary<string, string?>() { ["dont-read-manifests"] = "true" });
        using var file = new TempFile();
        WriteDlist(options, NewFormPath, file, false);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("manifest").Open());
            writer.Write("null");
        }

        Assert.That(ReadPaths(options, file), Has.Count.EqualTo(1));
    }

    [Test]
    public void OnlyADlistIsMarked()
    {
        var options = new Options(new Dictionary<string, string?>());
        using var file = new TempFile();
        using (var writer = new IndexVolumeWriter(options))
        {
            writer.Close();
            File.Copy(writer.LocalFilename, file, true);
        }

        using var zip = ZipFile.OpenRead(file);
        using var reader = new StreamReader(zip.GetEntry("manifest")!.Open());
        Assert.That(JObject.Parse(reader.ReadToEnd()).ContainsKey("PathEncoding"), Is.False);
    }

    [Test]
    public async Task ADatabaseIsMarkedWhenItIsOpened()
    {
        using var dbfile = new TempFile();
        File.Delete(dbfile);
        await using var db = await LocalDatabase.CreateLocalDatabaseAsync(dbfile, "test", true, null, CancellationToken.None);

        Assert.That(await db.HasRawFileNamesAsync(CancellationToken.None), Is.True);
        Assert.That((await db.GetDbOptionsAsync(CancellationToken.None)).ContainsKey(RawFileNamesStore.ConfigurationKey), Is.True);
    }

    [Test]
    public async Task AnOlderDatabaseIsRewrittenOnceWhenItIsOpened()
    {
        using var dbfile = new TempFile();
        File.Delete(dbfile);
        await using (var db = await LocalDatabase.CreateLocalDatabaseAsync(dbfile, "test", true, null, CancellationToken.None))
        {
            // As an older version left it: legacy paths and no key
            await using var cmd = db.Connection.CreateCommand();
            cmd.Transaction = db.Transaction.Transaction;
            cmd.CommandText = @"
                DELETE FROM ""Configuration"" WHERE ""Key"" = @Key;
                INSERT INTO ""PathPrefix"" (""Prefix"") VALUES (@Legacy);
                INSERT INTO ""RestoreTestHistory"" (""Path"", ""LastVerified"", ""LastResult"") VALUES (@LegacyFile, 0, 'Success');";
            cmd.Parameters.AddWithValue("@Key", RawFileNamesStore.ConfigurationKey);
            cmd.Parameters.AddWithValue("@Legacy", LegacyPath);
            cmd.Parameters.AddWithValue("@LegacyFile", LegacyPath + "a.txt");
            await cmd.ExecuteNonQueryAsync();
            await db.Transaction.CommitAsync(CancellationToken.None);
        }

        await using (var db = await LocalDatabase.CreateLocalDatabaseAsync(dbfile, "test", true, null, CancellationToken.None))
        {
            Assert.That(await db.HasRawFileNamesAsync(CancellationToken.None), Is.True);
            Assert.That(ReadColumn(db.Connection, @"SELECT ""Prefix"" FROM ""PathPrefix"" WHERE ""Prefix"" != ''", db.Transaction.Transaction), Is.EqualTo(new[] { NewFormPath }));
            Assert.That(ReadColumn(db.Connection, @"SELECT ""Path"" FROM ""RestoreTestHistory""", db.Transaction.Transaction), Is.EqualTo(new[] { NewFormPath + "a.txt" }));
        }
    }

    [Test]
    public async Task TheRewriteChangesOnlyPathsWithCharactersInTheRange()
    {
        using var dbfile = new TempFile();
        await using var db = await SQLiteLoader.LoadConnectionAsync(dbfile);
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE ""PathPrefix"" (""ID"" INTEGER PRIMARY KEY, ""Prefix"" TEXT NOT NULL);
                CREATE TABLE ""FileLookup"" (""ID"" INTEGER PRIMARY KEY, ""PrefixID"" INTEGER NOT NULL, ""Path"" TEXT NOT NULL);
                INSERT INTO ""PathPrefix"" VALUES (1, '/data/'), (2, @Legacy);
                INSERT INTO ""FileLookup"" VALUES (1, 1, 'Müller.txt'), (2, 2, @LegacyName), (3, 1, 'cygwin');";
            cmd.Parameters.AddWithValue("@Legacy", LegacyPath);
            cmd.Parameters.AddWithValue("@LegacyName", "a\uEFFCb.txt");
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.That(await RawFileNamesStore.RewritePathsAsync(db, null, CancellationToken.None), Is.EqualTo(2));

        Assert.That(ReadColumn(db, @"SELECT ""Prefix"" FROM ""PathPrefix"" ORDER BY ""ID"""), Is.EqualTo(new[] { "/data/", NewFormPath }));
        Assert.That(ReadColumn(db, @"SELECT ""Path"" FROM ""FileLookup"" ORDER BY ""ID"""), Is.EqualTo(new[] { "Müller.txt", RawFileName.FromLegacy("a\uEFFCb.txt"), "cygwin" }));
    }

    [Test]
    public async Task TheRewriteKeepsAUniqueIndexWhenAPathIsTheNewFormOfAnother()
    {
        using var dbfile = new TempFile();
        await using var db = await SQLiteLoader.LoadConnectionAsync(dbfile);
        await using (var cmd = db.CreateCommand())
        {
            // The new form of the first prefix is the old text of the second, and the second one is
            // inserted first, so it is not the first row the rewrite reads
            cmd.CommandText = @"
                CREATE TABLE ""PathPrefix"" (""ID"" INTEGER PRIMARY KEY, ""Prefix"" TEXT NOT NULL);
                CREATE UNIQUE INDEX ""PathPrefixPrefix"" ON ""PathPrefix"" (""Prefix"");
                INSERT INTO ""PathPrefix"" VALUES (1, @NewForm), (2, @Legacy);";
            cmd.Parameters.AddWithValue("@NewForm", NewFormPath);
            cmd.Parameters.AddWithValue("@Legacy", LegacyPath);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var tr = (Microsoft.Data.Sqlite.SqliteTransaction)await db.BeginTransactionAsync())
        {
            Assert.That(await RawFileNamesStore.RewritePathsAsync(db, tr, CancellationToken.None), Is.EqualTo(2));
            await tr.CommitAsync();
        }

        Assert.That(ReadColumn(db, @"SELECT ""Prefix"" FROM ""PathPrefix"" ORDER BY ""ID"""),
            Is.EqualTo(new[] { RawFileName.FromLegacy(NewFormPath), NewFormPath }));
    }

    /// <summary>
    /// Returns the first column of a query
    /// </summary>
    private static List<string> ReadColumn(System.Data.IDbConnection db, string sql, System.Data.IDbTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }
}
