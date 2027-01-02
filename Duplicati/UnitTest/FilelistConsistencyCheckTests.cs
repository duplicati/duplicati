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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.SQLiteHelper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Before a backup, the consistency check makes sure that every fileset lists exactly the
/// entries it holds, that no entry is left without its file, and looks for a fileset that
/// was not finished. The first of these builds the list of every fileset only when something
/// is wrong, and the other two no longer read the entries of every version. What is pinned
/// here is that the same damage is still found, that a database without damage is
/// recognized as such without the lists, and that the unfinished fileset is still found.
/// </summary>
public class FilelistConsistencyCheckTests : BasicSetupHelper
{
    /// <summary>
    /// The name of the file that is changed between the backups
    /// </summary>
    private const string ChangedFile = "changed.txt";
    /// <summary>
    /// The name of the file that stays the same
    /// </summary>
    private const string KeptFile = "kept.txt";
    /// <summary>
    /// The name of the folder that holds the file that stays the same
    /// </summary>
    private const string Folder = "folder";

    /// <summary>
    /// Makes three backups of a folder with a file in it and a file next to it that is
    /// different in each backup, so one path has three versions and the rest have one.
    /// </summary>
    /// <returns>The options the backups ran with.</returns>
    private async Task<Dictionary<string, string?>> BackupVersionsAsync()
    {
        var options = new Dictionary<string, string?>(this.TestOptions);

        Directory.CreateDirectory(Path.Combine(this.DATAFOLDER, Folder));
        File.WriteAllText(Path.Combine(this.DATAFOLDER, Folder, KeptFile), "kept");

        for (var i = 1; i <= 3; i++)
        {
            // A different length each time, so the change is seen whatever the clock says
            File.WriteAllText(Path.Combine(this.DATAFOLDER, ChangedFile), new string('x', i * 10));

            using var c = new Controller("file://" + this.TARGETFOLDER, options, null);
            TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));
        }

        return options;
    }

    /// <summary>
    /// Runs the consistency check the way the backup does.
    /// </summary>
    /// <param name="options">The options the backups ran with.</param>
    /// <param name="verifyFilelists">Whether the filesets are compared with their lists.</param>
    private async Task VerifyAsync(Dictionary<string, string?> options, bool verifyFilelists)
    {
        var opts = new Options(options);
        await using var db = await LocalDatabase.CreateLocalDatabaseAsync(this.DBFILE, "verify", true, null, CancellationToken.None);
        await db.VerifyConsistencyAsync(opts.Blocksize, opts.BlockhashSize, verifyFilelists, CancellationToken.None);
    }

    /// <summary>
    /// Asks the check that does not list the filesets whether they all match their lists.
    /// </summary>
    private async Task<bool> EveryFilesetListsItsEntriesAsync()
    {
        await using var db = await LocalDatabase.CreateLocalDatabaseAsync(this.DBFILE, "verify", true, null, CancellationToken.None);
        return await db.EveryFilesetListsItsEntriesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Changes the database with what <paramref name="damage"/> does.
    /// </summary>
    private static async Task ChangeDatabaseAsync(Dictionary<string, string?> options, System.Action<SqliteCommand> damage)
    {
        await using var con = await SQLiteLoader.LoadConnectionAsync(options["dbpath"] ?? throw new System.InvalidOperationException("dbpath is not set"));
        await using var cmd = con.CreateCommand();
        damage(cmd);
    }

    /// <summary>
    /// Runs a statement that takes one ID.
    /// </summary>
    private static void Execute(SqliteCommand cmd, string sql, long id)
        => cmd.SetCommandAndParameters(sql).SetParameterValue("@Id", id).ExecuteNonQuery();

    /// <summary>
    /// The newest fileset.
    /// </summary>
    private static long NewestFileset(SqliteCommand cmd)
        => cmd.ExecuteScalarInt64(@"SELECT MAX(""ID"") FROM ""Fileset""", -1);

    /// <summary>
    /// The versions of the file that is changed between the backups, oldest first.
    /// </summary>
    private static long[] VersionsOfChangedFile(SqliteCommand cmd)
    {
        var ids = new List<long>();
        cmd.SetCommandAndParameters(@"SELECT ""ID"" FROM ""FileLookup"" WHERE ""Path"" = @Name ORDER BY ""ID""")
            .SetParameterValue("@Name", ChangedFile);
        using (var rd = cmd.ExecuteReader())
            while (rd.Read())
                ids.Add(rd.GetInt64(0));

        Assert.That(ids, Has.Count.EqualTo(3), "The backups did not leave three versions of the changed file");
        return ids.ToArray();
    }

    /// <summary>
    /// The entry of the folder, or of the file in it.
    /// </summary>
    private static long EntryOf(SqliteCommand cmd, bool folder)
    {
        var id = cmd
            .SetCommandAndParameters(@"SELECT ""ID"" FROM ""FileLookup"" WHERE ""Path"" = @Name")
            .SetParameterValue("@Name", folder ? Util.AppendDirSeparator(Folder) : KeptFile)
            .ExecuteScalarInt64(-1);

        Assert.That(id, Is.GreaterThan(0), "The backups left no entry to damage");
        return id;
    }

    /// <summary>
    /// The blockset that holds the metadata of an entry.
    /// </summary>
    private static long MetadataBlocksetOf(SqliteCommand cmd, long fileId)
        => cmd
            .SetCommandAndParameters(@"
                SELECT ""Metadataset"".""BlocksetID""
                FROM ""FileLookup""
                JOIN ""Metadataset""
                    ON ""Metadataset"".""ID"" = ""FileLookup"".""MetadataID""
                WHERE ""FileLookup"".""ID"" = @Id")
            .SetParameterValue("@Id", fileId)
            .ExecuteScalarInt64(-1);

    /// <summary>
    /// Asserts that the filesets are reported as different from their lists, and that it is
    /// the comparison of the lists that reports it and not a check that runs before it.
    /// </summary>
    private async Task AssertFilelistsDifferAsync(Dictionary<string, string?> options)
    {
        Assert.DoesNotThrowAsync(async () => await VerifyAsync(options, false), "The damage is found without comparing the lists, so the test says nothing about them");
        Assert.That(await EveryFilesetListsItsEntriesAsync(), Is.False);

        var ex = Assert.ThrowsAsync<DatabaseInconsistencyException>(async () => await VerifyAsync(options, true));
        Assert.That(ex!.Message, Does.Contain("Unexpected difference in fileset"));
    }

    /// <summary>
    /// A path with several versions is what the check looks at most closely, and it is not damage
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task SeveralVersionsOfAPathAreNotDamage()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd => VersionsOfChangedFile(cmd));

        Assert.That(await EveryFilesetListsItsEntriesAsync(), Is.True);
        Assert.DoesNotThrowAsync(async () => await VerifyAsync(options, true));
    }

    /// <summary>
    /// A file that goes back to what it was has its old entry again, so two versions of the
    /// path are in use over spans of filesets that overlap, with no fileset holding both
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task APathThatReturnsToAnEarlierVersionIsNotDamage()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
        {
            var versions = VersionsOfChangedFile(cmd);
            var newest = NewestFileset(cmd);
            cmd.SetCommandAndParameters(@"UPDATE ""FilesetEntry"" SET ""FileID"" = @First WHERE ""FilesetID"" = @Fileset AND ""FileID"" = @Last")
                .SetParameterValue("@First", versions[0])
                .SetParameterValue("@Last", versions[2])
                .SetParameterValue("@Fileset", newest)
                .ExecuteNonQuery();
        });

        Assert.That(await EveryFilesetListsItsEntriesAsync(), Is.True);
        Assert.DoesNotThrowAsync(async () => await VerifyAsync(options, true));
    }

    /// <summary>
    /// Two versions of a path in one fileset make its list one path shorter than its entries
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task APathTwiceInAFilesetIsReported()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
        {
            var versions = VersionsOfChangedFile(cmd);
            var newest = NewestFileset(cmd);
            cmd.SetCommandAndParameters(@"INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"") VALUES (@Fileset, @First, 0)")
                .SetParameterValue("@First", versions[0])
                .SetParameterValue("@Fileset", newest)
                .ExecuteNonQuery();
        });

        await AssertFilelistsDifferAsync(options);
    }

    /// <summary>
    /// A folder is only listed with its metadata, so without it the list is short
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AFolderWithoutMetadataIsReported()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
            Execute(cmd, @"DELETE FROM ""Metadataset"" WHERE ""ID"" = (SELECT ""MetadataID"" FROM ""FileLookup"" WHERE ""ID"" = @Id)", EntryOf(cmd, true)));

        await AssertFilelistsDifferAsync(options);
    }

    /// <summary>
    /// The same for the blockset the metadata of the folder is stored in
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AFolderWhoseMetadataBlocksetIsGoneIsReported()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
            Execute(cmd, @"DELETE FROM ""Blockset"" WHERE ""ID"" = @Id", MetadataBlocksetOf(cmd, EntryOf(cmd, true))));

        await AssertFilelistsDifferAsync(options);
    }

    /// <summary>
    /// Metadata that has blocks but no first one keeps a file out of the list as well as a folder
    /// </summary>
    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task MetadataWithoutAFirstBlockIsReported(bool folder)
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
            Execute(cmd, @"UPDATE ""BlocksetEntry"" SET ""Index"" = 1 WHERE ""BlocksetID"" = @Id AND ""Index"" = 0", MetadataBlocksetOf(cmd, EntryOf(cmd, folder))));

        await AssertFilelistsDifferAsync(options);
    }

    /// <summary>
    /// An entry whose prefix is gone has no path, and is in no list. This is also a database
    /// where the prefix and the name do not identify a path, which is left to the lists.
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AnEntryWithoutItsPrefixIsReported()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
            Execute(cmd, @"DELETE FROM ""PathPrefix"" WHERE ""ID"" = (SELECT ""PrefixID"" FROM ""FileLookup"" WHERE ""ID"" = @Id)", EntryOf(cmd, false)));

        await AssertFilelistsDifferAsync(options);
    }

    /// <summary>
    /// The list has a file whether or not its metadata is there, so the check that stands in
    /// for the lists must not be stricter than they are
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AFileWithoutMetadataIsStillListed()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
            Execute(cmd, @"DELETE FROM ""Metadataset"" WHERE ""ID"" = (SELECT ""MetadataID"" FROM ""FileLookup"" WHERE ""ID"" = @Id)", EntryOf(cmd, false)));

        Assert.That(await EveryFilesetListsItsEntriesAsync(), Is.True);
        Assert.DoesNotThrowAsync(async () => await VerifyAsync(options, true));
    }

    /// <summary>
    /// An entry whose file is gone is found where the IDs of the files leave room for it:
    /// in a gap between two files, after the last file and before the first one
    /// </summary>
    [Test]
    [Category("Targeted")]
    [TestCase("gap")]
    [TestCase("after")]
    [TestCase("before")]
    public async Task AnEntryWithoutItsFileIsReported(string where)
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
        {
            switch (where)
            {
                case "gap":
                    // The second version is neither the first nor the last file
                    Execute(cmd, @"DELETE FROM ""FileLookup"" WHERE ""ID"" = @Id", VersionsOfChangedFile(cmd)[1]);
                    break;
                case "after":
                    Execute(cmd, @"INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"") VALUES (@Id, (SELECT MAX(""ID"") + 5 FROM ""FileLookup""), 0)", NewestFileset(cmd));
                    break;
                default:
                    Execute(cmd, @"INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"") VALUES (@Id, 0, 0)", NewestFileset(cmd));
                    break;
            }
        });

        var ex = Assert.ThrowsAsync<DatabaseInconsistencyException>(async () => await VerifyAsync(options, false));
        Assert.That(ex!.Message, Does.Contain("Detected 1 file(s) in FilesetEntry without corresponding FileLookup entry"));
    }

    /// <summary>
    /// A gap in the IDs of the files that no entry points into is what deleting a version
    /// leaves behind, and it is not damage
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AGapInTheFileIdsIsNotDamage()
    {
        var options = await BackupVersionsAsync();
        await ChangeDatabaseAsync(options, cmd =>
        {
            var second = VersionsOfChangedFile(cmd)[1];
            Execute(cmd, @"DELETE FROM ""FilesetEntry"" WHERE ""FileID"" = @Id", second);
            Execute(cmd, @"DELETE FROM ""FileLookup"" WHERE ""ID"" = @Id", second);
        });

        Assert.DoesNotThrowAsync(async () => await VerifyAsync(options, true));
    }

    /// <summary>
    /// A fileset whose volume was not uploaded is incomplete when it has entries, and only then
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AFilesetThatWasNotUploadedIsIncompleteWhenItHasEntries()
    {
        var options = await BackupVersionsAsync();

        async Task<long[]> IncompleteAsync()
        {
            await using var db = await LocalDatabase.CreateLocalDatabaseAsync(this.DBFILE, "verify", true, null, CancellationToken.None);
            return await db.GetIncompleteFilesetsAsync(CancellationToken.None).Select(x => x.Key).ToArrayAsync();
        }

        Assert.That(await IncompleteAsync(), Is.Empty, "Every fileset of a finished backup is complete");

        var newest = -1L;
        await ChangeDatabaseAsync(options, cmd =>
        {
            newest = NewestFileset(cmd);
            Execute(cmd, @"UPDATE ""Remotevolume"" SET ""State"" = 'Uploading' WHERE ""ID"" = (SELECT ""VolumeID"" FROM ""Fileset"" WHERE ""ID"" = @Id)", newest);
        });
        Assert.That(await IncompleteAsync(), Is.EqualTo(new[] { newest }));

        await ChangeDatabaseAsync(options, cmd => Execute(cmd, @"DELETE FROM ""FilesetEntry"" WHERE ""FilesetID"" = @Id", newest));
        Assert.That(await IncompleteAsync(), Is.Empty, "A fileset without entries has not been started");
    }

    /// <summary>
    /// The path that tells which system the backup is from does that for this system
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task ThePathProbeAnswersForTheSystemOfTheBackup()
    {
        var options = await BackupVersionsAsync();

        await using var db = await LocalBackupDatabase.CreateAsync(this.DBFILE, new Options(options), CancellationToken.None);
        var path = await db.GetFirstPathAsync(CancellationToken.None);

        Assert.That(path, Is.Not.Null.And.Not.Empty);
        Assert.That(Util.GuessDirSeparator(path), Is.EqualTo(Util.DirectorySeparatorString));
    }
}
