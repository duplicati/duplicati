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
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Backs up a database on a real PostgreSQL server in a container, restores it into another database
/// on the same server, and compares the two. The other PostgreSQL tests check the arguments and the
/// parsing, so they do not show that pg_dump, pg_restore and a server work with them. The tests need
/// Docker with Linux containers and the client programs of the same major version as the server, so
/// they only run where the variable UNITTEST_SOURCE_CLIENTS names the client, such as "postgresql-18".
/// CI sets it in the source database job, which installs the programs.
/// </summary>
[Category("SourceContainer")]
public class PostgreSQLSourceContainerTests : BasicSetupHelper
{
    /// <summary>
    /// Names the client programs that are installed for the tests, separated by commas
    /// </summary>
    private const string ClientsVariable = "UNITTEST_SOURCE_CLIENTS";

    private const string Database = "shop";
    private const string RestoreDatabase = "shop_restore";
    private const string SecondRestoreDatabase = "shop_restore_second";

    /// <summary>The password of the postgres role of the test server</summary>
    private const string Password = "only-for-this-test";

    /// <summary>
    /// Tables with the values that are easy to get wrong: text outside the basic plane, quotes,
    /// backslashes, tabs and line breaks, bytes that are not text, NULL, an empty string, dates, decimals,
    /// JSON, arrays and an enumeration, a foreign key, a table without rows, a table with more rows than
    /// fit in a block, and a table in another schema. Also an index, a view, a trigger and a sequence.
    /// </summary>
    private const string SeedScript = """
        CREATE TYPE mood AS ENUM ('sad', 'ok', 'happy');
        CREATE TABLE customers (
          id serial PRIMARY KEY,
          name text NOT NULL,
          note text,
          balance numeric(12,4) NOT NULL,
          created timestamptz NOT NULL,
          active boolean NOT NULL,
          details jsonb,
          tags text[] NOT NULL DEFAULT '{}',
          feeling mood,
          token uuid
        );
        INSERT INTO customers (name, note, balance, created, active, details, tags, feeling, token) VALUES
          ('Zoë Müller', NULL, 12.3400, '2026-12-30 08:15:00.123456+00', true, '{"a": [1, 2, {"b": null}]}', '{"x","y z"}', 'happy', '6f1c2a34-0000-4000-8000-000000000001'),
          ('東京 😀', E'two\nlines; a ''quote'', a "double" one, a \\ and a tab\t. \\N', -0.0001, '1999-01-01 00:00:00+09', false, NULL, '{}', NULL, NULL),
          ('', '', 99999999.9999, '2038-01-19 03:14:08+00', true, '"text"', '{"a,b","c\"d",NULL}', 'sad', NULL);
        CREATE TABLE orders (
          id bigserial PRIMARY KEY,
          customer_id integer NOT NULL REFERENCES customers (id),
          total double precision NOT NULL
        );
        INSERT INTO orders (customer_id, total) VALUES (1, 10.5), (1, 0), (2, 1e10);
        CREATE INDEX orders_by_customer ON orders (customer_id, total DESC);
        CREATE TABLE files (id integer PRIMARY KEY, data bytea NOT NULL);
        INSERT INTO files VALUES (1, '\x00ff27225c0a0d1a80fe'), (2, ''), (3, decode(repeat('00c3285c', 100000), 'hex'));
        CREATE TABLE empty_table (id integer PRIMARY KEY, label varchar(10));
        CREATE TABLE numbers (id integer PRIMARY KEY, text_value text NOT NULL);
        INSERT INTO numbers SELECT n, md5('row' || n) FROM generate_series(1, 20000) n;
        CREATE SCHEMA sales;
        CREATE TABLE sales."Mixed Case" (id integer PRIMARY KEY, "a column" text);
        INSERT INTO sales."Mixed Case" VALUES (1, 'one'), (2, NULL);
        CREATE VIEW customer_totals AS
          SELECT c.id, c.name, COALESCE(SUM(o.total), 0) AS total FROM customers c LEFT JOIN orders o ON o.customer_id = c.id GROUP BY c.id, c.name;
        CREATE TABLE audit (id serial PRIMARY KEY, order_id bigint NOT NULL);
        CREATE FUNCTION note_order() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN INSERT INTO audit (order_id) VALUES (NEW.id); RETURN NEW; END $$;
        CREATE TRIGGER orders_audit AFTER INSERT ON orders FOR EACH ROW EXECUTE FUNCTION note_order();
        CREATE SEQUENCE ticket START 100 INCREMENT 7;
        SELECT nextval('ticket'), nextval('ticket');
        """;

    /// <summary>
    /// What is compared between the database and its restored copy
    /// </summary>
    private static readonly string[] CompareQueries =
    [
        "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_schema IN ('public', 'sales') ORDER BY 1, 2",
        "SELECT table_schema, table_name, column_name, data_type, udt_name, is_nullable, COALESCE(column_default, '-') FROM information_schema.columns WHERE table_schema IN ('public', 'sales') ORDER BY 1, 2, ordinal_position",
        "SELECT schemaname, tablename, indexname, indexdef FROM pg_indexes WHERE schemaname IN ('public', 'sales') ORDER BY 1, 2, 3",
        "SELECT conrelid::regclass::text, conname, pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace IN ('public'::regnamespace, 'sales'::regnamespace) ORDER BY 1, 2",
        "SELECT tgrelid::regclass::text, tgname, pg_get_triggerdef(oid) FROM pg_trigger WHERE NOT tgisinternal ORDER BY 1, 2",
        "SELECT enumlabel FROM pg_enum ORDER BY enumsortorder",
        "SELECT id, encode(convert_to(name, 'UTF8'), 'hex'), COALESCE(encode(convert_to(note, 'UTF8'), 'hex'), 'NULL'), balance, created AT TIME ZONE 'UTC', active, details, tags, feeling, token FROM customers ORDER BY id",
        "SELECT id, customer_id, total FROM orders ORDER BY id",
        "SELECT id, length(data), md5(data) FROM files ORDER BY id",
        "SELECT count(*) FROM empty_table",
        "SELECT count(*), sum(id), md5(string_agg(text_value, '' ORDER BY id)) FROM numbers",
        "SELECT id, \"a column\" FROM sales.\"Mixed Case\" ORDER BY id",
        "SELECT id, encode(convert_to(name, 'UTF8'), 'hex'), total FROM customer_totals ORDER BY id",
        "SELECT id, order_id FROM audit ORDER BY id",
        "SELECT last_value, is_called FROM ticket",
        "SELECT last_value, is_called FROM orders_id_seq",
        "SELECT last_value, is_called FROM customers_id_seq",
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
    /// Runs statements in a database with psql inside the container
    /// </summary>
    private static async Task<string> RunSqlAsync(IContainer server, string database, string sql)
    {
        var script = "/tmp/" + Guid.NewGuid().ToString("N") + ".sql";
        await server.CopyAsync(Encoding.UTF8.GetBytes(sql), script, UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead);
        var result = await server.ExecAsync(["psql", "--username=postgres", "--dbname=" + database, "--no-psqlrc", "--set=ON_ERROR_STOP=1", "--tuples-only", "--no-align", "--file=" + script]);
        Assert.That(result.ExitCode, Is.EqualTo(0), result.Stdout + result.Stderr);
        return result.Stdout;
    }

    /// <summary>
    /// The answers that describe what a database holds
    /// </summary>
    private static async Task<string> DescribeAsync(IContainer server, string database)
        => await RunSqlAsync(server, database, string.Join(";\nSELECT '--';\n", CompareQueries) + ";\n");

    private static string SourceUrl(IContainer server, string database)
        => $"{PostgreSQLOptions.Scheme}://?{PostgreSQLOptions.HostOption}={server.Hostname}&{PostgreSQLOptions.PortOption}={server.GetMappedPublicPort(PostgreSQLOptions.DefaultPort)}&{PostgreSQLOptions.DatabaseOption}={database}"
            + $"&{PostgreSQLOptions.UsernameOption}=postgres&{PostgreSQLOptions.PasswordOption}={Password}&{PostgreSQLOptions.SslModeOption}={PostgreSQLOptions.DefaultSslMode}";

    private async Task RestoreAsync(IContainer server, Dictionary<string, string?> options, string database, int version)
    {
        await RunSqlAsync(server, "postgres", $"CREATE DATABASE {database};");
        var restoreOptions = new Dictionary<string, string?>(options) { ["restore-path"] = "@" + SourceUrl(server, database), ["version"] = version.ToString() };
        using var c = new Controller("file://" + TARGETFOLDER, restoreOptions, null);
        TestUtils.AssertResults(await c.RestoreAsync(["*"]));
    }

    [TestCase(18)]
    [TestCase(19)]
    public async Task ADatabaseIsBackedUpAndRestoredAsync(int majorVersion)
    {
        RequireClient("postgresql-" + majorVersion);
        if (!await IsLinuxDockerAvailableAsync())
            Assert.Fail("Docker with Linux containers is not available");

        var server = new ContainerBuilder()
            .WithImage("postgres:" + majorVersion)
            .WithEnvironment("POSTGRES_PASSWORD", Password)
            .WithEnvironment("POSTGRES_DB", Database)
            // The image has a self-signed certificate, so the default TLS mode of the source can be used
            .WithCommand("-c", "ssl=on", "-c", "ssl_cert_file=/etc/ssl/certs/ssl-cert-snakeoil.pem", "-c", "ssl_key_file=/etc/ssl/private/ssl-cert-snakeoil.key")
            .WithPortBinding(PostgreSQLOptions.DefaultPort, true)
            // The server that sets up the database does not listen on TCP, so this waits for the real one
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "--host=127.0.0.1", "--username=postgres", "--dbname=" + Database))
            .Build();

        try
        {
            await server.StartAsync();

            await RunSqlAsync(server, Database, SeedScript);
            var expected = await DescribeAsync(server, Database);
            Assert.That(expected, Does.Contain("customer_totals"), "The database was not filled");

            var source = $"@/db|{SourceUrl(server, Database)}";
            // A source that cannot be read fails the backup with its reason, instead of a warning
            var options = TestOptions;
            options["abort-if-source-missing"] = "true";
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            await RestoreAsync(server, options, RestoreDatabase, 0);
            Assert.That(await DescribeAsync(server, RestoreDatabase), Is.EqualTo(expected));

            // A change to some tables, and a second version
            await RunSqlAsync(server, Database, "INSERT INTO orders (customer_id, total) VALUES (3, 42); UPDATE customers SET note = 'changed' WHERE id = 1; DELETE FROM numbers WHERE id > 18000; SELECT nextval('ticket');");
            var changed = await DescribeAsync(server, Database);
            Assert.That(changed, Is.Not.EqualTo(expected));

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            await RestoreAsync(server, options, SecondRestoreDatabase, 0);
            Assert.That(await DescribeAsync(server, SecondRestoreDatabase), Is.EqualTo(changed));

            // The first version still restores to what the database held then
            await RunSqlAsync(server, "postgres", $"DROP DATABASE {RestoreDatabase};");
            await RestoreAsync(server, options, RestoreDatabase, 1);
            Assert.That(await DescribeAsync(server, RestoreDatabase), Is.EqualTo(expected));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
