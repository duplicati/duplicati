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
using Duplicati.Library.Main;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.SQLiteHelper.DBSchemaUpgrades;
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

    /// <summary>The same name in the text form of version 24</summary>
    private const string NewFormPath = "/data/Mller/";

    /// <summary>
    /// Writes a dlist file with one folder, copies it to <paramref name="target"/>, and returns its manifest
    /// </summary>
    private static JObject WriteDlist(Options options, string path, string target)
    {
        using (var writer = new FilesetVolumeWriter(options, DateTime.UtcNow))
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
    public void ANewDlistIsMarkedOnLinuxAndMacOSAndReadBackUnchanged()
    {
        var options = new Options(new Dictionary<string, string?>());
        using var file = new TempFile();

        var manifest = WriteDlist(options, LegacyPath, file);

        Assert.That(manifest.Value<long?>("PathEncoding"), Is.EqualTo(Duplicati.Library.Common.IO.RawFileName.IsInUse ? 1 : null));
        Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { LegacyPath }));
    }

    [Test]
    public void AnOldDlistIsReadInTheNewFormOnLinuxAndMacOS()
    {
        var options = new Options(new Dictionary<string, string?>());
        using var file = new TempFile();
        var manifest = WriteDlist(options, LegacyPath, file);
        manifest.Remove("PathEncoding");
        ReplaceManifest(file, manifest);

        // Elsewhere the names are not in the new form, so they stay as they are
        Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { Duplicati.Library.Common.IO.RawFileName.IsInUse ? NewFormPath : LegacyPath }));
    }

    [Test]
    public void TheMarkIsReadWhenTheManifestIsNotVerified()
    {
        var options = new Options(new Dictionary<string, string?>() { ["dont-read-manifests"] = "true" });
        using var file = new TempFile();
        var manifest = WriteDlist(options, NewFormPath, file);
        manifest["PathEncoding"] = 1;
        ReplaceManifest(file, manifest);

        Assert.That(ReadPaths(options, file), Is.EqualTo(new[] { NewFormPath }));
    }

    [Test]
    public async Task TheUpgradeRewritesStoredPathsToTheNewForm()
    {
        using var dbfile = new TempFile();
        using var db = await SQLiteLoader.LoadConnectionAsync(dbfile);
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE ""PathPrefix"" (""ID"" INTEGER PRIMARY KEY, ""Prefix"" TEXT NOT NULL);
                CREATE TABLE ""FileLookup"" (""ID"" INTEGER PRIMARY KEY, ""PrefixID"" INTEGER NOT NULL, ""Path"" TEXT NOT NULL);
                INSERT INTO ""PathPrefix"" VALUES (1, '/data/'), (2, @Legacy);
                INSERT INTO ""FileLookup"" VALUES (1, 1, 'Müller.txt'), (2, 2, @LegacyName), (3, 1, 'cygwin');";
            var legacy = cmd.CreateParameter();
            legacy.ParameterName = "@Legacy";
            legacy.Value = LegacyPath;
            cmd.Parameters.Add(legacy);
            var legacyName = cmd.CreateParameter();
            legacyName.ParameterName = "@LegacyName";
            legacyName.Value = "ab.txt";
            cmd.Parameters.Add(legacyName);
            cmd.ExecuteNonQuery();
        }

        Assert.That(RawFileNamesUpgrade.RewritePaths(db, null), Is.EqualTo(2));

        Assert.That(ReadColumn(db, @"SELECT ""Prefix"" FROM ""PathPrefix"" ORDER BY ""ID"""), Is.EqualTo(new[] { "/data/", NewFormPath }));
        Assert.That(ReadColumn(db, @"SELECT ""Path"" FROM ""FileLookup"" ORDER BY ""ID"""), Is.EqualTo(new[] { "Müller.txt", "ab.txt", "cygwin" }));
    }

    /// <summary>
    /// Returns the first column of a query
    /// </summary>
    private static List<string> ReadColumn(System.Data.IDbConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }
}
