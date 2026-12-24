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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The values of an option that takes a list are often written with a space after the separator.
/// The space was kept as a part of the value, which then matched nothing.
/// </summary>
public class OptionListSpacesTests : BasicSetupHelper
{
    private async Task<Connection> CreateConnectionAsync()
    {
        var dbpath = Path.Combine(DATAFOLDER, "server.sqlite");
        var con = await SQLiteLoader.LoadConnectionAsync().ConfigureAwait(false);
        await SQLiteLoader.OpenDatabaseAsync(con, dbpath, null).ConfigureAwait(false);
        DatabaseUpgrader.UpgradeDatabase(con, dbpath, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
        return new Connection(con, true, null, DATAFOLDER, () => { });
    }

    [Test]
    [Category("Targeted")]
    [TestCase("runscript,sendmail")]
    [TestCase("runscript, sendmail")]
    [TestCase(" RunScript ,, sendmail, ")]
    public void ModuleNamesAreReadWithoutSpaces(string value)
    {
        var options = new Options(new Dictionary<string, string?> { ["enable-module"] = value, ["disable-module"] = value });
        Assert.That(options.EnableModules, Is.EqualTo(new[] { "runscript", "sendmail" }));
        Assert.That(options.DisableModules, Is.EqualTo(new[] { "runscript", "sendmail" }));
    }

    [Test]
    [Category("Targeted")]
    public void UnlimitedInARetentionPolicyIsReadWithSpaces()
    {
        var policy = Options.ParseRetentionPolicy("7D : U, 3M:1D, U : 1W");
        Assert.That(policy, Has.Count.EqualTo(3));
        Assert.That(policy[0].IsKeepAllVersions(), Is.True);
        Assert.That(policy[2].IsUnlimtedTimeframe(), Is.True);
    }

    [Test]
    [Category("Targeted")]
    public async Task TheServerOnlyDisablesTheConsolePasswordModuleAsync()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var backup = new Backup { ID = "1", Name = "test", TargetURL = "file://" + TARGETFOLDER, DBPath = DBFILE, Sources = [DATAFOLDER], Settings = [], Filters = [] };
        var options = Runner.ApplyOptions(connection, backup, new Dictionary<string, string?>
        {
            ["enable-module"] = "custom-one, console-password-input, custom-two",
            ["disable-module"] = "sendmail, runscript"
        }, false, out _);

        var parsed = new Options(options);
        Assert.That(parsed.EnableModules, Is.EqualTo(new[] { "custom-one", "custom-two" }));
        Assert.That(parsed.DisableModules, Is.EqualTo(new[] { "sendmail", "runscript", "console-password-input" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheServerListsAreReadWithoutSpacesAsync()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        connection.ApplicationSettings.SetAllowedHostnames("one.example.com; two.example.com");
        var settings = await WebServerLoader.TryRunServerAsync(new Dictionary<string, string?>
        {
            [WebServerLoader.OPTION_WEBSERVICE_CORS_ORIGINS] = "https://one.example.com; https://two.example.com",
            [WebServerLoader.OPTION_WEBSERVICE_SPAPATHS] = "/one; /two"
        }, connection, Task.FromResult).ConfigureAwait(false);

        Assert.That(settings.AllowedHostnames, Is.EqualTo(new[] { "one.example.com", "two.example.com" }));
        Assert.That(settings.CorsOrigins, Is.EqualTo(new[] { "https://one.example.com", "https://two.example.com" }));
        Assert.That(settings.SPAPaths, Is.EqualTo(new[] { "/one", "/two" }));
    }
}
