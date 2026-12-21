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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that an AuthID is only sent to, and a backup only saved with, an OAuth server
/// that the server was started with.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("RemoteControl")]
public class OAuthServerAllowListTests
{
    private const string BuiltIn = "https://oauth-service.duplicati.com/refresh";
    private const string BuiltInOld = "https://duplicati-oauth-handler.appspot.com/refresh";
    private const string Other = "https://evil.example.com/refresh";

    private string _tempDataFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-oauth-allowlist-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDataFolder);

        var databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbConnection = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(dbConnection, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(dbConnection, true, null, _tempDataFolder, () => { });

        // Start as a program that was not given a list
        OAuthServerAllowList.ResetRestriction();
    }

    [TearDown]
    public void TearDown()
    {
        // The list is shared by the process
        OAuthServerAllowList.ResetRestriction();

        _connection?.Dispose();
        try
        {
            if (Directory.Exists(_tempDataFolder))
                Directory.Delete(_tempDataFolder, true);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    private static Backup MakeBackup(string targetUrl, params (string Name, string Value)[] settings)
        => new()
        {
            Name = "test",
            TargetURL = targetUrl,
            Sources = ["/source"],
            Settings = Array.ConvertAll(settings, x => (ISetting)new Setting { Name = x.Name, Value = x.Value, Filter = "" }),
            Filters = [],
            Tags = []
        };

    [TestCase("https://example.com/refresh", "https://example.com:443")]
    [TestCase("HTTPS://Example.COM:443/other?a=b", "https://example.com:443")]
    [TestCase("https://user:pw@example.com/", "https://example.com:443")]
    [TestCase("http://localhost:8080/refresh", "http://localhost:8080")]
    [TestCase("http://[::1]:8080/refresh", "http://[::1]:8080")]
    [TestCase("javascript:alert(1)", null)]
    [TestCase("ftp://example.com/", null)]
    [TestCase("//example.com/", null)]
    [TestCase("example.com", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void ServerKeyIsSchemeHostAndPort(string? url, string? expected)
        => Assert.AreEqual(expected, OAuthServerAllowList.GetServerKey(url));

    [Test]
    public void OnlyBuiltInServersAreAllowedUntilTheListIsSet()
    {
        // A program that never reads the option must not accept other servers
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltIn));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltInOld));
        Assert.IsFalse(OAuthServerAllowList.IsAllowed(Other));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?oauth-url={Uri.EscapeDataString(Other)}"));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInOptions(new Dictionary<string, string?> { ["--oauth-url"] = Other }));
        Assert.IsNotEmpty(OAuthServerAllowList.AllowedServers);
    }

    [Test]
    public void TheOptionOfACommandLineToolAddsServersAndIsRemoved()
    {
        var options = new Dictionary<string, string?>
        {
            [OAuthServerAllowList.OAUTH_ALLOWED_SERVERS_OPTION] = Other,
            ["oauth-url"] = Other
        };

        OAuthServerAllowList.RestrictFromOptions(options);

        Assert.IsTrue(OAuthServerAllowList.IsAllowed(Other));
        Assert.IsFalse(options.ContainsKey(OAuthServerAllowList.OAUTH_ALLOWED_SERVERS_OPTION), "The option is not passed on to the backend");
        Assert.IsTrue(options.ContainsKey("oauth-url"));

        OAuthServerAllowList.RestrictFromOptions(new Dictionary<string, string?>());
        Assert.IsFalse(OAuthServerAllowList.IsAllowed(Other), "Without the option only the built-in servers are allowed");
    }

    [Test]
    public void OnlyBuiltInServersAreAllowedWithoutTheOption()
    {
        OAuthServerAllowList.Restrict(null);

        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltIn));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltInOld));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed("https://oauth-service.duplicati.com/"), "The path is not part of the match");
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(null), "No server means the built-in one");
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(""), "No server means the built-in one");

        Assert.IsFalse(OAuthServerAllowList.IsAllowed(Other));
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("http://oauth-service.duplicati.com/refresh"), "The scheme is part of the match");
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("https://oauth-service.duplicati.com:8443/refresh"), "The port is part of the match");
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("https://oauth-service.duplicati.com.evil.example.com/refresh"));
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("https://oauth-service.duplicati.com@evil.example.com/refresh"));
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("not a url"));

        var ex = Assert.Throws<UserInformationException>(() => OAuthServerAllowList.RequireAllowed(Other))!;
        Assert.AreEqual("OAuthServerNotAllowed", ex.HelpID);
        StringAssert.Contains(OAuthServerAllowList.OAUTH_ALLOWED_SERVERS_OPTION, ex.Message);
    }

    [Test]
    public void TheOptionAddsServers()
    {
        OAuthServerAllowList.Restrict("https://evil.example.com/refresh, http://localhost:8080;https://third.example.com");

        Assert.IsTrue(OAuthServerAllowList.IsAllowed(Other));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed("http://localhost:8080/refresh"));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed("https://third.example.com/refresh"));
        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltIn), "The built-in servers stay allowed");
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("https://fourth.example.com/refresh"));
    }

    [TestCase("evil.example.com")]
    [TestCase("javascript:alert(1)")]
    [TestCase("https://ok.example.com,ftp://example.com")]
    public void AnEntryThatIsNotAnHttpUrlIsRefused(string value)
    {
        var ex = Assert.Throws<UserInformationException>(() => OAuthServerAllowList.Restrict(value))!;
        Assert.AreEqual("InvalidOAuthAllowedServer", ex.HelpID);
        Assert.IsFalse(OAuthServerAllowList.IsAllowed("https://ok.example.com/"), "A refused list is not applied in part");
    }

    [Test]
    public void TheServerIsFoundInUrlsAndOptions()
    {
        OAuthServerAllowList.Restrict(null);
        var escaped = Uri.EscapeDataString(Other);

        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?authid=abc&oauth-url={escaped}"));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?OAuth-URL={escaped}"));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?--oauth-url={escaped}"));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?oauth-url={Uri.EscapeDataString(BuiltIn)}&oauth-url={escaped}"), "Every value is checked");
        Assert.IsNull(OAuthServerAllowList.FindDisallowedInUrl($"googledrive://folder?oauth-url={Uri.EscapeDataString(BuiltIn)}"));
        Assert.IsNull(OAuthServerAllowList.FindDisallowedInUrl("googledrive://folder?authid=abc"));
        Assert.IsNull(OAuthServerAllowList.FindDisallowedInUrl("file:///folder"));
        Assert.Throws<UserInformationException>(() => OAuthServerAllowList.RequireAllowedInUrl($"box://folder?oauth-url={escaped}"));

        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInOptions(new Dictionary<string, string?> { ["--oauth-url"] = Other }));
        Assert.AreEqual(Other, OAuthServerAllowList.FindDisallowedInOptions(new Dictionary<string, string?> { ["oauth-url"] = Other }));
        Assert.IsNull(OAuthServerAllowList.FindDisallowedInOptions(new Dictionary<string, string?> { ["--oauth-url"] = BuiltIn, ["--other-url"] = Other }));
    }

    [Test]
    public void TheListIsPassedToAStartedProcess()
    {
        var environment = new Dictionary<string, string?>();
        OAuthServerAllowList.CopyToEnvironment(environment);
        Assert.AreEqual(1, environment.Count, "The list is passed on even when it only holds the built-in servers");

        OAuthServerAllowList.Restrict("https://own.example.com/refresh");
        OAuthServerAllowList.CopyToEnvironment(environment);
        Assert.AreEqual(1, environment.Count);

        OAuthServerAllowList.ResetRestriction();
        foreach (var (key, value) in environment)
            Environment.SetEnvironmentVariable(key, value);
        try
        {
            OAuthServerAllowList.ApplyFromEnvironment();
            Assert.IsTrue(OAuthServerAllowList.IsAllowed("https://own.example.com/refresh"));
            Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltIn));
            Assert.IsFalse(OAuthServerAllowList.IsAllowed(Other));
            foreach (var key in environment.Keys)
                Assert.IsNull(Environment.GetEnvironmentVariable(key), "The list does not reach the programs the process starts");
        }
        finally
        {
            foreach (var key in environment.Keys)
                Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Test]
    public void AStartedProcessWithoutAListOnlyUsesTheBuiltInServers()
    {
        // The list of the process that reads the environment is replaced, not kept
        OAuthServerAllowList.Restrict(Other);

        OAuthServerAllowList.ApplyFromEnvironment();

        Assert.IsTrue(OAuthServerAllowList.IsAllowed(BuiltIn));
        Assert.IsFalse(OAuthServerAllowList.IsAllowed(Other));
    }

    /// <summary>
    /// Answers every request as the OAuth server, and counts them
    /// </summary>
    private sealed class TokenHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"token\",\"expires\":3600}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Test]
    public void TheAuthIdIsNotSentToAServerThatIsNotAllowed()
    {
        OAuthServerAllowList.Restrict(null);
        var handler = new TokenHandler();
        var client = new OAuthHelperHttpClient("secret-authid", "googledrive", Other, new HttpClient(handler));

        var ex = Assert.ThrowsAsync<UserInformationException>(() => client.GetAccessTokenAsync(CancellationToken.None))!;
        Assert.AreEqual("OAuthServerNotAllowed", ex.HelpID);
        Assert.AreEqual(0, handler.Requests, "No request must be made");
    }

    [Test]
    public async Task TheAuthIdIsSentToAnAllowedServer()
    {
        OAuthServerAllowList.Restrict(Other);
        var handler = new TokenHandler();
        var client = new OAuthHelperHttpClient("secret-authid", "googledrive", Other, new HttpClient(handler));

        Assert.AreEqual("token", await client.GetAccessTokenAsync(CancellationToken.None));
        Assert.AreEqual(1, handler.Requests);
    }

    [Test]
    public void ABackupWithAServerThatIsNotAllowedIsNotSaved()
    {
        OAuthServerAllowList.Restrict(null);
        var escaped = Uri.EscapeDataString(Other);

        var inUrl = MakeBackup($"googledrive://folder?authid=abc&oauth-url={escaped}");
        StringAssert.Contains(Other, _connection.ValidateBackup(inUrl, null) ?? "");
        Assert.Throws<UserInformationException>(() => _connection.AddOrUpdateBackupAndSchedule(inUrl, null));

        var inSettings = MakeBackup("googledrive://folder?authid=abc", ("--oauth-url", Other), ("--no-encryption", "true"));
        StringAssert.Contains(Other, _connection.ValidateBackup(inSettings, null) ?? "");
        Assert.Throws<UserInformationException>(() => _connection.AddOrUpdateBackupAndSchedule(inSettings, null));

        var inSource = MakeBackup("file:///target", ("--no-encryption", "true"));
        inSource.Sources = [$"@/mount|googledrive://folder?authid=abc&oauth-url={escaped}"];
        Assert.Throws<UserInformationException>(() => _connection.AddOrUpdateBackupAndSchedule(inSource, null));

        Assert.IsEmpty(_connection.Backups);
    }

    [Test]
    public void ABackupWithAnAllowedServerIsSaved()
    {
        OAuthServerAllowList.Restrict(Other);

        var backup = MakeBackup($"googledrive://folder?authid=abc&oauth-url={Uri.EscapeDataString(Other)}", ("--oauth-url", BuiltIn), ("--no-encryption", "true"));
        Assert.IsNull(_connection.ValidateBackup(backup, null));
        _connection.AddOrUpdateBackupAndSchedule(backup, null);

        Assert.AreEqual(1, _connection.Backups.Length);
    }

    [Test]
    public void TheDefaultOptionsDoNotTakeAServerThatIsNotAllowed()
    {
        // Stored while the server was started with the server in the list
        OAuthServerAllowList.Restrict(Other);
        _connection.Settings = [new Setting { Name = "--oauth-url", Value = Other, Filter = "" }];

        OAuthServerAllowList.Restrict(null);

        // Another option can still be changed while the stored server stays
        _connection.Settings =
        [
            new Setting { Name = "--oauth-url", Value = Other, Filter = "" },
            new Setting { Name = "--dblock-size", Value = "100mb", Filter = "" }
        ];
        Assert.AreEqual(2, _connection.Settings.Length);

        Assert.Throws<UserInformationException>(() => _connection.Settings = [new Setting { Name = "--oauth-url", Value = "https://another.example.com/refresh", Filter = "" }]);
        Assert.AreEqual(2, _connection.Settings.Length, "The refused options are not stored");

        _connection.Settings = [new Setting { Name = "--oauth-url", Value = BuiltIn, Filter = "" }];
        Assert.AreEqual(1, _connection.Settings.Length);
    }

    [Test]
    public void AConnectionStringWithAServerThatIsNotAllowedIsNotSaved()
    {
        OAuthServerAllowList.Restrict(null);

        Assert.Throws<UserInformationException>(() => _connection.AddConnectionString(new ConnectionString
        {
            Name = "test",
            Description = "",
            BaseUrl = $"googledrive://folder?authid=abc&oauth-url={Uri.EscapeDataString(Other)}"
        }));
        Assert.IsEmpty(_connection.GetConnectionStrings());
    }
}
