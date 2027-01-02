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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Tests for duplicate path detection and cleanup in filesets.
    /// </summary>
    [TestFixture]
    public class DuplicatePathTests : BasicSetupHelper
    {
        /// <summary>
        /// Tests that RemoveDuplicatePathsFromFileset correctly removes duplicate entries.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestRemoveDuplicatePathsFromFilesetAsync()
        {
            // Create test files
            var testFile = Path.Combine(DATAFOLDER, "duplicate.txt");
            File.WriteAllText(testFile, "content");

            // Run initial backup
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.BackupAsync([DATAFOLDER]);
                Assert.AreEqual(0, results.Errors.Count(), "Initial backup should succeed");
            }

            // Manually inject duplicate entries into the database
            // The database path is specified in TestOptions["dbpath"] = DBFILE
            var dbPath = DBFILE;
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();

                // Get the current fileset ID
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT ""ID"" FROM ""Fileset"" ORDER BY ""Timestamp"" DESC LIMIT 1
                    ";
                    var filesetId = (long)(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.Greater(filesetId, 0, "Should have a fileset");

                    // Get the FileID for our test file
                    // The "File" view already combines Prefix + Path
                    // We need to search for the path ending with our filename
                    // Use Path.Combine for cross-platform path handling
                    var searchPath = Path.Combine(DATAFOLDER, "duplicate.txt");
                    // Normalize path separators for the database query
                    // The database stores paths with the system's directory separator
                    searchPath = searchPath.Replace('/', Path.DirectorySeparatorChar);
                    cmd.CommandText = @"
                        SELECT ""ID"" FROM ""File""
                        WHERE ""Path"" = @Path
                        ORDER BY ""ID"" DESC LIMIT 1
                    ";
                    cmd.Parameters.AddWithValue("@Path", searchPath);
                    var fileId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.Greater(fileId, 0, "Should have a file entry");

                    // Insert a duplicate entry with the same FileID
                    // This will fail due to the composite primary key constraint
                    // Instead, we need to create a different File entry with the same path
                    // First, get the existing FileLookup entry details
                    cmd.CommandText = @"
                        SELECT fl.""PrefixID"", fl.""Path"", fl.""BlocksetID"", fl.""MetadataID""
                        FROM ""FileLookup"" fl
                        WHERE fl.""ID"" = @FileId
                    ";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@FileId", fileId);
                    long prefixId = 0, blocksetId = 0, metadataId = 0;
                    string filePath = "";
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            prefixId = reader.GetInt64(0);
                            filePath = reader.GetString(1);
                            blocksetId = reader.GetInt64(2);
                            metadataId = reader.GetInt64(3);
                        }
                    }

                    // Insert a new FileLookup entry with a different ID but same path
                    // Need a different blockset ID to avoid FileLookup unique constraint
                    cmd.CommandText = @"SELECT ""ID"" FROM ""Blockset"" WHERE ""ID"" != @BlocksetId LIMIT 1";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@BlocksetId", blocksetId);
                    var altBlocksetIdObj = await cmd.ExecuteScalarAsync();
                    long altBlocksetId;

                    if (altBlocksetIdObj == null)
                    {
                        // Need to create a new blockset
                        cmd.CommandText = @"
                            INSERT INTO ""Blockset"" (""Length"", ""FullHash"")
                            VALUES (0, 'abc123');
                            SELECT last_insert_rowid();
                        ";
                        altBlocksetId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
                    }
                    else
                    {
                        altBlocksetId = Convert.ToInt64(altBlocksetIdObj);
                    }
                    Assert.Greater(altBlocksetId, 0, "Should have an alternative blockset");

                    // This simulates having two different versions of the same file
                    cmd.CommandText = @"
                        INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                        VALUES (@PrefixId, @Path, @BlocksetId, @MetadataId);
                        SELECT last_insert_rowid();
                    ";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@PrefixId", prefixId);
                    cmd.Parameters.AddWithValue("@Path", filePath);
                    cmd.Parameters.AddWithValue("@BlocksetId", altBlocksetId);
                    cmd.Parameters.AddWithValue("@MetadataId", metadataId);
                    var newFileId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.Greater(newFileId, 0, "Should have created a new File entry");

                    // Now insert the duplicate FilesetEntry with the new FileID
                    cmd.CommandText = @"
                        INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                        VALUES (@FilesetId, @FileId, @LastModified)
                    ";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@FilesetId", filesetId);
                    cmd.Parameters.AddWithValue("@FileId", newFileId);
                    cmd.Parameters.AddWithValue("@LastModified", DateTime.UtcNow.Ticks);
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            // Now run the repair command which should fix the duplicates
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.RepairAsync();
                Assert.AreEqual(0, results.Errors.Count(), "Repair should succeed");
            }

            // Verify no duplicates remain
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT f.""Path"", COUNT(*) as cnt
                            FROM ""FilesetEntry"" fe
                            JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                            GROUP BY f.""Path""
                            HAVING cnt > 1
                        )
                    ";
                    var duplicateCount = (long)(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.AreEqual(0, duplicateCount, "Database should have no duplicate paths after repair");
                }
            }
        }

        /// <summary>
        /// Tests that backup with --changed-files option does not create duplicates.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestChangedFilesDoesNotCreateDuplicatesAsync()
        {
            // Setup: Create test files
            var testFile1 = Path.Combine(DATAFOLDER, "file1.txt");
            var testFile2 = Path.Combine(DATAFOLDER, "file2.txt");

            File.WriteAllText(testFile1, "Initial content 1");
            File.WriteAllText(testFile2, "Initial content 2");

            // Step 1: Do initial backup
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var backupResults = await c.BackupAsync([DATAFOLDER]);
                Assert.AreEqual(0, backupResults.Errors.Count());
            }

            // Step 2: Modify one file
            File.WriteAllText(testFile1, "Modified content 1");

            // Step 3: Do backup with --changed-files
            var changedFilesOptions = new Dictionary<string, string?>(TestOptions)
            {
                ["changed-files"] = testFile1
            };

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, changedFilesOptions, null))
            {
                var backupResults = await c.BackupAsync([DATAFOLDER]);
                Assert.AreEqual(0, backupResults.Errors.Count());
            }

            // Step 4: Verify no duplicates in database
            var dbPath = DBFILE;
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT f.""Path"", COUNT(*) as cnt
                            FROM ""FilesetEntry"" fe
                            JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                            GROUP BY fe.""FilesetID"", f.""Path""
                            HAVING cnt > 1
                        )
                    ";
                    var duplicateCount = (long)((await cmd.ExecuteScalarAsync()) ?? 0);
                    Assert.AreEqual(0, duplicateCount, "Database should have no duplicate paths");
                }
            }
        }

        /// <summary>
        /// Tests that the repair command correctly handles multiple filesets with duplicates.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestRepairFixesDuplicatesAcrossMultipleFilesetsAsync()
        {
            // Create test files
            var testFile = Path.Combine(DATAFOLDER, "test.txt");
            File.WriteAllText(testFile, "content v1");

            // Run multiple backups
            for (int i = 0; i < 3; i++)
            {
                File.WriteAllText(testFile, $"content v{i + 1}");
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
                {
                    var results = await c.BackupAsync([DATAFOLDER]);
                    Assert.AreEqual(0, results.Errors.Count(), $"Backup {i + 1} should succeed");
                }
            }

            // Manually inject duplicates into all filesets
            var dbPath = DBFILE;
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    // Get all fileset IDs
                    cmd.CommandText = @"SELECT ""ID"" FROM ""Fileset""";
                    var filesetIds = new List<long>();
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            filesetIds.Add(reader.GetInt64(0));
                        }
                    }

                    // Get the FileID for our test file
                    // The "File" view already combines Prefix + Path
                    // Use Path.Combine for cross-platform path handling
                    var searchPath = Path.Combine(DATAFOLDER, "test.txt");
                    // Normalize path separators for the database query
                    // The database stores paths with the system's directory separator
                    searchPath = searchPath.Replace('/', Path.DirectorySeparatorChar);
                    cmd.CommandText = @"
                        SELECT ""ID"" FROM ""File""
                        WHERE ""Path"" = @Path
                        ORDER BY ""ID"" DESC LIMIT 1
                    ";
                    cmd.Parameters.AddWithValue("@Path", searchPath);
                    var fileId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.Greater(fileId, 0, "Should have found the test file in the database");

                    // Get the existing FileLookup entry details to create a duplicate
                    cmd.CommandText = @"
                        SELECT fl.""PrefixID"", fl.""Path"", fl.""BlocksetID"", fl.""MetadataID""
                        FROM ""FileLookup"" fl
                        WHERE fl.""ID"" = @FileId
                    ";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@FileId", fileId);
                    long prefixId = 0, blocksetId = 0, metadataId = 0;
                    string filePath = "";
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            prefixId = reader.GetInt64(0);
                            filePath = reader.GetString(1);
                            blocksetId = reader.GetInt64(2);
                            metadataId = reader.GetInt64(3);
                        }
                    }

                    // Get a different blockset ID to avoid unique constraint on FileLookup
                    // First try to find an existing blockset with different ID
                    cmd.CommandText = @"SELECT ""ID"" FROM ""Blockset"" WHERE ""ID"" != @BlocksetId LIMIT 1";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@BlocksetId", blocksetId);
                    var altBlocksetIdObj = await cmd.ExecuteScalarAsync();
                    long altBlocksetId;

                    if (altBlocksetIdObj == null)
                    {
                        // Need to create a new blockset - insert an empty blockset
                        cmd.CommandText = @"
                            INSERT INTO ""Blockset"" (""Length"", ""FullHash"")
                            VALUES (0, 'abc123');
                            SELECT last_insert_rowid();
                        ";
                        altBlocksetId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);
                    }
                    else
                    {
                        altBlocksetId = Convert.ToInt64(altBlocksetIdObj);
                    }
                    Assert.Greater(altBlocksetId, 0, "Should have an alternative blockset");

                    // Insert duplicate entries for each fileset with a new FileLookup entry
                    foreach (var filesetId in filesetIds)
                    {
                        // For each fileset, we need a unique FileLookup entry
                        // Create a new blockset for each duplicate to ensure uniqueness
                        cmd.CommandText = @"
                            INSERT INTO ""Blockset"" (""Length"", ""FullHash"")
                            VALUES (@Length, @Hash);
                            SELECT last_insert_rowid();
                        ";
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@Length", filesetId); // Use filesetId to make it unique
                        cmd.Parameters.AddWithValue("@Hash", $"hash{filesetId}");
                        var uniqueBlocksetId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);

                        // Create a new FileLookup entry with same path but unique blockset
                        cmd.CommandText = @"
                            INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                            VALUES (@PrefixId, @Path, @BlocksetId, @MetadataId);
                            SELECT last_insert_rowid();
                        ";
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@PrefixId", prefixId);
                        cmd.Parameters.AddWithValue("@Path", filePath);
                        cmd.Parameters.AddWithValue("@BlocksetId", uniqueBlocksetId);
                        cmd.Parameters.AddWithValue("@MetadataId", metadataId);
                        var newFileId = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0);

                        // Insert the duplicate FilesetEntry
                        cmd.CommandText = @"
                            INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                            VALUES (@FilesetId, @FileId, @LastModified)
                        ";
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@FilesetId", filesetId);
                        cmd.Parameters.AddWithValue("@FileId", newFileId);
                        cmd.Parameters.AddWithValue("@LastModified", DateTime.UtcNow.Ticks);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
            }

            // Count duplicates before repair
            int duplicatesBeforeRepair;
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT fe.""FilesetID"", f.""Path"", COUNT(*) as cnt
                            FROM ""FilesetEntry"" fe
                            JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                            GROUP BY fe.""FilesetID"", f.""Path""
                            HAVING cnt > 1
                        )
                    ";
                    duplicatesBeforeRepair = (int)(long)(await cmd.ExecuteScalarAsync() ?? 0);
                }
            }

            Assert.Greater(duplicatesBeforeRepair, 0, "Should have duplicates before repair");

            // Clean up the fake blocksets we created to avoid consistency check failures
            // We need to delete the FilesetEntry rows that reference our fake blocksets first
            // Then delete the FileLookup entries, then the Blockset entries
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    // Delete FilesetEntry rows for our fake FileLookup entries
                    // (those with blockset IDs that have no BlocksetEntry entries)
                    cmd.CommandText = @"
                        DELETE FROM ""FilesetEntry""
                        WHERE ""FileID"" IN (
                            SELECT fl.""ID"" FROM ""FileLookup"" fl
                            JOIN ""Blockset"" bs ON fl.""BlocksetID"" = bs.""ID""
                            LEFT JOIN ""BlocksetEntry"" bse ON bs.""ID"" = bse.""BlocksetID""
                            WHERE bse.""BlocksetID"" IS NULL AND bs.""Length"" > 0
                        )
                    ";
                    await cmd.ExecuteNonQueryAsync();

                    // Delete the fake FileLookup entries
                    cmd.CommandText = @"
                        DELETE FROM ""FileLookup""
                        WHERE ""ID"" IN (
                            SELECT fl.""ID"" FROM ""FileLookup"" fl
                            JOIN ""Blockset"" bs ON fl.""BlocksetID"" = bs.""ID""
                            LEFT JOIN ""BlocksetEntry"" bse ON bs.""ID"" = bse.""BlocksetID""
                            WHERE bse.""BlocksetID"" IS NULL AND bs.""Length"" > 0
                        )
                    ";
                    await cmd.ExecuteNonQueryAsync();

                    // Delete the fake Blockset entries
                    cmd.CommandText = @"
                        DELETE FROM ""Blockset""
                        WHERE ""ID"" NOT IN (SELECT DISTINCT ""BlocksetID"" FROM ""BlocksetEntry"")
                        AND ""Length"" > 0
                    ";
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            // Run repair
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.RepairAsync();
                Assert.AreEqual(0, results.Errors.Count(), "Repair should succeed");
            }

            // Verify no duplicates after repair
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT fe.""FilesetID"", f.""Path"", COUNT(*) as cnt
                            FROM ""FilesetEntry"" fe
                            JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                            GROUP BY fe.""FilesetID"", f.""Path""
                            HAVING cnt > 1
                        )
                    ";
                    var duplicateCount = (long)(await cmd.ExecuteScalarAsync() ?? 0);
                    Assert.AreEqual(0, duplicateCount, "Database should have no duplicate paths after repair");
                }
            }
        }

        /// <summary>
        /// Tests that normal backup without duplicates works correctly.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestNormalBackupHasNoDuplicatesAsync()
        {
            // Create test files
            var testFile1 = Path.Combine(DATAFOLDER, "file1.txt");
            var testFile2 = Path.Combine(DATAFOLDER, "file2.txt");
            var testFile3 = Path.Combine(DATAFOLDER, "file3.txt");

            File.WriteAllText(testFile1, "content 1");
            File.WriteAllText(testFile2, "content 2");
            File.WriteAllText(testFile3, "content 3");

            // Run backup
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.BackupAsync([DATAFOLDER]);
                Assert.AreEqual(0, results.Errors.Count());
            }

            // Verify no duplicates
            var dbPath = DBFILE;
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM (
                            SELECT fe.""FilesetID"", f.""Path"", COUNT(*) as cnt
                            FROM ""FilesetEntry"" fe
                            JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                            GROUP BY fe.""FilesetID"", f.""Path""
                            HAVING cnt > 1
                        )
                    ";
                    var duplicateCount = (long)((await cmd.ExecuteScalarAsync()) ?? 0);
                    Assert.AreEqual(0, duplicateCount, "Normal backup should not create duplicates");
                }
            }
        }

        /// <summary>
        /// The repair checks one version at a time: in the version with a duplicate it keeps the newest entry of
        /// the path, and a version without duplicates is left as it is.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestRepairKeepsNewestEntryAndLeavesOtherVersionsAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            File.WriteAllText(Path.Combine(DATAFOLDER, "file1.txt"), "content 1");
            File.WriteAllText(Path.Combine(DATAFOLDER, "file2.txt"), "content 2");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                Assert.AreEqual(0, (await c.BackupAsync([DATAFOLDER])).Errors.Count());

            File.WriteAllText(Path.Combine(DATAFOLDER, "file2.txt"), "content 2, changed");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                Assert.AreEqual(0, (await c.BackupAsync([DATAFOLDER])).Errors.Count());

            async Task<List<long>> QueryIdsAsync(string sql)
            {
                var ids = new List<long>();
                using var connection = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
                await connection.OpenAsync();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                    ids.Add(rd.GetInt64(0));
                return ids;
            }

            var filesets = await QueryIdsAsync(@"SELECT ""ID"" FROM ""Fileset"" ORDER BY ""Timestamp""");
            Assert.AreEqual(2, filesets.Count, "Each backup should have made a version");
            var first = filesets[0];
            var second = filesets[1];

            // The first version gets a second, newer entry with the path of file1.txt
            var originalId = (await QueryIdsAsync($@"
                SELECT ""E"".""FileID"" FROM ""FilesetEntry"" ""E"" JOIN ""FileLookup"" ""F"" ON ""F"".""ID"" = ""E"".""FileID""
                WHERE ""E"".""FilesetID"" = {first} AND ""F"".""Path"" = 'file1.txt'")).Single();
            await QueryIdsAsync($@"
                INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                SELECT ""PrefixID"", ""Path"", -100, ""MetadataID"" FROM ""FileLookup"" WHERE ""ID"" = {originalId};
                INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                VALUES ({first}, (SELECT MAX(""ID"") FROM ""FileLookup""), 0);
                SELECT 0;");
            var newestId = (await QueryIdsAsync(@"SELECT MAX(""ID"") FROM ""FileLookup""")).Single();

            string entriesOf(long fileset) => $@"SELECT ""FileID"" FROM ""FilesetEntry"" WHERE ""FilesetID"" = {fileset} ORDER BY ""FileID""";
            var firstBefore = await QueryIdsAsync(entriesOf(first));
            var secondBefore = await QueryIdsAsync(entriesOf(second));
            CollectionAssert.Contains(firstBefore, originalId);
            CollectionAssert.Contains(firstBefore, newestId);

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                await c.RepairAsync();

            var firstAfter = await QueryIdsAsync(entriesOf(first));
            CollectionAssert.AreEqual(firstBefore.Where(x => x != originalId).ToList(), firstAfter, "Only the older entry of the duplicate path should be removed");
            CollectionAssert.AreEqual(secondBefore, await QueryIdsAsync(entriesOf(second)), "A version without duplicates should be left as it is");
        }

        /// <summary>
        /// The repair compares the paths as prefix and name, which only identifies a path when every path is
        /// split the same way. A database with a path that is split differently is compared on the full paths,
        /// so a duplicate that is stored under another prefix and name is still found.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestRepairFindsDuplicateStoredUnderAnotherSplitAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            File.WriteAllText(Path.Combine(DATAFOLDER, "file1.txt"), "content 1");
            File.WriteAllText(Path.Combine(DATAFOLDER, "file2.txt"), "content 2");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                Assert.AreEqual(0, (await c.BackupAsync([DATAFOLDER])).Errors.Count());

            async Task<bool> SplitDiffersAsync()
            {
                await using var db = await Library.Main.Database.Local.LocalRepairDatabase.CreateRepairDatabaseAsync(DBFILE, null, System.Threading.CancellationToken.None);
                return await db.HasPathsSplitDifferentlyAsync(System.Threading.CancellationToken.None);
            }

            async Task<long> ScalarAsync(string sql)
            {
                using var connection = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
                await connection.OpenAsync();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            Assert.IsFalse(await SplitDiffersAsync(), "A backup should split every path the usual way");

            var lastFileId = await ScalarAsync(@"SELECT MAX(""ID"") FROM ""FileLookup""");

            // file1.txt a second time in the version, split one folder higher: the prefix is that of the
            // folder holding the file, and the name is the folder and the file
            var inserted = await ScalarAsync(@"
                INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                SELECT ""D"".""PrefixID"", ""D"".""Path"" || ""F"".""Path"", ""F"".""BlocksetID"", ""F"".""MetadataID""
                FROM ""FileLookup"" ""F""
                JOIN ""PathPrefix"" ""P"" ON ""P"".""ID"" = ""F"".""PrefixID""
                JOIN ""FileLookup"" ""D"" ON ""D"".""ID"" = (SELECT ""ID"" FROM ""File"" WHERE ""Path"" = ""P"".""Prefix"" LIMIT 1)
                WHERE ""F"".""Path"" = 'file1.txt';
                INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                SELECT (SELECT MAX(""ID"") FROM ""Fileset""), ""ID"", 0 FROM ""FileLookup"" WHERE ""ID"" > " + lastFileId + @";
                SELECT COUNT(*) FROM ""FileLookup"" WHERE ""ID"" > " + lastFileId + ";");
            Assert.AreEqual(1, inserted, "The entry with the other split should be in the database");

            var duplicatePathsSql = @"
                SELECT COUNT(*) FROM (
                    SELECT 1 FROM ""FilesetEntry"" fe JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                    GROUP BY fe.""FilesetID"", f.""Path"" HAVING COUNT(*) > 1)";
            Assert.AreEqual(1, await ScalarAsync(duplicatePathsSql), "The path should be twice in the version");
            Assert.IsTrue(await SplitDiffersAsync(), "The entry that is split one folder higher should be noticed");

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                await c.RepairAsync();

            Assert.AreEqual(0, await ScalarAsync(duplicatePathsSql), "The repair should remove the duplicate stored under another split");
        }

        /// <summary>
        /// The paths the split check is tried on: Windows drive, UNC and mixed-separator paths, Unix paths,
        /// folders, roots, repeated separators, and a backslash that is part of a Unix name.
        /// </summary>
        private static readonly string[] SplitCheckPaths =
        [
            @"C:\Users\alice\report.docx",
            @"C:\Users\alice\Documents\",
            @"C:\",
            @"C:\file.txt",
            @"C:/Users/alice/report.docx",
            @"C:\Users/alice\mixed/report.docx",
            @"C:\Users\alice\Documents\\",
            @"\\server\share\folder\file.txt",
            @"\\server\share\folder\",
            @"D:\folder with space\file.name.with.dots",
            "/",
            "/file.txt",
            "/home/alice/report.docx",
            "/home/alice/Documents/",
            "/home/alice/Documents//",
            @"/home/alice/back\slash.txt",
            @"/home/alice/folder\/",
        ];

        /// <summary>
        /// The split check has the rule of <see cref="Library.Main.Database.Local.LocalDatabase.SplitIntoPrefixAndName"/>
        /// in SQL. Every way of cutting a path into a prefix and a name is tried, for Windows and Unix paths: the
        /// check must accept the cut the method makes, and no other.
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TestSplitCheckAgreesWithSplitIntoPrefixAndNameAsync()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            File.WriteAllText(Path.Combine(DATAFOLDER, "file1.txt"), "content 1");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                Assert.AreEqual(0, (await c.BackupAsync([DATAFOLDER])).Errors.Count());

            async Task ExecuteAsync(string sql, string prefix, string name)
            {
                using var connection = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
                await connection.OpenAsync();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("@Prefix", prefix);
                cmd.Parameters.AddWithValue("@Name", name);
                await cmd.ExecuteNonQueryAsync();
            }

            async Task<bool> SplitDiffersAsync()
            {
                await using var db = await Library.Main.Database.Local.LocalRepairDatabase.CreateRepairDatabaseAsync(DBFILE, null, System.Threading.CancellationToken.None);
                return await db.HasPathsSplitDifferentlyAsync(System.Threading.CancellationToken.None);
            }

            Assert.IsFalse(await SplitDiffersAsync(), "A backup should split every path the usual way");

            var accepted = 0;
            var rejected = 0;
            foreach (var path in SplitCheckPaths)
            {
                var usual = Library.Main.Database.Local.LocalDatabase.SplitIntoPrefixAndName(path);
                Assert.AreEqual(path, usual.Key + usual.Value, "The split should keep the whole path");

                for (var cut = 0; cut <= path.Length; cut++)
                {
                    var prefix = path.Substring(0, cut);
                    var name = path.Substring(cut);
                    var isUsual = prefix == usual.Key && name == usual.Value;

                    // -4242 marks the entry of this test, to remove it again
                    await ExecuteAsync(@"
                        INSERT OR IGNORE INTO ""PathPrefix"" (""Prefix"") VALUES (@Prefix);
                        INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                        SELECT ""ID"", @Name, -4242, -4242 FROM ""PathPrefix"" WHERE ""Prefix"" = @Prefix;", prefix, name);

                    Assert.AreEqual(!isUsual, await SplitDiffersAsync(),
                        $"The path '{path}' cut into prefix '{prefix}' and name '{name}' should be {(isUsual ? "accepted as the usual split" : "noticed as split differently")}");

                    await ExecuteAsync(@"DELETE FROM ""FileLookup"" WHERE ""BlocksetID"" = -4242;", prefix, name);

                    if (isUsual)
                        accepted++;
                    else
                        rejected++;
                }
            }

            // An entry whose prefix is missing has no full path, and counts as split differently
            await ExecuteAsync(@"
                INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                SELECT MAX(""ID"") + 1000, @Name, -4242, -4242 FROM ""PathPrefix"";", "", "orphan.txt");
            Assert.IsTrue(await SplitDiffersAsync(), "An entry whose prefix is missing should be noticed");
            await ExecuteAsync(@"DELETE FROM ""FileLookup"" WHERE ""BlocksetID"" = -4242;", "", "");
            Assert.IsFalse(await SplitDiffersAsync(), "The database should be as it was after the entries of the test are removed");

            Assert.AreEqual(SplitCheckPaths.Length, accepted, "Each path should have exactly one usual split");
            Assert.Greater(rejected, accepted, "The other cuts of the paths should have been tried");
        }

        /// <summary>
        /// The repair removes a duplicate of a Windows path, whether its two entries are split the usual way,
        /// and are found as the same prefix and name, or one of them is split another way, and they are found
        /// by their full paths. The second case has the split of the upgrade that introduced the prefixes, which
        /// stored a Windows folder as the whole path with an empty name.
        /// </summary>
        /// <param name="prefix">The prefix of the first entry</param>
        /// <param name="name">The name of the first entry</param>
        /// <param name="otherPrefix">The prefix of the second entry</param>
        /// <param name="otherName">The name of the second entry</param>
        /// <param name="splitDiffers">Whether the split check should notice the entries</param>
        [Test]
        [Category("Targeted")]
        [TestCase(@"C:\Users\alice\", "report.docx", @"C:\Users\alice\", "report.docx", false)]
        [TestCase(@"\\server\share\", @"folder\", @"\\server\share\", @"folder\", false)]
        [TestCase(@"C:\Users\alice\", @"Documents\", @"C:\Users\alice\Documents\", "", true)]
        [TestCase(@"C:\Users\alice\", "report.docx", "", @"C:\Users\alice\report.docx", true)]
        public async Task TestRepairRemovesDuplicateWindowsPathAsync(string prefix, string name, string otherPrefix, string otherName, bool splitDiffers)
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            File.WriteAllText(Path.Combine(DATAFOLDER, "file1.txt"), "content 1");
            File.WriteAllText(Path.Combine(DATAFOLDER, "file2.txt"), "content 2");
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                Assert.AreEqual(0, (await c.BackupAsync([DATAFOLDER])).Errors.Count());

            async Task<long> ScalarAsync(string sql, string entryPrefix, string entryName)
            {
                using var connection = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
                await connection.OpenAsync();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("@Prefix", entryPrefix);
                cmd.Parameters.AddWithValue("@Name", entryName);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            // Each entry is added to the version with the content of one of the files of the backup, so the
            // database stays consistent: the entries differ in content, as two entries of one path do
            var addEntrySql = @"
                INSERT OR IGNORE INTO ""PathPrefix"" (""Prefix"") VALUES (@Prefix);
                INSERT INTO ""FileLookup"" (""PrefixID"", ""Path"", ""BlocksetID"", ""MetadataID"")
                SELECT ""P"".""ID"", @Name, ""F"".""BlocksetID"", ""F"".""MetadataID""
                FROM ""PathPrefix"" ""P"", ""FileLookup"" ""F"" WHERE ""P"".""Prefix"" = @Prefix AND ""F"".""Path"" = '{0}';
                INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                VALUES ((SELECT MAX(""ID"") FROM ""Fileset""), (SELECT MAX(""ID"") FROM ""FileLookup""), 0);
                SELECT MAX(""ID"") FROM ""FileLookup"";";
            var firstId = await ScalarAsync(string.Format(addEntrySql, "file1.txt"), prefix, name);
            var secondId = await ScalarAsync(string.Format(addEntrySql, "file2.txt"), otherPrefix, otherName);
            Assert.Greater(secondId, firstId, "Both entries should be in the database");

            var entriesOfPathSql = @"
                SELECT COUNT(*) FROM ""FilesetEntry"" fe JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                WHERE f.""Path"" = @Prefix || @Name";
            Assert.AreEqual(2, await ScalarAsync(entriesOfPathSql, prefix, name), "The path should be twice in the version");

            await using (var db = await Library.Main.Database.Local.LocalRepairDatabase.CreateRepairDatabaseAsync(DBFILE, null, System.Threading.CancellationToken.None))
                Assert.AreEqual(splitDiffers, await db.HasPathsSplitDifferentlyAsync(System.Threading.CancellationToken.None), "The split check should only notice an entry that is split another way");

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
                await c.RepairAsync();

            Assert.AreEqual(1, await ScalarAsync(entriesOfPathSql, prefix, name), "The repair should leave the path once in the version");
            Assert.AreEqual(1, await ScalarAsync($@"SELECT COUNT(*) FROM ""FilesetEntry"" WHERE ""FileID"" = {secondId} AND @Prefix != @Name", prefix, name), "The newest entry should be the one that is kept");
        }
    }
}
