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
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.SQLiteHelper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Measures how building the synthetic filelist scales with the number of paths, as reported in
/// https://forum.duplicati.com/t/backup-stalled/23125 where a backup that was interrupted after
/// adding a few million files spent days in "Uploading filelist from previous interrupted backup".
///
/// Backing up millions of files is too slow for a test, so the database is filled directly with
/// the rows such a backup leaves behind: a completed version, and a version that was interrupted
/// after it had recorded some unchanged, some changed and a lot of new files. The test then runs
/// the database steps of <see cref="Library.Main.Operation.Backup.UploadSyntheticFilelist"/>.
///
/// The number of paths is taken from the environment variable <c>SYNTHETIC_FILELIST_PATHS</c>,
/// so the size from the report (3-4 million) can be run by hand.
/// </summary>
public class SyntheticFilelistScalingTests : BasicSetupHelper
{
    /// <summary>
    /// The environment variable that sets the number of paths in the synthetic filelist
    /// </summary>
    private const string PATHS_ENVIRONMENT_VARIABLE = "SYNTHETIC_FILELIST_PATHS";

    /// <summary>
    /// The number of paths used when the environment variable is not set
    /// </summary>
    private const long DEFAULT_PATHS = 200_000;

    /// <summary>
    /// The number of files in each folder
    /// </summary>
    private const long FILES_PER_FOLDER = 100;

    /// <summary>
    /// The layout of the simulated backup
    /// </summary>
    /// <param name="Previous">The number of files in the completed version</param>
    /// <param name="Changed">The files of the completed version that the interrupted version recorded with new content</param>
    /// <param name="Unchanged">The files of the completed version that the interrupted version recorded unchanged</param>
    /// <param name="Added">The new files that the interrupted version recorded</param>
    private sealed record Layout(long Previous, long Changed, long Unchanged, long Added)
    {
        /// <summary>
        /// The number of file versions, each with its own content and metadata
        /// </summary>
        public long Versions => Previous + Changed + Added;

        /// <summary>
        /// The number of distinct paths, which is what the synthetic filelist has to hold
        /// </summary>
        public long Paths => Previous + Added;

        /// <summary>
        /// The number of entries the interrupted version recorded
        /// </summary>
        public long Interrupted => Changed + Unchanged + Added;
    }

    /// <summary>
    /// The ID of the completed fileset
    /// </summary>
    private const long PREVIOUS_FILESET_ID = 1;

    /// <summary>
    /// The ID of the interrupted fileset
    /// </summary>
    private const long INTERRUPTED_FILESET_ID = 2;

    /// <summary>
    /// Runs a statement on the connection used to fill the database
    /// </summary>
    private static void Execute(SqliteConnection con, string sql, params (string Name, long Value)[] parameters)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Reads a single number from the database
    /// </summary>
    private static long Scalar(SqliteConnection con, string sql, params (string Name, long Value)[] parameters)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Fills an empty database with the rows of a completed and an interrupted backup.
    ///
    /// File version <c>k</c> has the data block and blockset <c>2k - 1</c>, the metadata block and
    /// blockset <c>2k</c>, and the metadataset and file ID <c>k</c>. The versions are laid out as
    /// the completed files, then the changed files (new versions of the first paths), then the
    /// added files.
    /// </summary>
    private static void Populate(SqliteConnection con, Layout layout, long previousTimestamp, long interruptedTimestamp)
    {
        Execute(con, "PRAGMA synchronous = OFF");
        Execute(con, "PRAGMA journal_mode = OFF");
        Execute(con, "PRAGMA cache_size = -400000");
        Execute(con, "BEGIN");

        const string NUMBERS = @"WITH RECURSIVE ""N""(""i"") AS (SELECT 1 UNION ALL SELECT ""i"" + 1 FROM ""N"" WHERE ""i"" < @Count) ";

        Execute(con, @"
            INSERT INTO ""Remotevolume"" (""ID"", ""OperationID"", ""Name"", ""Type"", ""Size"", ""Hash"", ""State"", ""VerificationCount"", ""DeleteGraceTime"", ""ArchiveTime"", ""LockExpirationTime"")
            VALUES
                (1, 1, 'duplicati-b00000000000000000000000000000001.dblock.zip.aes', 'Blocks', 1000, 'hash', 'Verified', 0, 0, 0, 0),
                (2, 1, 'duplicati-20200101T000000Z.dlist.zip.aes', 'Files', 1000, 'hash', 'Verified', 0, 0, 0, 0),
                (3, 1, 'duplicati-20200102T000000Z.dlist.zip.aes', 'Files', -1, NULL, 'Temporary', 0, 0, 0, 0)
        ");

        Execute(con, @"
            INSERT INTO ""Fileset"" (""ID"", ""OperationID"", ""VolumeID"", ""IsFullBackup"", ""Timestamp"")
            VALUES (@PreviousId, 1, 2, 1, @PreviousTimestamp), (@InterruptedId, 1, 3, 0, @InterruptedTimestamp)
        ", ("@PreviousId", PREVIOUS_FILESET_ID), ("@InterruptedId", INTERRUPTED_FILESET_ID), ("@PreviousTimestamp", previousTimestamp), ("@InterruptedTimestamp", interruptedTimestamp));

        Execute(con, NUMBERS + @"
            INSERT INTO ""PathPrefix"" (""ID"", ""Prefix"")
            SELECT ""i"", printf('/source/data/folder_%07d/', ""i"") FROM ""N""
        ", ("@Count", (layout.Paths + FILES_PER_FOLDER - 1) / FILES_PER_FOLDER));

        // Hashes are 44 characters, like the Base64 form of a SHA-256 hash
        Execute(con, NUMBERS + @"
            INSERT INTO ""Block"" (""ID"", ""Hash"", ""Size"", ""VolumeID"")
            SELECT ""i"", printf('%043d=', ""i""), CASE WHEN ""i"" % 2 = 1 THEN 1000 ELSE 100 END, 1 FROM ""N""
        ", ("@Count", layout.Versions * 2));

        Execute(con, NUMBERS + @"
            INSERT INTO ""Blockset"" (""ID"", ""Length"", ""FullHash"")
            SELECT ""i"", CASE WHEN ""i"" % 2 = 1 THEN 1000 ELSE 100 END, printf('%043d=', ""i"") FROM ""N""
        ", ("@Count", layout.Versions * 2));

        Execute(con, NUMBERS + @"
            INSERT INTO ""BlocksetEntry"" (""BlocksetID"", ""Index"", ""BlockID"")
            SELECT ""i"", 0, ""i"" FROM ""N""
        ", ("@Count", layout.Versions * 2));

        Execute(con, NUMBERS + @"
            INSERT INTO ""Metadataset"" (""ID"", ""BlocksetID"")
            SELECT ""i"", ""i"" * 2 FROM ""N""
        ", ("@Count", layout.Versions));

        // The path of a version: the completed files have their own, the changed files reuse
        // the first paths, and the added files continue after the completed ones
        Execute(con, NUMBERS + @",
            ""V"" AS (
                SELECT
                    ""i"" AS ""ID"",
                    CASE
                        WHEN ""i"" <= @Previous THEN ""i""
                        WHEN ""i"" <= @Previous + @Changed THEN ""i"" - @Previous
                        ELSE ""i"" - @Changed
                    END AS ""PathIndex""
                FROM ""N""
            )
            INSERT INTO ""FileLookup"" (""ID"", ""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
            SELECT ""ID"", ((""PathIndex"" - 1) / @FilesPerFolder) + 1, printf('file_%09d.bin', ""PathIndex""), ""ID"" * 2 - 1, ""ID"" FROM ""V""
        ", ("@Count", layout.Versions), ("@Previous", layout.Previous), ("@Changed", layout.Changed), ("@FilesPerFolder", FILES_PER_FOLDER));

        Execute(con, NUMBERS + @"
            INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
            SELECT @FilesetId, ""i"", 1 FROM ""N""
        ", ("@Count", layout.Previous), ("@FilesetId", PREVIOUS_FILESET_ID));

        // The unchanged files follow the changed ones in the completed version
        Execute(con, NUMBERS + @"
            INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
            SELECT @FilesetId, ""i"" + @Changed, 1 FROM ""N""
        ", ("@Count", layout.Unchanged), ("@FilesetId", INTERRUPTED_FILESET_ID), ("@Changed", layout.Changed));

        Execute(con, NUMBERS + @"
            INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
            SELECT @FilesetId, ""i"" + @Previous, 2 FROM ""N""
        ", ("@Count", layout.Changed + layout.Added), ("@FilesetId", INTERRUPTED_FILESET_ID), ("@Previous", layout.Previous));

        Execute(con, "COMMIT");
        Execute(con, "ANALYZE");
    }

    /// <summary>
    /// Runs a step and reports how long it took
    /// </summary>
    private static async Task<TimeSpan> TimeAsync(string name, Func<Task> step)
    {
        var sw = Stopwatch.StartNew();
        await step().ConfigureAwait(false);
        sw.Stop();
        await TestContext.Progress.WriteLineAsync($"{name}: {sw.Elapsed.TotalSeconds:F2}s");
        return sw.Elapsed;
    }

    [Test]
    [Category("Targeted")]
    public async Task SyntheticFilelistScalesWithTheNumberOfPaths()
    {
        var paths = long.TryParse(Environment.GetEnvironmentVariable(PATHS_ENVIRONMENT_VARIABLE), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p >= 1000
            ? p
            : DEFAULT_PATHS;

        // Half the paths were in the completed version, and the interrupted version got through
        // half of those (a tenth of them changed) and all the files that were added since
        var previous = paths / 2;
        var layout = new Layout(previous, previous / 10, previous / 2 - previous / 10, paths - previous);
        await TestContext.Progress.WriteLineAsync($"Paths: {layout.Paths}, completed version: {layout.Previous}, interrupted version: {layout.Interrupted} ({layout.Changed} changed, {layout.Unchanged} unchanged, {layout.Added} added)");

        var options = new Options(new Dictionary<string, string?>(this.TestOptions));
        var previousTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var interruptedTime = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var syntheticTime = interruptedTime.AddSeconds(1);

        // Create the schema, and the operation the rows are registered under
        await using (var setup = await LocalDatabase.CreateLocalDatabaseAsync(this.DBFILE, "Setup", true, null, CancellationToken.None))
        { }

        await TimeAsync("Fill the database", async () =>
        {
            await using var con = await SQLiteLoader.LoadConnectionAsync(this.DBFILE);
            Populate(con, layout, Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(previousTime), Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(interruptedTime));
        });
        await TestContext.Progress.WriteLineAsync($"Database size: {new FileInfo(this.DBFILE).Length / (1024 * 1024)} MiB");

        var total = TimeSpan.Zero;
        long syntheticFilesetId = -1;
        long writtenFiles;

        await using (var db = await LocalBackupDatabase.CreateAsync(this.DBFILE, options, CancellationToken.None))
        {
            // The same steps, in the same order, as UploadSyntheticFilelist
            using var fsw = new FilesetVolumeWriter(options, syntheticTime, await db.HasRawFileNamesAsync(CancellationToken.None));
            fsw.VolumeID = await db.RegisterRemoteVolumeAsync(fsw.RemoteFilename, RemoteVolumeType.Files, RemoteVolumeState.Temporary, CancellationToken.None);
            fsw.CreateFilesetFile(false);
            syntheticFilesetId = await db.CreateFilesetAsync(fsw.VolumeID, syntheticTime, CancellationToken.None);
            await db.LinkFilesetToVolumeAsync(syntheticFilesetId, fsw.VolumeID, CancellationToken.None);

            total += await TimeAsync("Append the interrupted version", () =>
                db.AppendFilesFromPreviousSetAsync(null, syntheticFilesetId, INTERRUPTED_FILESET_ID, syntheticTime, CancellationToken.None));
            total += await TimeAsync("Append the completed version", () =>
                db.AppendFilesFromPreviousSetAsync(null, syntheticFilesetId, PREVIOUS_FILESET_ID, syntheticTime, CancellationToken.None));
            total += await TimeAsync("Write the filelist", () =>
                db.WriteFilesetAsync(fsw, syntheticFilesetId, CancellationToken.None));

            writtenFiles = fsw.FileCount;
            total += await TimeAsync("Close the filelist", () =>
            {
                fsw.Close();
                return Task.CompletedTask;
            });

            await db.Transaction.CommitAsync(CancellationToken.None);
        }

        await TestContext.Progress.WriteLineAsync($"Synthetic filelist total: {total.TotalSeconds:F2}s, {total.TotalMilliseconds * 1000 / layout.Paths:F1}µs per path");

        await using (var con = await SQLiteLoader.LoadConnectionAsync(this.DBFILE))
        {
            var id = ("@FilesetId", syntheticFilesetId);

            Assert.That(Scalar(con, @"SELECT COUNT(*) FROM ""FilesetEntry"" WHERE ""FilesetID"" = @FilesetId", id), Is.EqualTo(layout.Paths),
                "The synthetic filelist should have one entry for each path");

            Assert.That(Scalar(con, @"
                SELECT COUNT(*) FROM (
                    SELECT DISTINCT ""fl"".""PrefixID"", ""fl"".""Path""
                    FROM ""FilesetEntry"" ""fe""
                    INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""fe"".""FileID""
                    WHERE ""fe"".""FilesetID"" = @FilesetId
                )", id), Is.EqualTo(layout.Paths),
                "No path should be in the synthetic filelist twice");

            // The changed files are the versions after the completed ones, and the completed
            // version of the same path must not have been picked up as well, or instead
            Assert.That(Scalar(con, @"
                SELECT COUNT(*) FROM ""FilesetEntry""
                WHERE ""FilesetID"" = @FilesetId AND ""FileID"" > @Previous AND ""FileID"" <= @Previous + @Changed
                ", id, ("@Previous", layout.Previous), ("@Changed", layout.Changed)), Is.EqualTo(layout.Changed),
                "The changed files should be listed with the version the interrupted backup recorded");

            Assert.That(Scalar(con, @"
                SELECT COUNT(*) FROM ""FilesetEntry""
                WHERE ""FilesetID"" = @FilesetId AND ""FileID"" <= @Changed
                ", id, ("@Changed", layout.Changed)), Is.EqualTo(0),
                "The completed version of a changed file should not be listed");

            // Everything the interrupted version did not get to comes from the completed version
            Assert.That(Scalar(con, @"
                SELECT COUNT(*) FROM ""FilesetEntry""
                WHERE ""FilesetID"" = @FilesetId AND ""FileID"" > @Changed AND ""FileID"" <= @Previous
                ", id, ("@Changed", layout.Changed), ("@Previous", layout.Previous)), Is.EqualTo(layout.Previous - layout.Changed),
                "The files the interrupted backup did not change should be listed with the completed version");
        }

        Assert.That(writtenFiles, Is.EqualTo(layout.Paths), "The filelist volume should hold one file for each path");

        // A generous bound: the steps are linear in the number of paths, and take a few
        // microseconds each, where the query this replaced needed days for millions of paths
        Assert.That(total.TotalMilliseconds * 1000 / layout.Paths, Is.LessThan(500),
            "Building the synthetic filelist took too long for each path");
    }
}
