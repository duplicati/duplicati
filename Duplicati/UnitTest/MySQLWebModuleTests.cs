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
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.MySQL;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for the checks of a MySQL or MariaDB database, with what is read from the server given by the test
/// </summary>
[TestFixture]
[Category("MySQL")]
public class MySQLWebModuleTests
{
    private const string Url = "mysql://?mysql-host=db.example.com&mysql-port=3307&mysql-database=app&mysql-username=backup&mysql-password=s3cret";

    /// <summary>A database a backup of works, unless the test says otherwise</summary>
    private sealed class Database : MySQLWebModule.IDatabase
    {
        public MySQLClientTools.ServerInfo Server = new("8.4.3", 3221225473, true);
        public MySQLClientTools.ClientProgram? Dump = new("/usr/bin/mysqldump", false, "mysqldump  Ver 8.4.3");
        public string[] Tables = ["a", "b"];
        public string[] Views = ["v"];
        public string[] Generated = [];
        public string[] Grants = ["GRANT USAGE ON *.* TO `backup`@`%`", "GRANT SELECT, SHOW VIEW, EXECUTE, EVENT, TRIGGER ON `app`.* TO `backup`@`%`"];
        public string? ConnectionError;
        public string? ProbeError;
        public string? DumpError;
        public readonly List<string> Asked = [];

        private Task<T> Answer<T>(string question, T answer, string? error = null)
        {
            Asked.Add(question);
            return error == null ? Task.FromResult(answer) : Task.FromException<T>(new UserInformationException(error, "MySQLToolFailed"));
        }

        public Task<MySQLClientTools.ServerInfo> ReadServerInfoAsync(CancellationToken cancellationToken) => Answer("server", Server, ConnectionError);
        public Task<IReadOnlyList<string>> ListTablesAsync(bool views, CancellationToken cancellationToken) => Answer<IReadOnlyList<string>>("tables", views ? Views : Tables);
        public Task<IReadOnlyList<string>> ListTablesWithGeneratedColumnsAsync(CancellationToken cancellationToken) => Answer<IReadOnlyList<string>>("generated", Generated);
        public Task<IReadOnlyList<string>> ReadGrantsAsync(CancellationToken cancellationToken) => Answer<IReadOnlyList<string>>("grants", Grants);
        public Task ProbeTablesAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken) => Answer("probe", tables, ProbeError);
        public Task<MySQLClientTools.ClientProgram> LocateDumpAsync(bool preferMariaDB, CancellationToken cancellationToken) => Answer("locate", Dump!, Dump == null ? "mysqldump was not found" : null);
        public Task DumpDefinitionsAsync(MySQLClientTools.ClientProgram dump, IReadOnlyList<string> views, CancellationToken cancellationToken) => Answer("dump", views, DumpError);
    }

    private static Task<IDictionary<string, string?>> RunAsync(Database database, params (string Key, string Value)[] options)
        => new MySQLWebModule(_ => database).Execute(options.ToDictionary(x => x.Key, x => (string?)x.Value), CancellationToken.None);

    private static async Task<Dictionary<string, PostgreSQLWebModule.PermissionStatus>> ChecksAsync(Database database, string url = Url, params (string Key, string Value)[] options)
    {
        var result = await RunAsync(database, [("operation", "CheckPermissions"), ("url", url), .. options]);
        return JsonSerializer.Deserialize<List<PostgreSQLWebModule.PermissionStatus>>(result["permissions"]!)!.ToDictionary(x => x.Name);
    }

    [Test]
    public void TheModuleIsRegisteredForTheSchemeOfTheSource()
        => Assert.That(Duplicati.Library.Backend.WebModules.BuiltInWebModules.Single(x => x.Key == MySQLOptions.Scheme), Is.InstanceOf<MySQLWebModule>());

    [Test]
    public async Task ADatabaseTheUserCanBackUpPassesEveryCheck()
    {
        var checks = await ChecksAsync(new Database());

        Assert.That(checks.Keys, Is.EqualTo(new[] { "connection", "tls", "serverVersion", "dumpProgram", "tableAccess", "definitions", "hiddenTables", "triggers", "routines", "superuser" }));
        Assert.That(checks.Values.Where(x => !x.Enabled).Select(x => x.Name), Is.Empty);
        Assert.That(checks.Values.Any(x => x.RequiredForRestore), Is.False);
        Assert.That(checks["connection"].Description, Does.Contain("app").And.Contain("db.example.com:3307").And.Contain("backup").And.Not.Contain("s3cret"));
    }

    [Test]
    public async Task WhatStopsABackupFailsARequiredCheckWithTheReason()
    {
        var checks = await ChecksAsync(new Database
        {
            Server = new("5.7.44", 0, false),
            // The client writes the statement that failed before the error
            ProbeError = "mysql failed with exit code 1: --------------\nSELECT * FROM `b` LIMIT 0\n--------------\n\nERROR 1142 (42000) at line 2: SELECT command denied for table 'b'",
            DumpError = "SHOW VIEW command denied",
        });

        Assert.That(checks.Values.Where(x => x.RequiredForBackup && !x.Enabled).Select(x => x.Name), Is.EqualTo(new[] { "tls", "serverVersion", "tableAccess", "definitions" }));
        Assert.That(checks["serverVersion"].Description, Does.Contain("5.7.44"));
        Assert.That(checks["tableAccess"].Description, Does.Contain("table 'b'").And.Not.Contain("---"));
        Assert.That(checks["definitions"].Description, Does.Contain("SHOW VIEW command denied"));
    }

    [Test]
    public async Task AConnectionWithoutTlsIsOnlyReportedWhenTlsIsTurnedOff()
    {
        var database = new Database { Server = new("8.4.3", 0, false) };
        var url = Url + "&mysql-sslmode=disabled";

        var reported = (await ChecksAsync(database, url))["tls"];
        Assert.That((reported.Enabled, reported.RequiredForBackup), Is.EqualTo((false, false)));
        var required = (await ChecksAsync(database, url, ("require-encryption", "true")))["tls"];
        Assert.That((required.Enabled, required.RequiredForBackup), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task TheDumpProgramIsCheckedAgainstTheServer()
    {
        var mariaDB = new MySQLClientTools.ClientProgram("/usr/bin/mariadb-dump", true, "mariadb-dump from 11.8.6-MariaDB");

        var other = (await ChecksAsync(new Database { Dump = mariaDB }))["dumpProgram"];
        Assert.That((other.Enabled, other.RequiredForBackup), Is.EqualTo((false, false)));

        // The backup refuses these, as the rows could not be restored
        var refused = (await ChecksAsync(new Database { Dump = mariaDB, Generated = ["orders"] }))["dumpProgram"];
        Assert.That((refused.Enabled, refused.RequiredForBackup), Is.EqualTo((false, true)));
        Assert.That(refused.Description, Does.Contain("orders"));

        var fits = (await ChecksAsync(new Database { Dump = mariaDB, Generated = ["orders"], Server = new("11.8.6-MariaDB", 0, true) }))["dumpProgram"];
        Assert.That(fits.Enabled, Is.True);

        var missing = await ChecksAsync(new Database { Dump = null });
        Assert.That((missing["dumpProgram"].Enabled, missing["dumpProgram"].RequiredForBackup), Is.EqualTo((false, true)));
        Assert.That(missing.Keys, Has.No.Member("definitions"));
    }

    [Test]
    public async Task WhatMayBeHiddenAndAnAdministratorAreReportedWithoutFailing()
    {
        var limited = await ChecksAsync(new Database { Grants = ["GRANT USAGE ON *.* TO `backup`@`%`", "GRANT SELECT ON `app`.`a` TO `backup`@`%`"] });
        Assert.That(limited.Values.Where(x => !x.Enabled).Select(x => x.Name), Is.EqualTo(new[] { "hiddenTables", "triggers", "routines" }));
        Assert.That(limited.Values.Any(x => !x.Enabled && x.RequiredForBackup), Is.False);

        var administrator = await ChecksAsync(new Database { Grants = ["GRANT ALL PRIVILEGES ON *.* TO `root`@`%` WITH GRANT OPTION"] });
        Assert.That(administrator.Values.Where(x => !x.Enabled).Select(x => x.Name), Is.EqualTo(new[] { "superuser" }));
    }

    [TestCase("GRANT ALL PRIVILEGES ON *.* TO `root`@`%`", true)]
    [TestCase("GRANT SELECT, INSERT, SUPER, CREATE ROLE ON *.* TO `root`@`%` WITH GRANT OPTION", true)]
    [TestCase("GRANT ALL PRIVILEGES ON `app`.* TO `backup`@`%`", false)]
    [TestCase("GRANT SELECT, EVENT ON *.* TO `backup`@`%`", false)]
    [TestCase("GRANT `role`@`%` TO `backup`@`%`", false)]
    public void AnAdministratorIsFoundInTheGrants(string grant, bool expected)
        => Assert.That(MySQLSourceProvider.GrantsEverything(grant), Is.EqualTo(expected));

    [TestCase("GRANT SELECT, CREATE ON `app`.* TO `u`@`%`", true)]
    [TestCase("GRANT CREATE VIEW, CREATE ROUTINE ON `app`.* TO `u`@`%`", false)]
    [TestCase("GRANT CREATE ON `other`.* TO `u`@`%`", false)]
    public void APrivilegeIsFoundByItsWholeName(string grant, bool expected)
        => Assert.That(MySQLSourceProvider.GrantsPrivilege(grant, "app", "CREATE"), Is.EqualTo(expected));

    [Test]
    public async Task ARestoreTargetIsCheckedForWhatARestoreNeeds()
    {
        var database = new Database();
        var checks = await ChecksAsync(database, Url, ("purpose", "restore"));

        Assert.That(checks.Keys, Is.EqualTo(new[] { "connection", "tls", "serverVersion", "createObjects", "existingTables" }));
        Assert.That(checks.Values.Any(x => x.RequiredForBackup), Is.False);
        Assert.That(checks.Values.Where(x => x.RequiredForRestore).Select(x => x.Name), Is.EqualTo(new[] { "connection", "tls", "serverVersion" }));
        Assert.That(checks["createObjects"].Enabled, Is.False);
        Assert.That(checks["existingTables"].Enabled, Is.False);
        Assert.That(checks["existingTables"].Description, Does.Contain("3 "), "The two tables and the view");
        Assert.That(database.Asked, Has.No.Member("probe").And.No.Member("dump"));

        var empty = await ChecksAsync(new Database { Tables = [], Views = [], Grants = ["GRANT ALL PRIVILEGES ON `app`.* TO `u`@`%`"] }, Url, ("purpose", "restore"));
        Assert.That(empty.Values.All(x => x.Enabled), Is.True);
    }

    [Test]
    public async Task TheCountsAreTheTablesAndTheSizeTheServerReports()
    {
        using var counts = JsonDocument.Parse((await RunAsync(new Database(), ("operation", "CountItems"), ("url", Url)))["counts"]!);
        Assert.That(counts.RootElement.GetProperty("tables").GetProperty("total").GetInt64(), Is.EqualTo(2));
        Assert.That(counts.RootElement.GetProperty("database").GetProperty("sizeBytes").GetInt64(), Is.EqualTo(3221225473));
    }

    [Test]
    public void AConnectionThatFailsIsReportedWithWhatTheClientWrote()
    {
        var database = new Database { ConnectionError = "Access denied for user 'backup'" };
        var ex = Assert.ThrowsAsync<UserInformationException>(() => RunAsync(database, ("operation", "CheckPermissions"), ("url", Url)));
        Assert.That(ex!.Message, Does.Contain("Access denied"));
    }

    [Test]
    public void AnythingButADatabaseUrlAndAKnownOperationIsRefused()
    {
        var database = new Database();
        Assert.ThrowsAsync<UserInformationException>(() => RunAsync(database, ("operation", "CountItems")));
        Assert.ThrowsAsync<UserInformationException>(() => RunAsync(database, ("operation", "CountItems"), ("url", "postgresql://?mysql-host=h&mysql-database=d&mysql-username=u")));
        Assert.ThrowsAsync<UserInformationException>(() => RunAsync(database, ("operation", "DropEverything"), ("url", Url)));
        Assert.That(database.Asked, Is.Empty);
    }
}
