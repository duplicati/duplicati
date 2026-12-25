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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.MySQL;
using Duplicati.Library.Utility;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests of the MySQL and MariaDB source and restore destination that need no server. The dumps are
/// written the way mariadb-dump 11.8 writes them.
/// </summary>
[TestFixture]
[Category("MySQL")]
public class MySQLProviderTests
{
    private const string Url = "mysql://?mysql-host=db.example.com&mysql-database=app&mysql-username=backup&mysql-password=s3cret";

    private static readonly MySQLClientTools.ClientProgram MariaDB = new("/usr/bin/mysqldump", true, "mysqldump from 11.8.6-MariaDB");
    private static readonly MySQLClientTools.ClientProgram MySQL = new("/usr/bin/mysqldump", false, "mysqldump  Ver 8.4.3 for Linux on x86_64 (MySQL Community Server - GPL)");

    /// <summary>The names, columns and rows a dump has to get right</summary>
    private const string RowDump =
        "/*M!999999\\- enable the sandbox mode */ \n\n"
        + "/*!40101 SET NAMES utf8mb4 */;\n"
        + "SET @OLD_AUTOCOMMIT=@@AUTOCOMMIT, @@AUTOCOMMIT=0;\nCOMMIT;\nSET AUTOCOMMIT=@OLD_AUTOCOMMIT;\n"
        + "INSERT INTO `created_later` (`x`) VALUES (1);\n"
        + "INSERT INTO `parent` (`id`, `note`) VALUES (1,'l1\\nl2;');\n"
        + "INSERT INTO `parent` (`id`, `note`) VALUES (2,');');\n"
        + "INSERT INTO `parent` (`id`, `note`) VALUES (3,' VALUES (');\n"
        + "COMMIT;\n"
        + "INSERT INTO `we.ird ``name%` (`c``o l`, `x) VALUES (`) VALUES (1,2);\n"
        + "COMMIT;\n/*!40101 SET SQL_MODE=@OLD_SQL_MODE */;\n\n";

    private static readonly (string, IEnumerable<string>)[] RowDumpTables =
    [
        ("empty_first", ["x"]),
        ("parent", ["id", "note"]),
        ("empty_t", ["x"]),
        ("we.ird `name%", ["c`o l", "x) VALUES ("]),
        ("z", ["x"]),
    ];

    /// <summary>
    /// A dump that was recorded, or cut short, with the way the program ended. The output is handed
    /// out in parts of a given length.
    /// </summary>
    private sealed class RecordedProgram(string dump, int exitCode = 0, string errorOutput = "", int readLength = int.MaxValue) : MySQLClientTools.IRunningProgram
    {
        private sealed class PartStream(byte[] data, int length) : MemoryStream(data, false)
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => base.ReadAsync(buffer[..Math.Min(buffer.Length, length)], cancellationToken);
        }

        public string Name => "mariadb-dump";
        public Stream Output { get; } = new PartStream(Encoding.UTF8.GetBytes(dump), readLength);
        public Stream Input => Stream.Null;
        public Task<(int ExitCode, string ErrorOutput)> WaitForExitAsync(CancellationToken cancellationToken)
            => Task.FromResult((exitCode, errorOutput));
        public void Dispose() { }
    }

    private static Dictionary<string, string?> FromUrl(string url, Dictionary<string, string?>? options = null)
        => PostgreSQLTestOptions.FromUrl(url, options ?? []);

    private static async Task<string> ReadTableAsync(MySQLDumpSession session, string table, int blockSize = 1024)
    {
        using var stream = new MySQLRowStream(session, table, blockSize, null);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return Encoding.UTF8.GetString(ms.ToArray().Where(x => x != 0).ToArray());
    }

    private static string TablePath(string name)
        => "/db" + Path.DirectorySeparatorChar + MySQLSourceProvider.TablesFolderName + Path.DirectorySeparatorChar + name;

    [Test]
    public void TheProvidersAreRegistered()
    {
        Assert.That(SourceProviderLoader.Keys, Does.Contain(MySQLOptions.Scheme));
        Assert.That(RestoreDestinationProviderLoader.Keys, Does.Contain(MySQLOptions.Scheme));
        Assert.That(new MySQLRestoreProvider().SupportedCommands.Select(x => x.Name), Is.Unique.And.SupersetOf(new MySQLSourceProvider().SupportedCommands.Select(x => x.Name)));
    }

    [Test]
    public void TheOptionsHaveDefaultsAndRejectBadValues()
    {
        using var options = MySQLOptions.Parse(FromUrl(Url));
        Assert.That((options.Host, options.Port, options.Database, options.Username, options.Password), Is.EqualTo(("db.example.com", 3306, "app", "backup", "s3cret")));
        Assert.That(options.SslMode, Is.EqualTo(MySQLOptions.SslModeRequired));
        Assert.That(options.BlockSize, Is.EqualTo(1024 * 1024));

        foreach (var bad in new[] { "mysql-port=0", "mysql-port=x", "mysql-sslmode=preferred", "mysql-max-database-size=0", "mysql-sslca-content=x", "blocksize=0" })
            Assert.Throws<UserInformationException>(() => MySQLOptions.Parse(FromUrl(Url + "&" + bad)), bad);
        Assert.Throws<UserInformationException>(() => MySQLOptions.Parse(FromUrl("mysql://?mysql-host=x")));
        Assert.Throws<UserInformationException>(() => MySQLRestoreOptions.Parse(FromUrl(Url + "&mysql-restore-mode=x")));
        Assert.Throws<UserInformationException>(() => MySQLRestoreOptions.Parse(FromUrl(Url, new() { ["restore-legacy"] = "true" })));
    }

    [Test]
    public void ThePasswordIsOnlyInTheEnvironment()
    {
        using var options = MySQLOptions.Parse(FromUrl(Url));
        foreach (var program in new[] { MariaDB, MySQL })
            foreach (var arguments in new[]
            {
                MySQLClientTools.BuildQueryArguments(program, options, "select 1"),
                MySQLClientTools.BuildScriptArguments(program, options),
                MySQLClientTools.BuildTableDefinitionArguments(program, options, ["v"]),
                MySQLClientTools.BuildProgramArguments(program, options),
                MySQLClientTools.BuildViewArguments(program, options, ["v"]),
                MySQLClientTools.BuildRowArguments(program, options, ["t"]),
            })
            {
                var startInfo = MySQLClientTools.BuildStartInfo(program, arguments, options);
                Assert.That(startInfo.ArgumentList, Has.None.Contains("s3cret"));
                Assert.That(startInfo.Environment["MYSQL_PWD"], Is.EqualTo("s3cret"));
                // The programs only take this as the first argument
                Assert.That(startInfo.ArgumentList[0], Is.EqualTo("--no-defaults"));
            }

        // Text from a backup must not be able to run a program through the client
        Assert.That(MySQLClientTools.BuildScriptArguments(MariaDB, options), Does.Contain("--binary-mode"));
    }

    [TestCase(MySQLOptions.SslModeDisabled, "--skip-ssl", "--ssl-mode=DISABLED")]
    [TestCase(MySQLOptions.SslModeRequired, "--ssl --skip-ssl-verify-server-cert", "--ssl-mode=REQUIRED")]
    [TestCase(MySQLOptions.SslModeVerifyCa, "--ssl --ssl-verify-server-cert", "--ssl-mode=VERIFY_CA")]
    [TestCase(MySQLOptions.SslModeVerifyIdentity, "--ssl --ssl-verify-server-cert", "--ssl-mode=VERIFY_IDENTITY")]
    public void EachKindOfProgramGetsItsOwnTlsOptions(string mode, string mariaDB, string mySQL)
    {
        using var options = MySQLOptions.Parse(FromUrl(Url + "&mysql-sslmode=" + mode));
        string Ssl(MySQLClientTools.ClientProgram program)
            => string.Join(" ", MySQLClientTools.BuildConnectionArguments(program, options).Where(x => x.Contains("ssl")));

        Assert.That(Ssl(MariaDB), Is.EqualTo(mariaDB));
        Assert.That(Ssl(MySQL), Is.EqualTo(mySQL));
    }

    [TestCase("8.4.3", false, true)]
    [TestCase("9.1.0-commercial", false, true)]
    [TestCase("5.7.44-log", false, false)]
    [TestCase("11.8.6-MariaDB-5ubuntu0.1 from Ubuntu", true, true)]
    [TestCase("5.5.5-10.11.6-MariaDB", true, true)]
    [TestCase("10.5.29-MariaDB", true, false)]
    [TestCase("unknown", false, false)]
    public void TheServerVersionIsRead(string version, bool mariaDB, bool supported)
    {
        var info = MySQLClientTools.ParseServerInfo([[version, "4096"], ["Ssl_cipher", ""]]);
        Assert.That((info.IsMariaDB, info.IsSupported, info.DatabaseSize, info.Encrypted), Is.EqualTo((mariaDB, supported, 4096L, false)));
        Assert.That(MySQLClientTools.ParseServerInfo([[version, "0"], ["Ssl_cipher", "TLS_AES_256_GCM_SHA384"]]).Encrypted, Is.True);
        Assert.Throws<UserInformationException>(() => MySQLClientTools.ParseServerInfo([[version, "0"]]));
    }

    [Test]
    public void TheTablesAreFoundInTheStatementsThatCreateThem()
    {
        var first = "CREATE TABLE `a``;b` (\n  `id` int(11) NOT NULL COMMENT 'it''s; \\'x\\';\\\\',\n  `c;` text DEFAULT \"`\"\n) ENGINE=InnoDB;";
        var second = "CREATE TABLE `b` (\n  `id` int(11) COMMENT '\nCREATE TABLE `no` (x int);'\n)\n/*!50100 PARTITION BY HASH (`id`)\nPARTITIONS 4 */;";
        var tables = MySQLText.ParseTables(Encoding.UTF8.GetBytes("/*!40101 SET NAMES utf8mb4 */;\nDROP TABLE IF EXISTS `a``;b`;\n" + first + "\nCREATE SEQUENCE `s` start with 1;\n" + second + "\n"));

        Assert.That(tables, Is.EqualTo(new[] { ("a`;b", first), ("b", second) }));
    }

    [Test]
    public void OnlyTheUserOfAProgramOrViewIsRemoved()
    {
        const string statements =
            "CREATE DEFINER=`ro``ot`@`local host` FUNCTION `f1`(a int) RETURNS int(11)\n"
            + "return 'CREATE DEFINER=`x`@`y` é' ;;\n"
            + "/*!50003 CREATE*/ /*!50017 DEFINER=`root`@`localhost`*/ /*!50003 trigger tr */;;\n"
            + "/*!50106 CREATE*/ /*!50117 DEFINER=`root`@`%`*/ /*!50106 EVENT `ev` */ ;;\n"
            + "/*!50013 DEFINER=`root`@`localhost` SQL SECURITY DEFINER */\n";

        Assert.That(Encoding.UTF8.GetString(MySQLText.RemoveDefiners(Encoding.UTF8.GetBytes(statements))), Is.EqualTo(
            "CREATE FUNCTION `f1`(a int) RETURNS int(11)\n"
            + "return 'CREATE DEFINER=`x`@`y` é' ;;\n"
            + "/*!50003 CREATE*/ /*!50017 */ /*!50003 trigger tr */;;\n"
            + "/*!50106 CREATE*/ /*!50117 */ /*!50106 EVENT `ev` */ ;;\n"
            + "/*!50013 SQL SECURITY DEFINER */\n"));
    }

    [Test]
    public void TheCommandForTheMariaDBClientAndTheLineEndsOfWindowsAreRemoved()
    {
        static string Normalize(string text, bool windows)
            => Encoding.UTF8.GetString(MySQLText.Normalize(Encoding.UTF8.GetBytes(text), windows));

        Assert.That(Normalize("/*M!999999\\- enable the sandbox mode */ \nSELECT 1;\r\n", false), Is.EqualTo("SELECT 1;\r\n"));
        // A line that ended with a carriage return in the database has two on Windows
        Assert.That(Normalize("SELECT 1;\r\nA\r\r\n\r", true), Is.EqualTo("SELECT 1;\nA\r\n\r"));
    }

    [TestCase(1, false)]
    [TestCase(7, false)]
    [TestCase(int.MaxValue, false)]
    [TestCase(1, true)]
    [TestCase(int.MaxValue, true)]
    public async Task TheRowsOfEachTableAreReadInOrder(int readLength, bool windows)
    {
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(windows ? RowDump.Replace("\n", "\r\n") : RowDump, 0, "", readLength), RowDumpTables, null, CancellationToken.None);

        Assert.That(await ReadTableAsync(session, "empty_first"), Is.EqualTo("-- end of rows\n"));
        Assert.That(await ReadTableAsync(session, "parent"), Is.EqualTo(
            "INSERT INTO `parent` (`id`, `note`) VALUES\n(1,'l1\\nl2;'),\n(2,');'),\n(3,' VALUES (');\n-- end of rows\n"));
        Assert.That(await ReadTableAsync(session, "empty_t"), Is.EqualTo("-- end of rows\n"));
        Assert.That(await ReadTableAsync(session, "we.ird `name%"), Is.EqualTo(
            "INSERT INTO `we.ird ``name%` (`c``o l`, `x) VALUES (`) VALUES\n(1,2);\n-- end of rows\n"));
        Assert.That(await ReadTableAsync(session, "z"), Is.EqualTo("-- end of rows\n"));
    }

    [Test]
    public async Task TheRowsNobodyReadAreDiscarded()
    {
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(RowDump), RowDumpTables, null, CancellationToken.None);
        Assert.That(await ReadTableAsync(session, "we.ird `name%"), Does.Contain("(1,2);"));
    }

    [Test]
    public async Task ATableReadInPartIsNotMixedWithTheNext()
    {
        var row = new string('x', 1024 * 1024);
        var dump = $"INSERT INTO `a` (`v`) VALUES ('{row}');\nINSERT INTO `b` (`v`) VALUES ('b');\n";
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(dump), [("a", ["v"]), ("b", ["v"])], null, CancellationToken.None);
        using (var stream = new MySQLRowStream(session, "a", 1024, null))
            Assert.That(await stream.ReadAsync(new byte[100].AsMemory(), CancellationToken.None), Is.EqualTo(100));

        Assert.That(await ReadTableAsync(session, "b"), Is.EqualTo("INSERT INTO `b` (`v`) VALUES\n('b');\n-- end of rows\n"));
    }

    [Test]
    public async Task ADumpThatFailsFailsTheTableBeingReadAndEveryLaterOne()
    {
        // Cut after a row, so only the exit code tells that the rows are not complete
        var end = RowDump.IndexOf("INSERT INTO `parent` (`id`, `note`) VALUES (3", StringComparison.Ordinal);
        foreach (var length in new[] { end, end - 10, end + 20 })
        {
            using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(RowDump.Substring(0, length), 3, "Error 1412: Table definition has changed"), RowDumpTables, null, CancellationToken.None);
            foreach (var table in new[] { "parent", "empty_t", "z" })
                Assert.That(Assert.ThrowsAsync<IOException>(() => ReadTableAsync(session, table))!.Message, Does.Contain("Error 1412"), $"{length} {table}");
        }

        Assert.ThrowsAsync<UserInformationException>(() => MySQLDumpSession.StartAsync(new RecordedProgram("", 2, "Access denied"), RowDumpTables, null, CancellationToken.None));
    }

    [Test]
    public async Task ADumpThatLostItsConnectionSaysWhatToChange()
    {
        const string lost = "mariadb-dump: Error 2013: Lost connection to server during query when dumping table `parent` at row: 2";
        var cut = RowDump.Substring(0, RowDump.IndexOf("INSERT INTO `parent` (`id`, `note`) VALUES (3", StringComparison.Ordinal));

        using (var session = await MySQLDumpSession.StartAsync(new RecordedProgram(cut, 3, lost), RowDumpTables, "Raise net_write_timeout", CancellationToken.None))
            Assert.That(Assert.ThrowsAsync<IOException>(() => ReadTableAsync(session, "parent"))!.Message, Does.Contain("Error 2013").And.Contain("Raise net_write_timeout"));

        // Another failure has another cause, and the program of MySQL sets the timeout itself
        using (var session = await MySQLDumpSession.StartAsync(new RecordedProgram(cut, 3, "Error 1412: Table definition has changed"), RowDumpTables, "Raise net_write_timeout", CancellationToken.None))
            Assert.That(Assert.ThrowsAsync<IOException>(() => ReadTableAsync(session, "parent"))!.Message, Does.Not.Contain("net_write_timeout"));
        using (var session = await MySQLDumpSession.StartAsync(new RecordedProgram(cut, 3, lost), RowDumpTables, null, CancellationToken.None))
            Assert.That(Assert.ThrowsAsync<IOException>(() => ReadTableAsync(session, "parent"))!.Message, Does.Not.Contain("net_write_timeout"));
    }

    [Test]
    public async Task ATableThatGotAColumnDuringTheDumpFailsAlone()
    {
        (string, IEnumerable<string>)[] tables = [("parent", ["id"]), ("we.ird `name%", ["C`O L", "x) VALUES (", "dropped"])];
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(RowDump), tables, null, CancellationToken.None);

        Assert.That(Assert.ThrowsAsync<IOException>(() => ReadTableAsync(session, "parent"))!.Message, Does.Contain("note"));
        Assert.That(await ReadTableAsync(session, "we.ird `name%"), Does.Contain("(1,2);"));
    }

    [Test]
    public async Task ADumpThatIsNotUnderstoodFails()
    {
        // The rows of a table must not be taken to be missing because the tables have another order
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(RowDump), RowDumpTables.Reverse(), null, CancellationToken.None);
        Assert.That(Assert.ThrowsAsync<IOException>(async () =>
        {
            foreach (var (table, _) in RowDumpTables.Reverse())
                await ReadTableAsync(session, table);
        }), Is.Not.Null);

        Assert.ThrowsAsync<UserInformationException>(() => MySQLDumpSession.StartAsync(new RecordedProgram("REPLACE INTO `a` VALUES (1);\n"), RowDumpTables, null, CancellationToken.None));
    }

    [Test]
    public async Task ATableCanOnlyBeOpenedOnce()
    {
        using var options = MySQLOptions.Parse(FromUrl(Url));
        using var session = await MySQLDumpSession.StartAsync(new RecordedProgram(RowDump), RowDumpTables, null, CancellationToken.None);
        var statements = new MySQLSourceEntry.Statements([1], [2], [3], new MySQLClientTools.ServerInfo("11.8.6-MariaDB", 1, true), "x", "run-1");
        var root = MySQLSourceEntry.CreateTree("/db", options, RowDumpTables.Select(x => x.Item1), statements, session, DateTime.UtcNow);
        var entry = root.Find(TablePath("parent.sql"), false)!;

        using var first = await entry.OpenRead(CancellationToken.None);
        Assert.That(first.ReadByte(), Is.EqualTo((int)'I'));
        using var second = await entry.OpenRead(CancellationToken.None);
        Assert.Throws<IOException>(() => second.ReadByte());

        var metadata = await entry.GetMinorMetadata(CancellationToken.None);
        Assert.That(metadata[MySQLSourceProvider.MetadataRunId], Is.EqualTo("run-1"));
        Assert.That(metadata[MySQLSourceProvider.MetadataTable], Is.EqualTo("parent"));
    }

    private static byte[] Segment(IEnumerable<string> rows, int blockSize)
    {
        var segmenter = new MySQLRowSegmenter(blockSize);
        var output = new MemoryStream();
        var buffer = new byte[777];
        void Drain()
        {
            while (segmenter.HasOutput)
                output.Write(buffer, 0, segmenter.Read(buffer));
        }

        foreach (var row in rows)
        {
            segmenter.BeginRow("INSERT INTO `t` (`v`) VALUES"u8);
            segmenter.AddToRow(Encoding.UTF8.GetBytes(row));
            segmenter.EndRow();
            if (segmenter.IsFull)
                Drain();
        }

        Drain();
        segmenter.EndTable();
        Drain();
        return output.ToArray();
    }

    private static List<string> TestRows(int count)
    {
        var random = new Random(42);
        return Enumerable.Range(0, count).Select(i => $"({i},'{new string((char)('a' + i % 26), random.Next(5, 200))}')").ToList();
    }

    [Test]
    public void ARowAddedEarlyChangesFewBlocks()
    {
        const int blockSize = 10 * 1024;
        var rows = TestRows(20000);
        var before = Segment(rows, blockSize).Chunk(blockSize).Select(Convert.ToHexString).ToHashSet();
        rows.Insert(3, "(-1,'new')");
        rows.RemoveAt(10000);
        var after = Segment(rows, blockSize).Chunk(blockSize).Select(Convert.ToHexString).ToList();

        Assert.That(after.Count, Is.GreaterThan(150));
        // At most one segment for each of the changes, besides the one the change is in
        Assert.That(after.Count(x => !before.Contains(x)), Is.LessThanOrEqualTo(4 * MySQLRowSegmenter.MaxSegmentBlocks));
    }

    [Test]
    public void EachStatementIsCompleteAndOfLimitedLength()
    {
        // The block size is larger than a statement the servers take, so the length must not follow it
        var rows = TestRows(50000);
        var text = Encoding.UTF8.GetString(Segment(rows, 50 * 1024 * 1024).Where(x => x != 0).ToArray());
        var statements = text.Split(";\n");

        Assert.That(statements[^1], Is.EqualTo("-- end of rows\n"));
        Assert.That(statements[..^1], Has.All.StartsWith("INSERT INTO `t` (`v`) VALUES\n("));
        Assert.That(statements.Length, Is.GreaterThan(4));
        Assert.That(statements.Max(x => x.Length), Is.LessThan(MySQLRowSegmenter.MaxStatementLength + 1024));
        Assert.That(statements[..^1].SelectMany(x => x.Split('\n').Skip(1)).Select(x => x.TrimEnd(',')), Is.EqualTo(rows));
    }

    [Test]
    public void TheRestoredRowsAreTheStatementsWithoutPaddingAndEndMarker()
    {
        var stored = Segment(TestRows(500), 1024);
        var expected = Encoding.UTF8.GetString(stored.Where(x => x != 0).ToArray()).Replace("-- end of rows\n", "");
        foreach (var part in new[] { 1, 100, stored.Length })
        {
            var filter = new MySQLRowFilter("t");
            var output = new MemoryStream();
            foreach (var chunk in stored.Chunk(part))
            {
                Assert.That(filter.EndSeen, Is.False);
                var buffer = new byte[chunk.Length];
                output.Write(buffer, 0, filter.Filter(chunk, buffer));
            }

            Assert.That(filter.EndSeen, Is.True);
            Assert.That(Encoding.UTF8.GetString(output.ToArray()), Is.EqualTo(expected));
            Assert.Throws<IOException>(() => filter.Filter("D"u8, new byte[1]));
        }

        var cut = new MySQLRowFilter("t");
        cut.Filter(stored.AsSpan(0, stored.Length - 1), new byte[stored.Length]);
        Assert.That(cut.EndSeen, Is.False);
        Assert.Throws<IOException>(() => new MySQLRowFilter("t").Filter("(1);\n-- end; DROP"u8, new byte[100]));
    }

    [Test]
    public void DatesThatDoNotExistAreKeptWhenTheRowsAreLoaded()
    {
        // Without the mode, the server replaces a date such as 2026-02-30 by zeros and only gives a warning
        Assert.That(MySQLRestoreProvider.BuildLoadScript("t", false), Does.Match("sql_mode = '[^']*ALLOW_INVALID_DATES"));
    }

    [Test]
    public void EntriesAreToldApartByName()
    {
        Assert.That(MySQLSourceProvider.TableEntryName("we.ird/name%"), Is.EqualTo("we%2Eird%2Fname%25.sql"));
        Assert.That(MySQLRestoreProvider.Classify("/mysql/tables/we%2Eird%2Fname%25.sql"), Is.EqualTo((MySQLRestoreProvider.EntryKind.Table, "we%2Eird%2Fname%25.sql", "we.ird/name%")));
        // A table can have the name of one of the other entries
        Assert.That(MySQLRestoreProvider.Classify("\\mysql\\definitions.sql").Table, Is.EqualTo("definitions"));
        Assert.That(MySQLRestoreProvider.Classify("/mysql/definitions").Kind, Is.EqualTo(MySQLRestoreProvider.EntryKind.Statements));
        Assert.That(MySQLRestoreProvider.Classify("/mysql/tables/a.sql" + StreamedSource.PartialEntrySuffix).Kind, Is.EqualTo(MySQLRestoreProvider.EntryKind.Partial));
        Assert.Throws<UserInformationException>(() => MySQLRestoreProvider.Classify("/mysql/tables/a.txt"));
    }

    [Test]
    public void TheTablesTheFilterLeavesOutAreNotDumped()
    {
        var filter = MySQLOptions.Parse(FromUrl(Url, new() { ["filter"] = "-" + TablePath("log.sql") })).Filter;
        Assert.That(MySQLSourceProvider.TablesLeftOut(filter, "/db", ["Log", "log", "other"]), Is.EqualTo(new[] { "log" }));
        Assert.That(MySQLSourceProvider.TablesLeftOut(null, "/db", ["log"]), Is.Empty);

        using var options = MySQLOptions.Parse(FromUrl(Url));
        Assert.That(MySQLClientTools.BuildRowArguments(MariaDB, options, ["log"]), Does.Contain("--ignore-table=app.log"));
    }

    [TestCase("GRANT ALL PRIVILEGES ON *.* TO `bk`@`%`", true, true)]
    [TestCase("GRANT SELECT, SHOW VIEW, TRIGGER ON `my_app`.* TO `bk`@`%`", true, false)]
    [TestCase("GRANT ALL PRIVILEGES ON `my\\_app`.* TO `bk`@`%`", true, true)]
    [TestCase("GRANT ALL PRIVILEGES ON `my%`.* TO `bk`@`%`", true, true)]
    [TestCase("GRANT ALL PRIVILEGES ON `other`.* TO `bk`@`%`", false, false)]
    [TestCase("GRANT ALL PRIVILEGES ON `my_app`.`one` TO `bk`@`%`", false, false)]
    [TestCase("GRANT `backup_role`@`%` TO `bk`@`%`", true, true)]
    [TestCase("GRANT SHOW_ROUTINE ON *.* TO `bk`@`%`", false, true)]
    [TestCase("GRANT SHOW CREATE ROUTINE ON *.* TO `bk`@`%` IDENTIFIED BY PASSWORD 'x'", false, true)]
    [TestCase("GRANT EXECUTE ON `my_app`.* TO `bk`@`%`", false, true)]
    [TestCase("GRANT SELECT ON *.* TO `bk`@`%`", false, true)]
    [TestCase("GRANT SELECT ON `TRIGGER`.* TO `bk`@`%`", false, false)]
    [TestCase("GRANT SELECT ON `mysql`.`proc` TO `bk`@`%`", false, true)]
    [TestCase("GRANT SELECT, INSERT ON `mysql`.`proc` TO `bk`@`%`", false, true)]
    [TestCase("GRANT SELECT (`name`) ON `mysql`.`proc` TO `bk`@`%`", false, false)]
    [TestCase("GRANT INSERT ON `mysql`.`proc` TO `bk`@`%`", false, false)]
    [TestCase("GRANT SELECT ON `my_app`.`proc` TO `bk`@`%`", false, false)]
    [TestCase("GRANT USAGE ON *.* TO `bk`@`%`", false, false)]
    [TestCase("REVOKE TRIGGER, EXECUTE ON `my_app`.* FROM `bk`@`%`", false, false)]
    public void TheRightToSeeProgramsIsFoundInTheGrants(string grant, bool triggers, bool routines)
        => Assert.That((MySQLSourceProvider.GrantsTriggers(grant, "my_app"), MySQLSourceProvider.GrantsRoutines(grant, "my_app")), Is.EqualTo((triggers, routines)));

    [Test]
    public async Task ADatabaseListedToBeShownHasTheEntriesOfABackupAndNoDump()
    {
        using var options = MySQLOptions.Parse(FromUrl(Url));
        var root = MySQLSourceEntry.CreateTree("/db", options, ["a"], null, null, DateTime.UtcNow);
        var children = new List<string>();
        await foreach (var child in root.Enumerate(CancellationToken.None))
            children.Add(child.Path.TrimEnd(Path.DirectorySeparatorChar).Split('/', '\\').Last());

        Assert.That(children, Is.EqualTo(new[] { "definitions", "programs", "views", "tables" }));
        Assert.ThrowsAsync<InvalidOperationException>(() => root.Find(TablePath("a.sql"), false)!.OpenRead(CancellationToken.None));
    }

    [Test]
    public void ARestoreOfTheWholeDatabaseNeedsTheStatementsThatCreateTheTables()
    {
        using var database = new MySQLRestoreProvider(Url, FromUrl(Url));
        Assert.ThrowsAsync<UserInformationException>(() => database.SetRestoreSelection(["/mysql/a.sql"], CancellationToken.None));
        Assert.DoesNotThrowAsync(() => database.SetRestoreSelection(["/mysql/a.sql", "/mysql/definitions"], CancellationToken.None));

        using var tables = new MySQLRestoreProvider(Url, FromUrl(Url + "&mysql-restore-mode=tables"));
        Assert.DoesNotThrowAsync(() => tables.SetRestoreSelection(["/mysql/a.sql"], CancellationToken.None));
    }
}
