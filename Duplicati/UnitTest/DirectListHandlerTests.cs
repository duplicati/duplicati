using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    [TestFixture]
    public class DirectListHandlerTests : BasicSetupHelper
    {
        [Test]
        public async Task ListFilesetsAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };

            for (var i = 0; i < 3; i++)
            {
                using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                {
                    // The source folder is intentionally empty, so the NoFilesInBackup warning is expected
                    TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }), ignoredWarnings: ["NoFilesInBackup"]);
                    var sets = await c.ListFilesetsAsync();
                    Assert.That(sets.Filesets.Count(), Is.EqualTo(i + 1));
                }
            }
        }

        /// <summary>
        /// The folders in a version were counted as files, so the number did not match the one from the list command
        /// </summary>
        [Test]
        public async Task ListFilesetsDoesNotCountFoldersAsFilesAsync()
        {
            Directory.CreateDirectory(Path.Combine(DATAFOLDER, "folder", "empty"));
            File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "abc");
            File.WriteAllText(Path.Combine(DATAFOLDER, "folder", "b.txt"), "de");
            File.WriteAllText(Path.Combine(DATAFOLDER, "folder", "no-content.txt"), "");

            using var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(TestOptions), null);
            TestUtils.AssertResults(await c.BackupAsync(new[] { DATAFOLDER }));

            var fileset = (await c.ListFilesetsAsync()).Filesets.Single();
            Assert.That((fileset.FileCount, fileset.FileSizes), Is.EqualTo(((long?)3, (long?)5)));

            var listed = (await c.ListAsync()).Filesets.Single();
            Assert.That((fileset.FileCount, fileset.FileSizes), Is.EqualTo(((long?)listed.FileCount, (long?)listed.FileSizes)), "Both lists show the same");
        }

        [Test]
        public async Task ListFolderContentsAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };

            var initial = new[] {
                "folder1/",
                "folder2/",
                "file1",
                "folder1/file1.txt",
                "folder1/file2.txt",
                "folder1/folder1/",
                "folder1/folder2/",
                "folder1/folder1/file1.txt",
                "folder1/folder2/file2.txt",
                "folder2/folder2/"
            };

            var add2 = new[] {
                "folder3/",
                "folder1/folder1/file3.txt",
            };

            var add3 = new[] {
                "folder1/folder1/file3.txt",
                "folder1/folder1/file4.txt"
            };

            IEnumerable<string> rootItems(IEnumerable<string> items)
                => items.Where(x => !x.Contains('/') || x.IndexOf('/') == x.Length - 1);

            void createStructure(IEnumerable<string> paths)
            {
                foreach (var p in paths)
                {
                    var path = Path.Combine(this.DATAFOLDER, p.Replace("/", Path.DirectorySeparatorChar.ToString()));
                    if (p.EndsWith("/"))
                        Directory.CreateDirectory(path);
                    else
                        File.WriteAllText(path, p);
                }
            }

            var sources = initial.Take(3).ToArray();

            var rounds = new[] {
                initial,
                initial.Concat(add2),
                initial.Concat(add3)
            };

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                foreach (var round in rounds)
                {
                    createStructure(round);
                    TestUtils.AssertResults(await c.BackupAsync(rootItems(round).Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString()))).ToArray()));
                }

                var sets = await c.ListFilesetsAsync();
                Assert.That(sets.Filesets.Count(), Is.EqualTo(rounds.Length));
            }

            var version = 0;
            foreach (var round in rounds.Reverse())
            {
                using (var c = new Controller("file://" + this.TARGETFOLDER, options.Expand(new { version = version }), null))
                {
                    // The source file1 brings its folder, which holds the other sources, so that
                    // folder is the only root (#6863), and the sources are listed in it
                    var files = await c.ListFolderAsync([""], 0, 0, false);
                    var root = Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);
                    Assert.That(files.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { root }));
                    Assert.That(files.Entries.Items.Single().IsDirectory, Is.True);

                    var work = new Queue<string>(new[] { root });
                    while (work.Count > 0)
                    {
                        var path = work.Dequeue();
                        var files2 = await c.ListFolderAsync(new[] { Path.Combine(this.DATAFOLDER, path.Replace("/", Path.DirectorySeparatorChar.ToString())) }, 0, 0, false);
                        var matches = round.Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString())))
                            .Where(x => x.StartsWith(path) && x.Length > path.Length && !x.Substring(path.Length, x.Length - path.Length - 1).Contains(Path.DirectorySeparatorChar))
                            .ToArray();

                        Assert.That(files2.Entries.Items.Count(), Is.EqualTo(matches.Length));
                        Assert.That(files2.Entries.Items.Count(x => x.IsDirectory), Is.EqualTo(matches.Count(x => x.EndsWith(Path.DirectorySeparatorChar))));
                        Assert.That(files2.Entries.Items.Count(x => !x.IsDirectory), Is.EqualTo(matches.Count(x => !x.EndsWith(Path.DirectorySeparatorChar))));
                        Assert.That(files2.Entries.Items.Count(x => matches.Contains(x.Path)), Is.EqualTo(matches.Length));

                        foreach (var match in matches)
                            if (match.EndsWith(Path.DirectorySeparatorChar))
                                work.Enqueue(match);
                    }
                }
                version++;
            }
        }

        /// <summary>
        /// With neither a time nor a version given, the folder listing is of the latest
        /// fileset, as the command's help text says. An explicit version still selects that one.
        /// </summary>
        [Test]
        public async Task ListFolder_NoTimeOrVersion_ListsTheLatestFilesetAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };
            var first = Path.Combine(this.DATAFOLDER, "a.txt");
            var second = Path.Combine(this.DATAFOLDER, "b.txt");

            File.WriteAllText(first, "a");
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            // Fileset timestamps have a resolution of one second
            await Task.Delay(1500);
            File.WriteAllText(second, "b");
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            var folder = Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var latest = await c.ListFolderAsync(new[] { folder }, 0, 0, false);
                Assert.That(latest.Entries.Items.Select(x => x.Path), Is.EquivalentTo(new[] { first, second }), "Without a time or a version the latest fileset should be listed");

                var roots = await c.ListFolderAsync(null, 0, 0, false);
                Assert.That(roots.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { folder }), "The root listing should also default to the latest fileset");
            }

            using (var c = new Controller("file://" + this.TARGETFOLDER, options.Expand(new { version = 1 }), null))
            {
                var older = await c.ListFolderAsync(new[] { folder }, 0, 0, false);
                Assert.That(older.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { first }), "An explicit version should still select that fileset");
            }
        }

        /// <summary>
        /// A folder is stored with a trailing directory separator. Listing its contents must
        /// work whether or not the caller added the separator, as a shell user typically does not.
        /// </summary>
        [Test]
        public async Task ListFolder_FolderWithoutTrailingSeparator_ListsItsEntriesAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            var folder = Path.Combine(this.DATAFOLDER, "f1");
            var sub = Path.Combine(folder, "sub");
            Directory.CreateDirectory(sub);
            var file = Path.Combine(folder, "a.txt");
            File.WriteAllText(file, "a");

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            var expected = new[] { file, Library.Common.IO.Util.AppendDirSeparator(sub) };

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var withoutSeparator = await c.ListFolderAsync(new[] { folder }, 0, 0, false);
                Assert.That(withoutSeparator.Entries.Items.Select(x => x.Path), Is.EquivalentTo(expected), "The folder given without a trailing separator should list its entries");
                Assert.That(withoutSeparator.Entries.Items.Where(x => x.IsDirectory).Select(x => x.Path), Is.EqualTo(new[] { Library.Common.IO.Util.AppendDirSeparator(sub) }));

                var withSeparator = await c.ListFolderAsync(new[] { Library.Common.IO.Util.AppendDirSeparator(folder) }, 0, 0, false);
                Assert.That(withSeparator.Entries.Items.Select(x => x.Path), Is.EquivalentTo(expected), "The folder given with a trailing separator should list the same entries");
            }
        }

        /// <summary>
        /// A backup made on another operating system keeps the paths and separators of that system.
        /// Its folders are listed when the database is rebuilt from the remote files, as for a direct
        /// restore, with or without the trailing separator of that system (ngclient#449)
        /// </summary>
        [Test]
        public async Task ListFolder_BackupFromAnotherOperatingSystem_ListsTheEntriesOfAFolderAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = "true"
            };
            var sub = Path.Combine(this.DATAFOLDER, "Documents");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "payload.txt"), "payload");
            File.WriteAllText(Path.Combine(this.DATAFOLDER, "peer.txt"), "peer");

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            // The other system: a Windows path below a drive from here, or a Unix path from Windows
            var otherSeparator = OperatingSystem.IsWindows() ? "/" : "\\";
            string ToOtherSystem(string path) => OperatingSystem.IsWindows()
                ? "/other" + path.Replace(":", "").Replace("\\", "/")
                : "C:" + path.Replace("/", "\\");

            var dlist = Directory.GetFiles(this.TARGETFOLDER, "*.dlist.zip").Single();
            using (var zip = System.IO.Compression.ZipFile.Open(dlist, System.IO.Compression.ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("filelist.json")!;
                System.Text.Json.Nodes.JsonArray list;
                using (var stream = entry.Open())
                    list = System.Text.Json.Nodes.JsonNode.Parse(stream)!.AsArray();
                foreach (var item in list)
                    item!["path"] = ToOtherSystem(item["path"]!.GetValue<string>());
                entry.Delete();
                using var output = zip.CreateEntry("filelist.json").Open();
                System.Text.Json.JsonSerializer.Serialize(output, list);
            }

            // A direct restore rebuilds the paths only, from the remote files, as the repairupdate endpoint does
            File.Delete(this.DBFILE);
            var repairOptions = new Dictionary<string, string?>(options)
            {
                ["repair-only-paths"] = "true"
            };
            using (var c = new Controller("file://" + this.TARGETFOLDER, repairOptions, null))
                TestUtils.AssertResults(await c.UpdateDatabaseWithVersionsAsync());

            var root = ToOtherSystem(Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER));
            var expected = new[] { root + "Documents" + otherSeparator, root + "peer.txt" };

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var roots = await c.ListFolderAsync(null, 0, 0, false);
                Assert.That(roots.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { root }));

                var listed = await c.ListFolderAsync(new[] { root }, 0, 0, false);
                Assert.That(listed.Entries.Items.Select(x => x.Path), Is.EquivalentTo(expected), "The root of the other system should list its entries");

                var withoutSeparator = await c.ListFolderAsync(new[] { root.Substring(0, root.Length - 1) }, 0, 0, false);
                Assert.That(withoutSeparator.Entries.Items.Select(x => x.Path), Is.EquivalentTo(expected), "The root without its trailing separator should list the same entries");

                var nested = await c.ListFolderAsync(new[] { root + "Documents" + otherSeparator }, 0, 0, false);
                Assert.That(nested.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { root + "Documents" + otherSeparator + "payload.txt" }));
            }
        }

        [Test]
        public async Task ListFileVersions_LifecycleTestAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };

            var stays = "file_stays.txt";
            var modify = "file_modify.txt";
            var delete = "file_delete.txt";
            var create = "file_create.txt";

            void createStructure(IEnumerable<string> files)
            {
                foreach (var f in files)
                {
                    var path = Path.Combine(this.DATAFOLDER, f.Replace("/", Path.DirectorySeparatorChar.ToString()));
                    // The path is inside DATAFOLDER, so it has a parent folder
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, f + "-contents");
                }
            }

            void modifyFile(string file, string text)
            {
                var path = Path.Combine(this.DATAFOLDER, file.Replace("/", Path.DirectorySeparatorChar.ToString()));
                File.WriteAllText(path, text);
            }

            var rounds = new List<string[]> {
                new[] { stays, modify, delete }, // Round 0 - initial
                new[] { stays, modify, create }, // Round 1 - modify, create, delete 'delete'
                new[] { stays, modify, create }  // Round 2 - no changes
            };

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                // Round 0 - initial
                createStructure(rounds[0]);
                TestUtils.AssertResults(await c.BackupAsync(rounds[0].Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString()))).ToArray()));

                // Round 1 - modify and create new file
                modifyFile(modify, "modified-content");
                createStructure(new[] { create });
                File.Delete(Path.Combine(this.DATAFOLDER, delete.Replace("/", Path.DirectorySeparatorChar.ToString()))); // Delete file
                TestUtils.AssertResults(await c.BackupAsync(rounds[1].Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString()))).ToArray()));

                // Round 2 - no changes
                TestUtils.AssertResults(await c.BackupAsync(rounds[2].Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString()))).ToArray()));
            }

            var pathsToCheck = new[]
            {
                Path.Combine(this.DATAFOLDER, stays),
                Path.Combine(this.DATAFOLDER, modify),
                Path.Combine(this.DATAFOLDER, delete),
                Path.Combine(this.DATAFOLDER, create)
            };

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var allVersions = await c.ListFileVersionsAsync(pathsToCheck, 0, 0);
                var grouped = allVersions.FileVersions.Items.GroupBy(x => x.Path);

                // The checks below run per returned path, so an empty answer must fail here
                Assert.That(grouped.Count(), Is.EqualTo(pathsToCheck.Length), "Every path asked for should have versions listed");

                foreach (var group in grouped)
                {
                    var path = group.Key;
                    var versions = group.OrderByDescending(x => x.Time).ToArray(); // Newest first

                    if (path.EndsWith(stays))
                        Assert.That(versions.Length, Is.EqualTo(3), $"File {path} should exist in all 3 versions");
                    else if (path.EndsWith(modify))
                        Assert.That(versions.Length, Is.EqualTo(3), $"File {path} should exist in all 3 versions");
                    else if (path.EndsWith(delete))
                        Assert.That(versions.Length, Is.EqualTo(1), $"File {path} should exist only in first version before deletion");
                    else if (path.EndsWith(create))
                        Assert.That(versions.Length, Is.EqualTo(2), $"File {path} should exist in 2 versions after creation");
                    else
                        Assert.Fail($"Unexpected file {path} in file versions list.");
                }
            }
        }

        /// <summary>
        /// Backs up a folder with report.txt in folder a and in folder b, and notes.txt, twice, with all three
        /// files changed in between, so each path is in two versions.
        /// </summary>
        /// <returns>The paths of the two report files</returns>
        private async Task<(string InA, string InB)> BackUpTwoVersionsOfTwoReportsAsync(Dictionary<string, string?> options)
        {
            var inA = Path.Combine(this.DATAFOLDER, "a", "report.txt");
            var inB = Path.Combine(this.DATAFOLDER, "b", "report.txt");
            var notes = Path.Combine(this.DATAFOLDER, "notes.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(inA)!);
            Directory.CreateDirectory(Path.GetDirectoryName(inB)!);

            for (var i = 0; i < 2; i++)
            {
                foreach (var file in new[] { inA, inB, notes })
                    File.WriteAllText(file, $"{file} {i}");
                using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                    TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                // Fileset timestamps have a resolution of one second
                if (i == 0)
                    await Task.Delay(1500);
            }

            return (inA, inB);
        }

        /// <summary>
        /// Each search row carries the time of the version it is in, the same time list-filesets reports
        /// for that version. The time used to be the Unix seconds of the fileset read as ticks, a date in year 1.
        /// </summary>
        [Test]
        public async Task SearchEntries_TimeIsTheTimeOfTheVersionAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions) { ["all-versions"] = "true" };
            var (inA, _) = await BackUpTwoVersionsOfTwoReportsAsync(options);

            using var c = new Controller("file://" + this.TARGETFOLDER, options, null);
            var filesetTimes = (await c.ListFilesetsAsync()).Filesets.ToDictionary(f => f.Version, f => f.Time);
            Assert.That(filesetTimes, Has.Count.EqualTo(2));
            Assert.That(filesetTimes[0], Is.GreaterThan(filesetTimes[1]), "Version 0 is the newest");

            var rows = (await c.SearchEntriesAsync(null, new FilterExpression("*report.txt", true), false, 0, 0, false, false)).FileVersions.Items.ToArray();
            Assert.That(rows, Has.Length.EqualTo(4));
            Assert.That(rows.Where(r => r.Path == inA).Select(r => r.Version), Is.EquivalentTo(new long[] { 0, 1 }), "The same path is in both versions");

            foreach (var row in rows)
            {
                Assert.That(row.Time.Kind, Is.EqualTo(DateTimeKind.Utc), row.Path);
                Assert.That(row.Time.ToUniversalTime(), Is.EqualTo(filesetTimes[row.Version].ToUniversalTime()), $"{row.Path} in version {row.Version}");
                Assert.That(row.Time.Ticks % TimeSpan.TicksPerSecond, Is.EqualTo(0), "Fileset times are whole seconds");
            }
        }

        /// <summary>
        /// A case-insensitive search folds non-ASCII letters too, not only ASCII:
        /// SQLite LOWER() left Ë and Æ unchanged, so *ZOË* did not find Zoë and
        /// *ærø* did not find Ærø. A case-sensitive search still tells them apart.
        /// </summary>
        [Test]
        public async Task SearchEntries_CaseInsensitiveFoldsNonAsciiAsync()
        {
            var zoe = Path.Combine(this.DATAFOLDER, "Zoë-notes.txt");
            var aero = Path.Combine(this.DATAFOLDER, "Ærø-invoice.pdf");
            var odos = Path.Combine(this.DATAFOLDER, "ΟΔΟΣ.txt");
            File.WriteAllText(zoe, "zoe");
            File.WriteAllText(aero, "aero");
            File.WriteAllText(odos, "odos");

            var options = new Dictionary<string, string?>(this.TestOptions);
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            using var search = new Controller("file://" + this.TARGETFOLDER, options, null);

            async Task<string[]> SearchAsync(string pattern, bool caseSensitive, bool searchMetadata)
                => (await search.SearchEntriesAsync(null, new FilterExpression(pattern, true), caseSensitive, 0, 0, false, searchMetadata))
                    .FileVersions.Items.Select(r => Path.GetFileName(r.Path)).ToArray();

            Assert.That(await SearchAsync("*ZOË*", false, false), Is.EquivalentTo(new[] { "Zoë-notes.txt" }), "Wildcard search folds Ë");
            Assert.That(await SearchAsync("*ÆRØ*", false, false), Is.EquivalentTo(new[] { "Ærø-invoice.pdf" }), "Wildcard search folds Æ and Ø");
            Assert.That(await SearchAsync("*ærø*", false, false), Is.EquivalentTo(new[] { "Ærø-invoice.pdf" }), "Lowercase pattern finds uppercase name");
            Assert.That(await SearchAsync("ZOË", false, false), Is.EquivalentTo(new[] { "Zoë-notes.txt" }), "Simple search folds Ë");
            Assert.That(await SearchAsync("*οδος*", false, false), Is.EquivalentTo(new[] { "ΟΔΟΣ.txt" }), "Wildcard search folds the Greek final sigma");
            Assert.That(await SearchAsync("*ZOË*", true, false), Is.Empty, "Case-sensitive search does not fold");
        }

        /// <summary>
        /// The metadata condition folds non-ASCII letters too. The path here is plain
        /// ASCII and cannot match the pattern, so a hit can only come from the
        /// metadata value; with metadata search off, or case-sensitive, there is none.
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task SearchEntries_CaseInsensitiveMetadataFoldsNonAsciiAsync()
        {
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO Operation (ID, Description, Timestamp)
                    VALUES (1, 'TestOperation', 0);")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO RemoteVolume (ID, OperationID, Name, Type, State, Size, VerificationCount, DeleteGraceTime, ArchiveTime, LockExpirationTime)
                    VALUES (1, 1, 'volume.zip', 'Files', 'Verified', 1024, 0, 0, 0, 0);")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                    VALUES (1, 1, 1, 1, 0);")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Blockset (ID, Length, FullHash)
                    VALUES (1, 1024, 'fullhash');")
                    .ExecuteNonQueryAsync();

                // Only the metadata value carries the non-ASCII name.
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Metadataset (ID, BlocksetID, Content)
                    VALUES (1, 1, '{""o365:Name"": ""Zoë Document""}');")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO PathPrefix (ID, Prefix)
                    VALUES (1, '/test/');")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (1, 1, 'file1.txt', 1, 1);")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (2, 1, 'plain.txt', 1, 0);")
                    .ExecuteNonQueryAsync();

                for (int fileId = 1; fileId <= 2; fileId++)
                {
                    await cmd.SetCommandAndParameters(@"
                        INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                        VALUES (@filesetId, @fileId, @lastModified);")
                        .SetParameterValue("@filesetId", 1)
                        .SetParameterValue("@fileId", fileId)
                        .SetParameterValue("@lastModified", 0)
                        .ExecuteNonQueryAsync();
                }
            }

            async Task<string[]> SearchAsync(string pattern, bool caseSensitive, bool searchMetadata)
                => (await db.SearchEntriesAsync(null, new FilterExpression(pattern, true), caseSensitive, [1], searchMetadata, 0, 100, CancellationToken.None)
                    .ConfigureAwait(false))
                    .Items.Select(r => r.Path).ToArray();

            Assert.That(await SearchAsync("ZOË", false, true), Is.EquivalentTo(new[] { "/test/file1.txt" }), "Simple metadata search folds Ë");
            Assert.That(await SearchAsync("*ZOË*", false, true), Is.EquivalentTo(new[] { "/test/file1.txt" }), "Wildcard metadata search folds Ë");
            Assert.That(await SearchAsync("ZOË", false, false), Is.Empty, "No hit when metadata search is off");
            Assert.That(await SearchAsync("ZOË", true, true), Is.Empty, "Case-sensitive metadata search does not fold");
        }

        /// <summary>
        /// The first page of a search reports the total number of matches and pages, also when the page is full.
        /// Later pages report -1 for both, as the total is only counted for the first page.
        /// </summary>
        [Test]
        [TestCase(1, 4, 4)]
        [TestCase(3, 4, 2)]
        [TestCase(4, 4, 1)]
        [TestCase(5, 4, 1)]
        public async Task SearchEntries_FirstPageReportsTheTotalAsync(int pageSize, long expectedTotal, int expectedPages)
        {
            var options = new Dictionary<string, string?>(this.TestOptions) { ["all-versions"] = "true" };
            await BackUpTwoVersionsOfTwoReportsAsync(options);
            var filter = new FilterExpression("*report.txt", true);

            using var c = new Controller("file://" + this.TARGETFOLDER, options, null);
            var all = (await c.SearchEntriesAsync(null, filter, false, 0, 0, false, false)).FileVersions;
            Assert.That(all.TotalCount, Is.EqualTo(4), "A search without a limit returns everything");
            Assert.That(all.TotalPages, Is.EqualTo(1), "Everything is on one page");
            Assert.That(all.Items.Count(), Is.EqualTo(4));

            var seen = new List<(string, long)>();
            for (var page = 0; page < expectedPages; page++)
            {
                var result = (await c.SearchEntriesAsync(null, filter, false, page * pageSize, pageSize, false, false)).FileVersions;
                Assert.That(result.Page, Is.EqualTo(page));
                Assert.That(result.PageSize, Is.EqualTo(pageSize));
                if (page == 0)
                {
                    Assert.That(result.TotalCount, Is.EqualTo(expectedTotal), "Total on the first page");
                    Assert.That(result.TotalPages, Is.EqualTo(expectedPages), "Pages on the first page");
                }
                else
                {
                    Assert.That(result.TotalCount, Is.EqualTo(-1), "Later pages do not count the total");
                    Assert.That(result.TotalPages, Is.EqualTo(-1));
                }
                seen.AddRange(result.Items.Select(r => (r.Path, r.Version)));
            }

            Assert.That(seen, Is.EquivalentTo(all.Items.Select(r => (r.Path, r.Version))), "The pages together hold every match once");
        }

        /// <summary>
        /// The total of the first page is counted with the same filter, folder scope and version limit as the rows.
        /// </summary>
        [Test]
        public async Task SearchEntries_FirstPageTotalUsesTheFilterFolderAndVersionsAsync()
        {
            var allVersions = new Dictionary<string, string?>(this.TestOptions) { ["all-versions"] = "true" };
            var (inA, _) = await BackUpTwoVersionsOfTwoReportsAsync(allVersions);
            var reports = new FilterExpression("*report.txt", true);

            using (var c = new Controller("file://" + this.TARGETFOLDER, allVersions, null))
            {
                var everything = (await c.SearchEntriesAsync(null, new FilterExpression("*.txt", true), false, 0, 1, false, false)).FileVersions;
                Assert.That(everything.TotalCount, Is.EqualTo(6), "Three files in two versions");

                var inFolder = (await c.SearchEntriesAsync(new[] { Path.GetDirectoryName(inA)! }, reports, false, 0, 1, false, false)).FileVersions;
                Assert.That(inFolder.TotalCount, Is.EqualTo(2), "One file in folder a, in two versions");
                Assert.That(inFolder.TotalPages, Is.EqualTo(2));

                var none = (await c.SearchEntriesAsync(null, new FilterExpression("*missing.txt", true), false, 0, 1, false, false)).FileVersions;
                Assert.That(none.TotalCount, Is.EqualTo(0));
                Assert.That(none.TotalPages, Is.EqualTo(0));
                Assert.That(none.Items, Is.Empty);
            }

            var latestOnly = new Dictionary<string, string?>(this.TestOptions) { ["version"] = "0" };
            using (var c = new Controller("file://" + this.TARGETFOLDER, latestOnly, null))
            {
                var latest = (await c.SearchEntriesAsync(null, reports, false, 0, 1, false, false)).FileVersions;
                Assert.That(latest.TotalCount, Is.EqualTo(2), "Two reports in the latest version");
                Assert.That(latest.TotalPages, Is.EqualTo(2));
                Assert.That(latest.Items.Single().Version, Is.EqualTo(0));
            }
        }

        /// <summary>
        /// Backs up a folder with four files twice, with every file changed in between,
        /// so the folder lists four entries and each file is in two versions.
        /// </summary>
        /// <returns>The folder and the four files, in path order</returns>
        private async Task<(string Folder, string[] Files)> BackUpFourFilesTwiceAsync(Dictionary<string, string?> options)
        {
            var folder = Path.Combine(this.DATAFOLDER, "paged");
            Directory.CreateDirectory(folder);
            var files = new[] { "a.txt", "b.txt", "c.txt", "d.txt" }.Select(x => Path.Combine(folder, x)).ToArray();

            for (var i = 0; i < 2; i++)
            {
                foreach (var file in files)
                    File.WriteAllText(file, $"{file} {i}");
                using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                    TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                // Fileset timestamps have a resolution of one second
                if (i == 0)
                    await Task.Delay(1500);
            }

            return (Library.Common.IO.Util.AppendDirSeparator(folder), files);
        }

        /// <summary>
        /// Checks the paging numbers of each page and that the pages together hold every entry once.
        /// The first page reports the total entries and pages, also when the page is full;
        /// later pages report -1 for both, as the total is only counted for the first page.
        /// </summary>
        private static async Task AssertPagesAsync<T>(Func<int, Task<Library.Interface.IPaginatedResults<T>>> getPage, int pageSize, long expectedTotal, int expectedPages, IEnumerable<T> all)
        {
            var seen = new List<T>();
            for (var page = 0; page < expectedPages; page++)
            {
                var result = await getPage(page);
                Assert.That(result.Page, Is.EqualTo(page));
                Assert.That(result.PageSize, Is.EqualTo(pageSize));
                if (page == 0)
                {
                    Assert.That(result.TotalCount, Is.EqualTo(expectedTotal), "Total on the first page");
                    Assert.That(result.TotalPages, Is.EqualTo(expectedPages), "Pages on the first page");
                }
                else
                {
                    Assert.That(result.TotalCount, Is.EqualTo(-1), "Later pages do not count the total");
                    Assert.That(result.TotalPages, Is.EqualTo(-1), "Later pages do not know the pages");
                }
                seen.AddRange(result.Items);
            }

            Assert.That(seen, Is.EquivalentTo(all), "The pages together hold every entry once");
        }

        [Test]
        [TestCase(1, 4)]
        [TestCase(3, 2)]
        [TestCase(4, 1)]
        [TestCase(5, 1)]
        public async Task ListFolder_FirstPageReportsTheTotalAsync(int pageSize, int expectedPages)
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            var (folder, files) = await BackUpFourFilesTwiceAsync(options);

            using var c = new Controller("file://" + this.TARGETFOLDER, options, null);
            var all = (await c.ListFolderAsync(new[] { folder }, 0, 0, false)).Entries;
            Assert.That(all.Items.Select(x => x.Path), Is.EqualTo(files), "A listing without a limit returns everything");
            Assert.That(all.TotalCount, Is.EqualTo(4));
            Assert.That(all.TotalPages, Is.EqualTo(1), "Everything is on one page");

            await AssertPagesAsync(
                async page => (await c.ListFolderAsync(new[] { folder }, page * pageSize, pageSize, false)).Entries,
                pageSize, 4, expectedPages, all.Items);
        }

        [Test]
        [TestCase(1, 4)]
        [TestCase(3, 2)]
        [TestCase(4, 1)]
        [TestCase(5, 1)]
        public async Task ListFileVersions_FirstPageReportsTheTotalAsync(int pageSize, int expectedPages)
        {
            var options = new Dictionary<string, string?>(this.TestOptions) { ["all-versions"] = "true" };
            var (_, files) = await BackUpFourFilesTwiceAsync(options);
            var paths = files.Take(2).ToArray();

            using var c = new Controller("file://" + this.TARGETFOLDER, options, null);
            var all = (await c.ListFileVersionsAsync(paths, 0, 0)).FileVersions;
            Assert.That(all.Items.Count(), Is.EqualTo(4), "Two files in two versions");
            Assert.That(all.TotalCount, Is.EqualTo(4));
            Assert.That(all.TotalPages, Is.EqualTo(1), "Everything is on one page");

            await AssertPagesAsync(
                async page => (await c.ListFileVersionsAsync(paths, page * pageSize, pageSize)).FileVersions,
                pageSize, 4, expectedPages, all.Items);
        }

        /// <summary>
        /// The total of the first page of file versions is counted for the selected versions only.
        /// </summary>
        [Test]
        public async Task ListFileVersions_FirstPageTotalUsesTheVersionsAsync()
        {
            var allVersions = new Dictionary<string, string?>(this.TestOptions) { ["all-versions"] = "true" };
            var (_, files) = await BackUpFourFilesTwiceAsync(allVersions);
            var paths = files.Take(2).ToArray();

            var latestOnly = new Dictionary<string, string?>(this.TestOptions) { ["version"] = "0" };
            using var c = new Controller("file://" + this.TARGETFOLDER, latestOnly, null);
            var latest = (await c.ListFileVersionsAsync(paths, 0, 1)).FileVersions;
            Assert.That(latest.TotalCount, Is.EqualTo(2), "Two files in the latest version");
            Assert.That(latest.TotalPages, Is.EqualTo(2));
            Assert.That(latest.Items.Single().Version, Is.EqualTo(0));
        }

        /// <summary>
        /// A search limited to folders covers those folders and everything below them,
        /// and nothing beside them: "f10" is not below "f1".
        /// </summary>
        [Test]
        public async Task SearchEntries_FolderScopeIncludesSubfoldersAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            var f1 = Path.Combine(this.DATAFOLDER, "f1");
            var sub = Path.Combine(f1, "sub");
            var f10 = Path.Combine(this.DATAFOLDER, "f10");
            Directory.CreateDirectory(sub);
            Directory.CreateDirectory(f10);
            var top = Path.Combine(this.DATAFOLDER, "c.txt");
            var inF1 = Path.Combine(f1, "a.txt");
            var inSub = Path.Combine(sub, "b.txt");
            var inF10 = Path.Combine(f10, "d.txt");
            foreach (var file in new[] { top, inF1, inSub, inF10 })
                File.WriteAllText(file, file);

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            var filter = new FilterExpression("*.txt", true);
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var inFolder = await c.SearchEntriesAsync(new[] { f1 }, filter, false, 0, 0, false, false);
                Assert.That(inFolder.FileVersions.Items.Select(x => x.Path), Is.EquivalentTo(new[] { inF1, inSub }), "A folder scope should cover the folder and its sub-folders, and not its neighbours");

                var inSubFolder = await c.SearchEntriesAsync(new[] { sub }, filter, false, 0, 0, false, false);
                Assert.That(inSubFolder.FileVersions.Items.Select(x => x.Path), Is.EqualTo(new[] { inSub }));

                var everywhere = await c.SearchEntriesAsync(null, filter, false, 0, 0, false, false);
                Assert.That(everywhere.FileVersions.Items.Select(x => x.Path), Is.EquivalentTo(new[] { top, inF1, inSub, inF10 }));
            }
        }

        /// <summary>
        /// A search with extended data returns the metadata of the folders above the matches,
        /// so a client can show the matches as a tree with the folder display names
        /// </summary>
        [Test]
        [Category("ListFolder")]
        public async Task SearchEntries_ReturnsParentMetadataAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["store-metadata-content-in-database"] = "true"
            };
            var f1 = Path.Combine(this.DATAFOLDER, "f1");
            var sub = Path.Combine(f1, "sub");
            var f2 = Path.Combine(this.DATAFOLDER, "f2");
            Directory.CreateDirectory(sub);
            Directory.CreateDirectory(f2);
            File.WriteAllText(Path.Combine(sub, "match.txt"), "a");
            File.WriteAllText(Path.Combine(f2, "other.dat"), "b");

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            var filter = new FilterExpression("*.txt", true);
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var extended = await c.SearchEntriesAsync(null, filter, false, 0, 0, true, false);
                Assert.That(extended.FileVersions.Items.Select(x => x.Path), Is.EqualTo(new[] { Path.Combine(sub, "match.txt") }));
                Assert.That(extended.ParentMetadata!.Keys, Is.EquivalentTo(new[] { Duplicati.Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER), Duplicati.Library.Common.IO.Util.AppendDirSeparator(f1), Duplicati.Library.Common.IO.Util.AppendDirSeparator(sub) }), "Only the folders above a match should be returned");
                Assert.That(extended.ParentMetadata.Values, Has.All.Not.Empty);

                var plain = await c.SearchEntriesAsync(null, filter, false, 0, 0, false, false);
                Assert.That(plain.ParentMetadata, Is.Null, "The parent metadata should only be returned with extended data");
            }
        }

        [Test]
        public async Task SearchFilesTestAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };

            var initial = new[] {
                "file1.txt",
                "folder1/",
                "folder1/file2.txt",
                "folder1/file3.txt",
                "folder2/",
                "folder2/notes.txt"
            };

            IEnumerable<string> rootItems(IEnumerable<string> items)
                => items.Where(x => !x.Contains('/') || x.IndexOf('/') == x.Length - 1);

            void createStructure(IEnumerable<string> paths)
            {
                foreach (var p in paths)
                {
                    var path = Path.Combine(this.DATAFOLDER, p.Replace("/", Path.DirectorySeparatorChar.ToString()));
                    if (p.EndsWith("/"))
                        Directory.CreateDirectory(path);
                    else
                        File.WriteAllText(path, p);
                }
            }

            // Combining two non-null filters never gives null
            IFilter ParseFilters(string args)
                => args.Split(";").Select(x => (IFilter)new FilterExpression(x.Substring(1), x.StartsWith("+"))).Aggregate((x, y) => FilterExpression.Combine(x, y)!);

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                createStructure(initial);
                TestUtils.AssertResults(await c.BackupAsync(rootItems(initial).Select(x => Path.Combine(this.DATAFOLDER, x.Replace("/", Path.DirectorySeparatorChar.ToString()))).ToArray()));

                // Simple Search for 'file'
                var search = await c.SearchEntriesAsync(null, ParseFilters("+file"), false, 0, 0, false, false);
                Assert.That(search.FileVersions.Items.Count(), Is.EqualTo(3)); // file1.txt, file2.txt, file3.txt

                // Simple Search for 'notes'
                var searchNotes = await c.SearchEntriesAsync(null, ParseFilters("+notes"), false, 0, 0, false, false);
                Assert.That(searchNotes.FileVersions.Items.Count(), Is.EqualTo(1));
                Assert.That(searchNotes.FileVersions.Items.First().Path.EndsWith("notes.txt"));

                // Simple Search for NOT 'notes'
                // The folder of the file source file1.txt is recorded too (#6863)
                var searchNotNotes = await c.SearchEntriesAsync(null, ParseFilters("-notes"), false, 0, 0, false, false);
                Assert.That(searchNotNotes.FileVersions.Items.Count(), Is.EqualTo(6));
                Assert.That(searchNotNotes.FileVersions.Items.All(x => !x.Path.Contains("notes")), Is.True);

                // Simple Search for 'folder1' folder contents
                var searchFolder = await c.SearchEntriesAsync(null, ParseFilters("+folder1"), false, 0, 0, false, false);
                Assert.That(searchFolder.FileVersions.Items.All(x => x.Path.Contains("folder1")), Is.True);

                // Simple Search with exact file name
                var searchExact = await c.SearchEntriesAsync(null, ParseFilters("+file1.txt"), false, 0, 0, false, false);
                Assert.That(searchExact.FileVersions.Items.Count(), Is.EqualTo(1));
                Assert.That(searchExact.FileVersions.Items.First().Path.EndsWith("file1.txt"));

                // Mixed include and exclude
                var searchMixed = await c.SearchEntriesAsync(null, ParseFilters("+file;-file2"), false, 0, 0, false, false);
                // Include has precedence over exclude, but we include non-matches as well
                // (with the folder of file1.txt, #6863)
                Assert.That(searchMixed.FileVersions.Items.Count(), Is.EqualTo(7));
                Assert.That(searchMixed.FileVersions.Items.Any(x => x.Path.Contains("file2")), Is.True);

                // Mixed include and exclude
                var searchMixed2 = await c.SearchEntriesAsync(null, ParseFilters("+file2;-file"), false, 0, 0, false, false);
                // Include has precedence over exclude, but we include non-matches as well
                // (with the folder of file1.txt, #6863)
                Assert.That(searchMixed2.FileVersions.Items.Count(), Is.EqualTo(5));
                Assert.That(searchMixed2.FileVersions.Items.Any(x => x.Path.Contains("file2")), Is.True);

                // Mixed include and exclude, wildcards
                var searchMixed3 = await c.SearchEntriesAsync(null, ParseFilters("+file2;-*"), false, 0, 0, false, false);
                // Include has precedence over exclude, but we include non-matches as well
                Assert.That(searchMixed3.FileVersions.Items.Count(), Is.EqualTo(1));
                Assert.That(searchMixed3.FileVersions.Items.All(x => x.Path.Contains("file2")), Is.True);

                // NEW: Search inside specific folder prefix: folder1
                var searchInFolder1 = await c.SearchEntriesAsync(
                    new[] { Path.Combine(this.DATAFOLDER, "folder1") },
                    ParseFilters("+file"), false,
                    0, 0, false, false);
                Assert.That(searchInFolder1.FileVersions.Items.Count(), Is.EqualTo(2)); // file2.txt, file3.txt inside folder1
                Assert.That(searchInFolder1.FileVersions.Items.All(x => x.Path.Contains("folder1")), Is.True);

                // NEW: Search inside multiple folder prefixes: folder1 and folder2
                var searchInFolders = await c.SearchEntriesAsync(
                    new[]
                    {
                Path.Combine(this.DATAFOLDER, "folder1"),
                Path.Combine(this.DATAFOLDER, "folder2")
                    },
                    ParseFilters("+file;+notes"), false,
                    0, 0, false, false);
                Assert.That(searchInFolders.FileVersions.Items.Count(), Is.EqualTo(3)); // file2.txt, file3.txt, notes.txt
                Assert.That(searchInFolders.FileVersions.Items.Any(x => x.Path.Contains("folder1")), Is.True);
                Assert.That(searchInFolders.FileVersions.Items.Any(x => x.Path.Contains("folder2")), Is.True);
            }
        }

        [Test]
        public async Task GetMinimalUniquePrefixEntries_ShouldReturnCorrectLinuxPrefixesAsync()
        {
            using var tempFile = new TempFile();
            using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, [
                "/folder1/",
                "/folder1/sub1/",
                "/folder2/",
                "/folder2/sub2/",
                "/folder3/"
            ]);

            var result = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .Select(e => e.Path)
                .ToListAsync()
                .ConfigureAwait(false);

            Assert.That(result, Does.Contain("/folder1/"));
            Assert.That(result, Does.Contain("/folder2/"));
            Assert.That(result, Does.Contain("/folder3/"));
            Assert.That(result.Any(x => x.Contains("sub1")), Is.False);
            Assert.That(result.Any(x => x.Contains("sub2")), Is.False);
            Assert.That(result.Count, Is.EqualTo(3));
        }

        [Test]
        public async Task GetMinimalUniquePrefixEntries_ShouldReturnCorrectWindowsDrivePrefixes_Async()
        {
            using var tempFile = new TempFile();
            using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, [
                "C:\\folder1\\",
                "C:\\folder1\\sub1\\",
                "C:\\folder2\\",
                "D:\\otherfolder\\"
            ]);

            var result = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .Select(e => e.Path)
                .ToListAsync()
                .ConfigureAwait(false);

            Assert.That(result, Does.Contain("C:\\folder1\\"));
            Assert.That(result, Does.Contain("C:\\folder2\\"));
            Assert.That(result, Does.Contain("D:\\otherfolder\\"));
            Assert.That(result.Any(x => x.Contains("sub1")), Is.False);
            Assert.That(result.Count, Is.EqualTo(3));
        }

        [Test]
        public async Task GetMinimalUniquePrefixEntries_ShouldReturnCorrectWindowsUncPrefixes_Async()
        {
            using var tempFile = new TempFile();
            using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, [
                "\\\\server\\share\\folder\\",
                "\\\\server\\share\\folder\\subfolder\\",
                "\\\\server\\share\\otherfolder\\"
            ]);

            var result = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .Select(e => e.Path)
                .ToListAsync()
                .ConfigureAwait(false);

            Assert.That(result, Does.Contain("\\\\server\\share\\folder\\"));
            Assert.That(result, Does.Contain("\\\\server\\share\\otherfolder\\"));
            Assert.That(result.Any(x => x.Contains("subfolder")), Is.False);
            Assert.That(result.Count, Is.EqualTo(2));
        }

        [Test]
        public async Task GetMinimalUniquePrefixEntries_ShouldHandleMixedWindowsDriveAndUncPathsAsync()
        {
            using var tempFile = new TempFile();
            using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, [
                "C:\\data\\",
                "C:\\data\\sub1\\",
                "C:\\music\\",
                "D:\\videos\\",
                "\\\\server\\share\\docs\\",
                "\\\\server\\share\\docs\\subdoc\\",
                "\\\\server\\share\\pictures\\"
            ]);

            var result = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .Select(e => e.Path)
                .ToListAsync()
                .ConfigureAwait(false);

            Assert.That(result, Does.Contain("C:\\data\\"));
            Assert.That(result, Does.Contain("C:\\music\\"));
            Assert.That(result, Does.Contain("D:\\videos\\"));
            Assert.That(result, Does.Contain("\\\\server\\share\\docs\\"));
            Assert.That(result, Does.Contain("\\\\server\\share\\pictures\\"));
            Assert.That(result.Any(x => x.Contains("sub1")), Is.False);
            Assert.That(result.Any(x => x.Contains("subdoc")), Is.False);
            Assert.That(result.Count, Is.EqualTo(5));
        }

        [Test]
        public async Task GetMinimalUniquePrefixEntries_ShouldReturnExpectedMinimalRootsAsync()
        {
            // Arrange: Prepare prefixes (minimal unique) and contents
            var testPrefixes = new[]
            {
                @"C:\Downloads\testsource\AA\",
                @"C:\Downloads\testsource\AA\readme.txt",
                @"C:\Downloads\testsource\AAA\",
                @"C:\Downloads\testsource\AAA\readme.txt",
                @"C:\Downloads\testsource\AAAA\",
                @"C:\Downloads\testsource\AAAA\readme.txt",
                @"C:\Downloads\Kits\",
                @"C:\Downloads\Kits\abc.txt",
                @"Y:\source\",
                @"Y:\source\123.bin"
            };

            // Act
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, testPrefixes);

            var resultItems = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .ToListAsync()
                .ConfigureAwait(false);

            var result = resultItems.Select(e => e.Path).ToList();

            Assert.That(result, Does.Contain(@"C:\Downloads\testsource\AA\"));
            Assert.That(result, Does.Contain(@"C:\Downloads\testsource\AAA\"));
            Assert.That(result, Does.Contain(@"C:\Downloads\testsource\AAAA\"));
            Assert.That(result, Does.Contain(@"C:\Downloads\Kits\"));
            Assert.That(result, Does.Contain(@"Y:\source\"));
            Assert.That(result.Count, Is.EqualTo(5), "Expected 5 unique prefixes");
        }

        /// <summary>
        /// A root that is a file has nothing below it. An entry whose path merely continues
        /// the file's name (notes.txt.old after notes.txt, report-2026/ after report) is a
        /// root of its own, not a child.
        /// </summary>
        [Test]
        public async Task GetMinimalUniquePrefixEntries_FileRootsDoNotAbsorbLongerNamesAsync()
        {
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);
            SeedTestData(db, [
                "/data/f1/",
                "/data/f1/a.txt",
                "/data/notes.txt",
                "/data/notes.txt.old",
                "/data/report",
                "/data/report-2026/",
                "/data/report-2026/x.txt"
            ]);

            var result = await db
                .GetMinimalUniquePrefixEntriesAsync(1, CancellationToken.None)
                .Select(e => e.Path)
                .ToListAsync()
                .ConfigureAwait(false);

            Assert.That(result, Is.EquivalentTo(new[] {
                "/data/f1/",
                "/data/notes.txt",
                "/data/notes.txt.old",
                "/data/report",
                "/data/report-2026/"
            }));
        }

        /// <summary>
        /// The restore tree asks for the roots with no folder given. A file source whose name
        /// is extended by another source must still be one of the roots.
        /// </summary>
        [Test]
        public async Task ListFolder_RootsIncludeASourceThatExtendsAnotherSourcesNameAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            var notes = Path.Combine(this.DATAFOLDER, "notes.txt");
            var notesOld = Path.Combine(this.DATAFOLDER, "notes.txt.old");
            var folder = Path.Combine(this.DATAFOLDER, "f1");
            Directory.CreateDirectory(folder);
            File.WriteAllText(notes, "n");
            File.WriteAllText(notesOld, "o");
            File.WriteAllText(Path.Combine(folder, "a.txt"), "a");

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { notes, notesOld, folder }));

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                // The folder of the file sources is recorded too (#6863), so it is the root, and
                // the sources are listed in it. The roots of the older form, with the files as
                // roots, are covered by GetMinimalUniquePrefixEntries_FileRootsDoNotAbsorbLongerNamesAsync
                var roots = await c.ListFolderAsync(null, 0, 0, false);
                var root = Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);
                Assert.That(roots.Entries.Items.Select(x => x.Path), Is.EqualTo(new[] { root }));

                var listed = await c.ListFolderAsync(new[] { root }, 0, 0, false);
                var byPath = listed.Entries.Items.ToDictionary(x => x.Path);

                Assert.That(byPath.Keys, Is.EquivalentTo(new[] { notes, notesOld, Library.Common.IO.Util.AppendDirSeparator(folder) }));
                Assert.That(byPath.Values.Where(x => x.IsDirectory).Select(x => x.Path), Is.EqualTo(new[] { Library.Common.IO.Util.AppendDirSeparator(folder) }));
            }
        }

        private void SeedTestData(LocalListDatabase db, IEnumerable<string> fullPaths)
        {
            const long filesetId = 1;
            long fileId = 1;

            using var cmd = db.Connection.CreateCommand();

            // Insert fileset entry
            cmd.SetCommandAndParameters(@"
                INSERT OR IGNORE INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                VALUES (@filesetId, 1, 1, 1, 0);")
                .SetParameterValue("@filesetId", filesetId)
                .ExecuteNonQuery();

            foreach (var rawPath in fullPaths)
            {
                // Normalize path separators but preserve OS style
                var path = rawPath.Replace('\\', Path.DirectorySeparatorChar)
                                .Replace('/', Path.DirectorySeparatorChar);

                string prefix;
                string relative;

                if (rawPath.EndsWith("/") || rawPath.EndsWith("\\"))
                {
                    // Directory: entire path is prefix, no file
                    prefix = rawPath;
                    relative = string.Empty;
                }
                else
                {
                    int lastSep = Math.Max(rawPath.LastIndexOf('/'), rawPath.LastIndexOf('\\'));
                    if (lastSep < 0)
                    {
                        // No separator: file in root
                        prefix = string.Empty;
                        relative = rawPath;
                    }
                    else
                    {
                        prefix = rawPath.Substring(0, lastSep + 1); // include slash
                        relative = rawPath.Substring(lastSep + 1);
                    }
                }

                // Insert prefix if not present
                cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO PathPrefix (Prefix)
                    VALUES (@prefix);")
                    .SetParameterValue("@prefix", prefix)
                    .ExecuteNonQuery();

                long prefixId = cmd.SetCommandAndParameters("SELECT ID FROM PathPrefix WHERE Prefix = @prefix")
                    .SetParameterValue("@prefix", prefix)
                    .ExecuteScalarInt64();

                // Insert FileLookup
                cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (@fileId, @prefixId, @path, 1, 1);")
                    .SetParameterValue("@fileId", fileId)
                    .SetParameterValue("@prefixId", prefixId)
                    .SetParameterValue("@path", relative)
                    .ExecuteNonQuery();

                // Insert FilesetEntry
                cmd.SetCommandAndParameters(@"
                    INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                    VALUES (@filesetId, @fileId, 0);")
                    .SetParameterValue("@filesetId", filesetId)
                    .SetParameterValue("@fileId", fileId)
                    .ExecuteNonQuery();

                fileId++;
            }
        }

        /// <summary>
        /// Tests that ListFolder works correctly with a large number of prefix IDs
        /// that triggers the temporary table code path (when count > CHUNK_SIZE = 128).
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task ListFolder_WithLargePrefixIds_UsesTemporaryTableAsync()
        {
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Insert fileset entry
            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                    VALUES (@filesetId, 1, 1, 1, 0);")
                    .SetParameterValue("@filesetId", 1L)
                    .ExecuteNonQueryAsync();
            }

            // Create 150 prefix IDs (exceeds CHUNK_SIZE of 128) to trigger temporary table path
            var prefixIds = new List<long>();
            for (int i = 0; i < 150; i++)
            {
                var prefix = $"/test/prefix/{i}/";
                using var cmd = db.Connection.CreateCommand();

                // Insert prefix
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO PathPrefix (Prefix)
                    VALUES (@prefix);")
                    .SetParameterValue("@prefix", prefix)
                    .ExecuteNonQueryAsync();

                // Get prefix ID
                var prefixId = cmd.SetCommandAndParameters("SELECT ID FROM PathPrefix WHERE Prefix = @prefix")
                    .SetParameterValue("@prefix", prefix)
                    .ExecuteScalarInt64();

                prefixIds.Add(prefixId);

                // Insert FileLookup
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (@fileId, @prefixId, @path, 1, 1);")
                    .SetParameterValue("@fileId", i + 1)
                    .SetParameterValue("@prefixId", prefixId)
                    .SetParameterValue("@path", $"file{i}.txt")
                    .ExecuteNonQueryAsync();

                // Insert FilesetEntry
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                    VALUES (@filesetId, @fileId, 0);")
                    .SetParameterValue("@filesetId", 1L)
                    .SetParameterValue("@fileId", i + 1)
                    .ExecuteNonQueryAsync();
            }

            // Act: Call ListFolder with 150 prefix IDs
            // This should trigger the temporary table code path
            var result = await db.ListFolderAsync(prefixIds, 1, 0, 1000, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: Should return all 150 files
            Assert.That(result.Items.Count(), Is.EqualTo(150));
        }

        /// <summary>
        /// Tests that <see cref="LocalListDatabase.ListFileVersionsAsync"/> works correctly
        /// with a large number of fileset IDs that triggers the temporary table code path
        /// (when count > CHUNK_SIZE = 128).
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task ListFileVersions_WithLargeFilesetIds_UsesTemporaryTableAsync()
        {
            // Arrange
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Insert operation entry
            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO Operation (ID, Description, Timestamp)
                    VALUES (1, 'TestOperation', 0);")
                    .ExecuteNonQueryAsync();
            }

            // Create 150 filesets (exceeds CHUNK_SIZE of 128) to trigger temporary table path
            var filesetIds = new List<long>();
            for (int i = 0; i < 150; i++)
            {
                using var cmd = db.Connection.CreateCommand();

                // Insert RemoteVolume for the fileset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO RemoteVolume (ID, OperationID, Name, Type, State, Size, VerificationCount, DeleteGraceTime, ArchiveTime, LockExpirationTime)
                    VALUES (@id, @operationId, @name, @type, @state, @size, @verificationCount, @deleteGraceTime, @archiveTime, @lockExpirationTime);")
                    .SetParameterValue("@id", i + 1)
                    .SetParameterValue("@operationId", 1L)
                    .SetParameterValue("@name", $"volume{i}.zip")
                    .SetParameterValue("@type", "Files")
                    .SetParameterValue("@state", "Verified")
                    .SetParameterValue("@size", 1024L)
                    .SetParameterValue("@verificationCount", 0)
                    .SetParameterValue("@deleteGraceTime", 0)
                    .SetParameterValue("@archiveTime", 0)
                    .SetParameterValue("@lockExpirationTime", 0)
                    .ExecuteNonQueryAsync();

                // Insert Fileset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                    VALUES (@id, @operationId, @volumeId, @isFullBackup, @timestamp);")
                    .SetParameterValue("@id", i + 1)
                    .SetParameterValue("@operationId", 1L)
                    .SetParameterValue("@volumeId", i + 1)
                    .SetParameterValue("@isFullBackup", 1)
                    .SetParameterValue("@timestamp", i)
                    .ExecuteNonQueryAsync();

                filesetIds.Add(i + 1);
            }

            // Insert a single file that exists in all filesets
            using (var cmd = db.Connection.CreateCommand())
            {
                // Insert Blockset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Blockset (ID, Length, FullHash)
                    VALUES (1, 1024, 'fullhash');")
                    .ExecuteNonQueryAsync();

                // Insert Metadataset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Metadataset (ID, BlocksetID)
                    VALUES (1, 1);")
                    .ExecuteNonQueryAsync();

                // Insert PathPrefix
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO PathPrefix (ID, Prefix)
                    VALUES (1, '/test/');")
                    .ExecuteNonQueryAsync();

                // Insert FileLookup
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (1, 1, 'file.txt', 1, 1);")
                    .ExecuteNonQueryAsync();

                // Insert FilesetEntry for each fileset
                for (int i = 0; i < 150; i++)
                {
                    await cmd.SetCommandAndParameters(@"
                        INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                        VALUES (@filesetId, @fileId, @lastModified);")
                        .SetParameterValue("@filesetId", i + 1)
                        .SetParameterValue("@fileId", 1)
                        .SetParameterValue("@lastModified", 0)
                        .ExecuteNonQueryAsync();
                }
            }

            // Act: Call ListFileVersions with 150 fileset IDs
            // This should trigger the temporary table code path.
            // The path is the full path, as the handler passes it: prefix and name joined.
            var result = await db.ListFileVersionsAsync(
                new[] { "/test/file.txt" },
                filesetIds.ToArray(),
                0,
                1000,
                CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: Should return all 150 file versions, each with the full path
            Assert.That(result.Items.Count(), Is.EqualTo(150));
            Assert.That(result.Items.Select(x => x.Path).Distinct(), Is.EqualTo(new[] { "/test/file.txt" }));
        }

        /// <summary>
        /// Files are stored without a trailing directory separator and folders with one.
        /// Listing the versions of a path must find both by their full path, and a folder
        /// must be found whether or not the caller added the trailing separator.
        /// </summary>
        [Test]
        public async Task ListFileVersions_ReturnsFullPathsForFilesAndFoldersAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions);
            var sub = Path.Combine(this.DATAFOLDER, "sub");
            Directory.CreateDirectory(sub);
            var fileA = Path.Combine(this.DATAFOLDER, "a.txt");
            var fileB = Path.Combine(sub, "b.txt");
            File.WriteAllText(fileA, "aaa");
            File.WriteAllText(fileB, "bbbbb");

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

            var subWithSeparator = Library.Common.IO.Util.AppendDirSeparator(sub);

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var fileset = (await c.ListFilesetsAsync()).Filesets.Single();
                var res = await c.ListFileVersionsAsync(new[] { fileA, sub, fileB }, 0, 0);
                var byPath = res.FileVersions.Items.ToDictionary(x => x.Path);

                Assert.That(byPath.Keys, Is.EquivalentTo(new[] { fileA, subWithSeparator, fileB }), "Each path should be listed once, by its full path");
                Assert.That(byPath[fileA].IsDirectory, Is.False);
                Assert.That(byPath[fileA].Size, Is.EqualTo(3));
                Assert.That(byPath[fileB].IsDirectory, Is.False);
                Assert.That(byPath[fileB].Size, Is.EqualTo(5));
                Assert.That(byPath[subWithSeparator].IsDirectory, Is.True);
                Assert.That(res.FileVersions.Items.Select(x => x.Version).Distinct(), Is.EqualTo(new[] { 0 }));
                // The fileset timestamp is stored in epoch seconds; the version's time must be the fileset's time
                Assert.That(res.FileVersions.Items.Select(x => x.Time).Distinct(), Is.EqualTo(new[] { fileset.Time }));

                // Asking with the trailing separator finds the same folder entry
                var folderOnly = await c.ListFileVersionsAsync(new[] { subWithSeparator }, 0, 0);
                Assert.That(folderOnly.FileVersions.Items.Select(x => x.Path), Is.EqualTo(new[] { subWithSeparator }));
                Assert.That(folderOnly.FileVersions.Items.Single().IsDirectory, Is.True);
            }
        }

        /// <summary>
        /// A caller compares the hashes of two versions to see what changed between them.
        /// The size cannot show an edit that keeps the length, nor a change of only the metadata.
        /// </summary>
        [Test]
        public async Task ListFileVersions_ReportsContentAndMetadataHashesAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions) { ["upload-unchanged-backups"] = "true" };
            var file = Path.Combine(this.DATAFOLDER, "a.txt");
            var folder = Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);
            var firstTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                // Oldest: the first contents
                File.WriteAllText(file, "aaa");
                File.SetLastWriteTimeUtc(file, firstTime);
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                // An edit that keeps the size
                File.WriteAllText(file, "bbb");
                File.SetLastWriteTimeUtc(file, firstTime.AddDays(1));
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                // Nothing changed
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                // Only the metadata changed
                File.SetLastWriteTimeUtc(file, firstTime.AddDays(2));
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));
            }

            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                var res = await c.ListFileVersionsAsync(new[] { file, folder }, 0, 0);
                var versions = res.FileVersions.Items.Where(x => x.Path == file).OrderByDescending(x => x.Version).ToArray();

                Assert.That(versions, Has.Length.EqualTo(4), "The file should be listed in every version");
                Assert.That(versions.Select(x => x.Size), Is.All.EqualTo(3));
                Assert.That(versions.Select(x => x.Hash), Is.All.Not.Null.And.All.Not.Empty);
                Assert.That(versions.Select(x => x.MetadataHash), Is.All.Not.Null.And.All.Not.Empty);

                Assert.That(versions[1].Hash, Is.Not.EqualTo(versions[0].Hash), "An edit that keeps the size changes the hash");
                Assert.That(versions[2].Hash, Is.EqualTo(versions[1].Hash), "An unchanged file keeps its hash");
                Assert.That(versions[2].MetadataHash, Is.EqualTo(versions[1].MetadataHash), "An unchanged file keeps its metadata hash");
                Assert.That(versions[3].Hash, Is.EqualTo(versions[2].Hash), "A change of only the metadata keeps the content hash");
                Assert.That(versions[3].MetadataHash, Is.Not.EqualTo(versions[2].MetadataHash), "A change of the metadata changes the metadata hash");

                var folders = res.FileVersions.Items.Where(x => x.Path == folder).ToArray();
                Assert.That(folders, Is.Not.Empty);
                Assert.That(folders.Select(x => x.Hash), Is.All.Null, "A folder has no contents to hash");
            }
        }

        /// <summary>
        /// Tests that <see cref="LocalListDatabase.SearchEntriesAsync"/> works correctly
        /// with a large number of fileset IDs that triggers the temporary table code path
        /// (when count > CHUNK_SIZE = 128).
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task SearchEntries_WithLargeFilesetIds_UsesTemporaryTableAsync()
        {
            // Arrange
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Insert operation entry
            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO Operation (ID, Description, Timestamp)
                    VALUES (1, 'TestOperation', 0);")
                    .ExecuteNonQueryAsync();
            }

            // Create 150 filesets (exceeds CHUNK_SIZE of 128) to trigger temporary table path
            var filesetIds = new List<long>();
            for (int i = 0; i < 150; i++)
            {
                using var cmd = db.Connection.CreateCommand();

                // Insert RemoteVolume for the fileset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO RemoteVolume (ID, OperationID, Name, Type, State, Size, VerificationCount, DeleteGraceTime, ArchiveTime, LockExpirationTime)
                    VALUES (@id, @operationId, @name, @type, @state, @size, @verificationCount, @deleteGraceTime, @archiveTime, @lockExpirationTime);")
                    .SetParameterValue("@id", i + 1)
                    .SetParameterValue("@operationId", 1L)
                    .SetParameterValue("@name", $"volume{i}.zip")
                    .SetParameterValue("@type", "Files")
                    .SetParameterValue("@state", "Verified")
                    .SetParameterValue("@size", 1024L)
                    .SetParameterValue("@verificationCount", 0)
                    .SetParameterValue("@deleteGraceTime", 0)
                    .SetParameterValue("@archiveTime", 0)
                    .SetParameterValue("@lockExpirationTime", 0)
                    .ExecuteNonQueryAsync();

                // Insert Fileset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                    VALUES (@id, @operationId, @volumeId, @isFullBackup, @timestamp);")
                    .SetParameterValue("@id", i + 1)
                    .SetParameterValue("@operationId", 1L)
                    .SetParameterValue("@volumeId", i + 1)
                    .SetParameterValue("@isFullBackup", 1)
                    .SetParameterValue("@timestamp", i)
                    .ExecuteNonQueryAsync();

                filesetIds.Add(i + 1);
            }

            // Insert files that exist in all filesets
            using (var cmd = db.Connection.CreateCommand())
            {
                // Insert Blockset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Blockset (ID, Length, FullHash)
                    VALUES (1, 1024, 'fullhash');")
                    .ExecuteNonQueryAsync();

                // Insert Metadataset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Metadataset (ID, BlocksetID)
                    VALUES (1, 1);")
                    .ExecuteNonQueryAsync();

                // Insert PathPrefix
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO PathPrefix (ID, Prefix)
                    VALUES (1, '/test/');")
                    .ExecuteNonQueryAsync();

                // Insert FileLookup entries
                for (int i = 0; i < 10; i++)
                {
                    await cmd.SetCommandAndParameters(@"
                        INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                        VALUES (@id, @prefixId, @path, @blocksetId, @metadataId);")
                        .SetParameterValue("@id", i + 1)
                        .SetParameterValue("@prefixId", 1)
                        .SetParameterValue("@path", $"file{i}.txt")
                        .SetParameterValue("@blocksetId", 1)
                        .SetParameterValue("@metadataId", 1)
                        .ExecuteNonQueryAsync();
                }

                // Insert FilesetEntry for each fileset and file
                for (int i = 0; i < 150; i++)
                {
                    for (int j = 0; j < 10; j++)
                    {
                        await cmd.SetCommandAndParameters(@"
                            INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                            VALUES (@filesetId, @fileId, @lastModified);")
                            .SetParameterValue("@filesetId", i + 1)
                            .SetParameterValue("@fileId", j + 1)
                            .SetParameterValue("@lastModified", 0)
                            .ExecuteNonQueryAsync();
                    }
                }
            }

            // Act: Call SearchEntries with 150 fileset IDs
            // This should trigger the temporary table code path
            // Use a simple filter that matches all files (empty filter matches everything)
            var result = await db.SearchEntriesAsync(
                null,
                new FilterExpression("*", true),
                false,
                filesetIds.ToArray(),
                false,
                0,
                2000,
                CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: Should return all 1500 file versions (150 filesets * 10 files)
            Assert.That(result.Items.Count(), Is.EqualTo(1500));
        }

        /// <summary>
        /// Tests that <see cref="LocalListDatabase.SearchEntriesAsync"/> can match values inside
        /// metadata JSON when <c>searchMetadata</c> is <c>true</c>.
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task SearchEntries_WithMetadataSearch_MatchesMetadataValuesAsync()
        {
            // Arrange
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            // Insert operation entry
            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT OR IGNORE INTO Operation (ID, Description, Timestamp)
                    VALUES (1, 'TestOperation', 0);")
                    .ExecuteNonQueryAsync();
            }

            // Insert RemoteVolume and Fileset
            using (var cmd = db.Connection.CreateCommand())
            {
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO RemoteVolume (ID, OperationID, Name, Type, State, Size, VerificationCount, DeleteGraceTime, ArchiveTime, LockExpirationTime)
                    VALUES (1, 1, 'volume.zip', 'Files', 'Verified', 1024, 0, 0, 0, 0);")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                    VALUES (1, 1, 1, 1, 0);")
                    .ExecuteNonQueryAsync();
            }

            using (var cmd = db.Connection.CreateCommand())
            {
                // Insert Blockset for the Metadataset
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Blockset (ID, Length, FullHash)
                    VALUES (1, 1024, 'fullhash');")
                    .ExecuteNonQueryAsync();

                // Insert two metadata entries
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Metadataset (ID, BlocksetID, Content)
                    VALUES (1, 1, '{""o365:Name"": ""MyDocument"", ""o365:Type"": ""DriveFile""}');")
                    .ExecuteNonQueryAsync();

                await cmd.SetCommandAndParameters(@"
                    INSERT INTO Metadataset (ID, BlocksetID, Content)
                    VALUES (2, 1, '{""gsuite:Name"": ""MySheet"", ""gsuite:Type"": ""Spreadsheet""}');")
                    .ExecuteNonQueryAsync();

                // Insert PathPrefix
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO PathPrefix (ID, Prefix)
                    VALUES (1, '/test/');")
                    .ExecuteNonQueryAsync();

                // Insert FileLookup entries: one with metadata, one without
                // File 1: has metadata matching "MyDocument"
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (1, 1, 'file1.txt', 1, 1);")
                    .ExecuteNonQueryAsync();

                // File 2: has metadata matching "MySheet" (different key)
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (2, 1, 'file2.txt', 1, 2);")
                    .ExecuteNonQueryAsync();

                // File 3: no metadata
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (3, 1, 'file3.txt', 1, 0);")
                    .ExecuteNonQueryAsync();

                // Folder 4: folder with metadata matching "MyDocument"
                // BlocksetID = -100 is FOLDER_BLOCKSET_ID
                await cmd.SetCommandAndParameters(@"
                    INSERT INTO FileLookup (ID, PrefixID, Path, BlocksetID, MetadataID)
                    VALUES (4, 1, 'folder1', -100, 1);")
                    .ExecuteNonQueryAsync();

                // Insert FilesetEntry for all four entries
                for (int fileId = 1; fileId <= 4; fileId++)
                {
                    await cmd.SetCommandAndParameters(@"
                        INSERT INTO FilesetEntry (FilesetID, FileID, Lastmodified)
                        VALUES (@filesetId, @fileId, @lastModified);")
                        .SetParameterValue("@filesetId", 1)
                        .SetParameterValue("@fileId", fileId)
                        .SetParameterValue("@lastModified", 0)
                        .ExecuteNonQueryAsync();
                }
            }

            // Act: Search for "MyDocument" with metadata search enabled
            var result = await db.SearchEntriesAsync(
                null,
                new FilterExpression("MyDocument", true),
                false,
                [1],
                true, // searchMetadata
                0,
                100,
                CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: Both file1.txt and folder1 should match (via o365:Name metadata)
            Assert.That(result.Items.Count(), Is.EqualTo(2));
            var paths = result.Items.Select(x => x.Path).OrderBy(x => x).ToList();
            Assert.That(paths[0], Is.EqualTo("/test/file1.txt"));
            Assert.That(paths[1], Is.EqualTo("/test/folder1"));
            Assert.That(result.Items.First(x => x.Path == "/test/folder1").IsDirectory, Is.True);

            // Act: Search for "MySheet" with metadata search enabled
            result = await db.SearchEntriesAsync(
                null,
                new FilterExpression("MySheet", true),
                false,
                [1],
                true, // searchMetadata
                0,
                100,
                CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: Only file2.txt should match (via gsuite:Name metadata)
            Assert.That(result.Items.Count(), Is.EqualTo(1));
            Assert.That(result.Items.First().Path, Is.EqualTo("/test/file2.txt"));

            // Act: Search for "MyDocument" with metadata search DISABLED
            result = await db.SearchEntriesAsync(
                null,
                new FilterExpression("MyDocument", true),
                false,
                [1],
                false, // searchMetadata disabled
                0,
                100,
                CancellationToken.None)
                .ConfigureAwait(false);

            // Assert: No files should match (path doesn't contain "MyDocument")
            Assert.That(result.Items.Count(), Is.EqualTo(0));
        }

        /// <summary>
        /// A caller that asks for an exact time match (singleTimeMatch) has to get nothing
        /// when nothing matches. The newest fileset is the documented answer for a restore
        /// time (the at-or-before search), not for a listing of one particular version.
        /// </summary>
        [Test]
        [Category("Database")]
        public async Task GetFilesetIDs_ExactMatchWithoutAMatch_ReturnsNothingAsync()
        {
            using var tempFile = new TempFile();
            await using var db = await LocalListDatabase.CreateAsync(tempFile, null, CancellationToken.None)
                .ConfigureAwait(false);

            using (var cmd = db.Connection.CreateCommand())
            {
                foreach (var (id, timestamp) in new[] { (1L, 1000L), (2L, 2000L) })
                    await cmd.SetCommandAndParameters(@"
                        INSERT OR IGNORE INTO Fileset (ID, OperationID, VolumeID, IsFullBackup, Timestamp)
                        VALUES (@filesetId, 1, 1, 1, @timestamp);")
                        .SetParameterValue("@filesetId", id)
                        .SetParameterValue("@timestamp", timestamp)
                        .ExecuteNonQueryAsync();
            }

            async Task<long[]> Ids(long seconds, bool singleTimeMatch)
                => await db.GetFilesetIDsAsync(Library.Utility.Utility.EPOCH.AddSeconds(seconds), null, singleTimeMatch, CancellationToken.None)
                    .ToArrayAsync(cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);

            // Exact match: a time between the two filesets matches neither, and must not become "the newest"
            Assert.That(await Ids(1500, true), Is.Empty, "An exact-match lookup that matches nothing must return nothing.");
            Assert.That(await Ids(2000, true), Is.EqualTo(new[] { 2L }));
            Assert.That(await Ids(1000, true), Is.EqualTo(new[] { 1L }));

            // At-or-before (restore) semantics are unchanged, including the fallback to the newest fileset
            Assert.That(await Ids(1500, false), Is.EqualTo(new[] { 1L }));
            Assert.That(await Ids(500, false), Is.EqualTo(new[] { 2L, 1L }), "A restore time before every fileset still falls back to every fileset, newest first.");
        }

        /// <summary>
        /// The folder listing asks for one version by its time. A time that matches no
        /// version must be an error, not the newest version's listing under that time.
        /// </summary>
        [Test]
        public async Task ListFolder_TimeThatMatchesNoFileset_IsAnErrorAsync()
        {
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["upload-unchanged-backups"] = "true"
            };

            File.WriteAllText(Path.Combine(this.DATAFOLDER, "file1"), "file1");

            DateTime oldest, newest;
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
            {
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));
                TestUtils.AssertResults(await c.BackupAsync(new[] { this.DATAFOLDER }));

                var sets = (await c.ListFilesetsAsync()).Filesets.OrderBy(x => x.Time).ToArray();
                Assert.That(sets.Length, Is.EqualTo(2));
                oldest = sets.First().Time;
                newest = sets.Last().Time;
            }

            // A time before every backup matches no version
            using (var c = new Controller("file://" + this.TARGETFOLDER, options.Expand(new { time = Library.Utility.Utility.SerializeDateTime(oldest.ToUniversalTime().AddDays(-1)) }), null))
            {
                var error = Assert.ThrowsAsync<Duplicati.Library.Interface.UserInformationException>(async () => await c.ListFolderAsync([""], 0, 0, false));
                Assert.That(error!.HelpID, Is.EqualTo("NoFilesetsFound"));
            }

            // The exact time of a version still lists it
            using (var c = new Controller("file://" + this.TARGETFOLDER, options.Expand(new { time = Library.Utility.Utility.SerializeDateTime(newest.ToUniversalTime()) }), null))
            {
                var files = await c.ListFolderAsync([""], 0, 0, false);
                Assert.That(files.Entries.Items.Count(), Is.EqualTo(1));
            }
        }
    }
}