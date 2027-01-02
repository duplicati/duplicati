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
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.Builtin.MySQL;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Backs up a database on a real MySQL and a real MariaDB server in a container, restores it into
/// another database on the same server, and compares the two. The other MySQL tests check the
/// statements and the parsing, so they do not show that the programs and a server accept them.
/// The tests need Docker with Linux containers and the client programs of the maker of the server, so
/// they only run where the variable UNITTEST_SOURCE_CLIENTS names the client, "mysql" or "mariadb".
/// CI sets it in the source database job, which installs the programs.
/// </summary>
[Category("SourceContainer")]
public class MySQLSourceContainerTests : BasicSetupHelper
{
    /// <summary>
    /// Names the client programs that are installed for the tests, separated by commas
    /// </summary>
    private const string ClientsVariable = "UNITTEST_SOURCE_CLIENTS";

    private const string Database = "shop";
    private const string RestoreDatabase = "shop_restore";
    private const string SecondRestoreDatabase = "shop_restore_second";

    /// <summary>The password of the root user of the test server</summary>
    private const string Password = "only-for-this-test";

    /// <summary>
    /// Tables with the values that are easy to get wrong: text outside the basic plane, quotes and
    /// line breaks, bytes that are not text, NULL, dates, decimals, a foreign key, a table without
    /// rows and one with more rows than fit in a block. Also a view, a trigger and a function.
    /// </summary>
    private const string SeedScript = """
        SET NAMES utf8mb4;
        CREATE TABLE customers (
          id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          name VARCHAR(100) CHARACTER SET utf8mb4 NOT NULL,
          note TEXT NULL,
          balance DECIMAL(12,4) NOT NULL,
          created DATETIME(6) NOT NULL,
          active TINYINT(1) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        INSERT INTO customers (name, note, balance, created, active) VALUES
          ('Zoë Müller', NULL, 12.3400, '2026-12-30 08:15:00.123456', 1),
          ('東京 😀', 'two\nlines; a ''quote'' and a "double" one, a \\ and a tab\t.', -0.0001, '1999-01-01 00:00:00', 0),
          ('', '', 99999999.9999, '2038-01-19 03:14:08', 1);
        CREATE TABLE orders (
          id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          customer_id INT NOT NULL,
          total DOUBLE NOT NULL,
          CONSTRAINT fk_orders_customer FOREIGN KEY (customer_id) REFERENCES customers (id)
        ) ENGINE=InnoDB;
        INSERT INTO orders (customer_id, total) VALUES (1, 10.5), (1, 0), (2, 1e10);
        CREATE TABLE files (
          id INT NOT NULL PRIMARY KEY,
          data LONGBLOB NOT NULL
        ) ENGINE=InnoDB;
        INSERT INTO files VALUES (1, UNHEX('00FF27225C0A0D1A80FE')), (2, ''), (3, REPEAT(UNHEX('00C3285C'), 100000));
        CREATE TABLE empty_table (id INT NOT NULL PRIMARY KEY, label VARCHAR(10)) ENGINE=InnoDB;
        CREATE TABLE numbers (id INT NOT NULL PRIMARY KEY, text_value VARCHAR(64) NOT NULL) ENGINE=InnoDB;
        INSERT INTO numbers
          SELECT a.n + b.n * 10 + c.n * 100 + d.n * 1000, SHA2(CONCAT('row', a.n, b.n, c.n, d.n), 256)
          FROM (SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) a,
               (SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) b,
               (SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) c,
               (SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) d;
        CREATE VIEW customer_totals AS
          SELECT c.id, c.name, COALESCE(SUM(o.total), 0) AS total FROM customers c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.id, c.name;
        CREATE TABLE audit (id INT NOT NULL AUTO_INCREMENT PRIMARY KEY, order_id BIGINT NOT NULL) ENGINE=InnoDB;
        CREATE TRIGGER orders_audit AFTER INSERT ON orders FOR EACH ROW INSERT INTO audit (order_id) VALUES (NEW.id);
        CREATE FUNCTION with_tax(amount DOUBLE) RETURNS DOUBLE DETERMINISTIC RETURN amount * 1.25;
        """;

    /// <summary>
    /// What is compared between the database and its restored copy. The name of the database is
    /// written as a variable, so the same statements run on both.
    /// </summary>
    private static readonly string[] CompareQueries =
    [
        "SELECT table_name, table_type FROM information_schema.tables WHERE table_schema = DATABASE() ORDER BY table_name",
        "SELECT table_name, column_name, column_type, is_nullable, IFNULL(character_set_name, '-') FROM information_schema.columns WHERE table_schema = DATABASE() ORDER BY table_name, ordinal_position",
        "SELECT trigger_name, event_object_table, action_timing, event_manipulation FROM information_schema.triggers WHERE trigger_schema = DATABASE() ORDER BY trigger_name",
        "SELECT routine_name, routine_type FROM information_schema.routines WHERE routine_schema = DATABASE() ORDER BY routine_name",
        "SELECT constraint_name, table_name, referenced_table_name FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE() ORDER BY constraint_name",
        "SELECT id, HEX(name), IFNULL(HEX(note), 'NULL'), balance, created, active FROM customers ORDER BY id",
        "SELECT id, customer_id, total FROM orders ORDER BY id",
        "SELECT id, LENGTH(data), SHA2(data, 256) FROM files ORDER BY id",
        "SELECT COUNT(*) FROM empty_table",
        "SELECT COUNT(*), SUM(id), SHA2(GROUP_CONCAT(text_value ORDER BY id SEPARATOR ''), 256) FROM numbers",
        "SELECT id, HEX(name), total FROM customer_totals ORDER BY id",
        "SELECT id, order_id FROM audit ORDER BY id",
        "SELECT with_tax(100)",
        "SELECT table_name, auto_increment FROM information_schema.tables WHERE table_schema = DATABASE() AND auto_increment IS NOT NULL ORDER BY table_name",
    ];

    /// <summary>
    /// Whether Docker runs and uses Linux containers; on Windows it can be set to Windows containers
    /// </summary>
    private static async Task<bool> IsLinuxDockerAvailableAsync()
    {
        try
        {
            using var client = new DockerClientConfiguration().CreateClient();
            return string.Equals((await client.System.GetSystemInfoAsync()).OSType, "linux", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Skips the test unless the variable names its client programs
    /// </summary>
    private static void RequireClient(string client)
    {
        var clients = (Environment.GetEnvironmentVariable(ClientsVariable) ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!clients.Contains(client, StringComparer.OrdinalIgnoreCase))
            Assert.Ignore($"Set {ClientsVariable}={client} to run this test; it needs Docker and the client programs of that name");
    }

    /// <summary>
    /// Runs statements in a database with the client program inside the container
    /// </summary>
    private static async Task<string> RunSqlAsync(IContainer server, string client, string? database, string sql)
    {
        var script = "/tmp/" + Guid.NewGuid().ToString("N") + ".sql";
        await server.CopyAsync(Encoding.UTF8.GetBytes(sql), script, UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead);
        var result = await server.ExecAsync(["sh", "-c", $"MYSQL_PWD='{Password}' {client} --protocol=tcp --host=127.0.0.1 --user=root --default-character-set=utf8mb4 --batch --skip-column-names --max-allowed-packet=1G {database} < {script}"]);
        Assert.That(result.ExitCode, Is.EqualTo(0), result.Stdout + result.Stderr);
        return result.Stdout;
    }

    /// <summary>
    /// The answers that describe what a database holds
    /// </summary>
    private static async Task<string> DescribeAsync(IContainer server, string client, string database)
        // MySQL answers questions about the tables from a cache, which would hide a change
        => await RunSqlAsync(server, client, database, (client == "mysql" ? "SET SESSION information_schema_stats_expiry = 0;\n" : string.Empty) + "SET SESSION group_concat_max_len = 100000000;\n" + string.Join(";\nSELECT '--';\n", CompareQueries) + ";\n");

    private static string SourceUrl(IContainer server, string database)
        => $"mysql://?{MySQLOptions.HostOption}={server.Hostname}&{MySQLOptions.PortOption}={server.GetMappedPublicPort(MySQLOptions.DefaultPort)}&{MySQLOptions.DatabaseOption}={database}"
            + $"&{MySQLOptions.UsernameOption}=root&{MySQLOptions.PasswordOption}={Password}&{MySQLOptions.SslModeOption}={MySQLOptions.SslModeRequired}";

    private async Task RestoreAsync(IContainer server, string client, Dictionary<string, string> options, string database, int version)
    {
        await RunSqlAsync(server, client, null, $"CREATE DATABASE {database} CHARACTER SET utf8mb4;");
        var restoreOptions = new Dictionary<string, string>(options) { ["restore-path"] = "@" + SourceUrl(server, database), ["version"] = version.ToString() };
        using var c = new Controller("file://" + TARGETFOLDER, restoreOptions, null);
        TestUtils.AssertResults(await c.RestoreAsync(["*"]));
    }

    [TestCase("mysql:lts", false)]
    [TestCase("mariadb:lts", true)]
    public async Task ADatabaseIsBackedUpAndRestoredAsync(string image, bool isMariaDB)
    {
        var client = isMariaDB ? "mariadb" : "mysql";
        RequireClient(client);
        if (!await IsLinuxDockerAvailableAsync())
            Assert.Fail("Docker with Linux containers is not available");

        // The source prefers the programs of the maker of the server, and those are the ones to test with
        var probe = MySQLOptions.Parse(new Dictionary<string, string?>
        {
            [MySQLOptions.HostOption] = "localhost",
            [MySQLOptions.DatabaseOption] = Database,
            [MySQLOptions.UsernameOption] = "root",
        });
        try
        {
            var dump = await MySQLClientTools.LocateAsync(MySQLClientTools.DumpNames, isMariaDB, probe, CancellationToken.None);
            if (dump.IsMariaDB != isMariaDB)
                Assert.Fail($"The client programs of {(isMariaDB ? "MariaDB" : "MySQL")} are not installed; found {dump.Version}");
        }
        catch (Duplicati.Library.Interface.UserInformationException ex)
        {
            Assert.Fail(ex.Message);
        }

        var server = new ContainerBuilder()
            .WithImage(image)
            .WithEnvironment(isMariaDB ? "MARIADB_ROOT_PASSWORD" : "MYSQL_ROOT_PASSWORD", Password)
            .WithEnvironment(isMariaDB ? "MARIADB_DATABASE" : "MYSQL_DATABASE", Database)
            .WithPortBinding(MySQLOptions.DefaultPort, true)
            // The server that sets up the database does not listen on TCP, so this waits for the real one
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("sh", "-c", $"MYSQL_PWD='{Password}' {client} --protocol=tcp --host=127.0.0.1 --user=root --execute='SELECT 1'"))
            .Build();

        try
        {
            await server.StartAsync();

            await RunSqlAsync(server, client, Database, SeedScript);
            var expected = await DescribeAsync(server, client, Database);
            Assert.That(expected, Does.Contain("customer_totals"), "The database was not filled");

            var source = $"@/db|{SourceUrl(server, Database)}";
            // A source that cannot be read fails the backup with its reason, instead of a warning
            var options = TestOptions;
            options["abort-if-source-missing"] = "true";
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            await RestoreAsync(server, client, options, RestoreDatabase, 0);
            Assert.That(await DescribeAsync(server, client, RestoreDatabase), Is.EqualTo(expected));

            // A change to one table, and a second version
            await RunSqlAsync(server, client, Database, "INSERT INTO orders (customer_id, total) VALUES (3, 42); UPDATE customers SET note = 'changed' WHERE id = 1; DELETE FROM numbers WHERE id >= 9000;");
            var changed = await DescribeAsync(server, client, Database);
            Assert.That(changed, Is.Not.EqualTo(expected));

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            await RestoreAsync(server, client, options, SecondRestoreDatabase, 0);
            Assert.That(await DescribeAsync(server, client, SecondRestoreDatabase), Is.EqualTo(changed));

            // The first version still restores to what the database held then
            await RunSqlAsync(server, client, null, $"DROP DATABASE {RestoreDatabase};");
            await RestoreAsync(server, client, options, RestoreDatabase, 1);
            Assert.That(await DescribeAsync(server, client, RestoreDatabase), Is.EqualTo(expected));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
