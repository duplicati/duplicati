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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Services.Settings;
using NUnit.Framework;
using Backup = Duplicati.Server.Database.Backup;

namespace Duplicati.UnitTest;

/// <summary>
/// A stored secret is returned as a placeholder and kept when the placeholder is sent back. It is
/// only kept for the server it was saved for: a change of the option that says where the secret is
/// sent needs the secret to be entered again, for a backup, for a new backup and for the options
/// of the server.
/// </summary>
public class SecretDestinationsTests : BasicSetupHelper
{
    private const string Placeholder = Connection.PASSWORD_PLACEHOLDER;
    private const string MailPassword = "stored-mail-value";

    private string serverDatafolder = "";

    [OneTimeSetUp]
    public void Setup()
    {
        serverDatafolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(serverDatafolder);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(serverDatafolder, true);
        }
        catch
        {
            // If there's an exception, let the OS deal with cleaning up the temp folder.
        }
    }

    private static ISetting[] Settings(params (string Name, string Value)[] settings)
        => settings.Select(x => (ISetting)new Setting { Name = x.Name, Value = x.Value, Filter = string.Empty }).ToArray();

    private async Task<Connection> CreateConnectionAsync(params (string Name, string Value)[] globalOptions)
    {
        var dbpath = Path.Combine(serverDatafolder, Path.GetRandomFileName());
        var con = await SQLiteLoader.LoadConnectionAsync().ConfigureAwait(false);
        await SQLiteLoader.OpenDatabaseAsync(con, dbpath, null).ConfigureAwait(false);
        DatabaseUpgrader.UpgradeDatabase(con, dbpath, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));

        var connection = new Connection(con, true, null, serverDatafolder, () => { });
        connection.Settings = Settings(globalOptions);
        return connection;
    }

    private Backup CreateBackup(string name, params (string Name, string Value)[] settings)
        => new Backup
        {
            ID = null,
            Name = name,
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "file:///destination",
            DBPath = Path.Combine(serverDatafolder, name + ".sqlite"),
            Sources = [Path.Combine(serverDatafolder, "source")],
            Settings = Settings(settings),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

    /// <summary>
    /// What the endpoint that saves a backup does with the settings it gets
    /// </summary>
    private static void UpdateBackup(ISetting[] serverSettings, ISetting[] stored, ISetting[] sent)
    {
        var entered = SecretDestinations.EnteredSecrets(sent);
        var storedByName = stored.ToDictionary(x => x.Name, x => x.Value);
        var updated = sent.Select(x => (ISetting)new Setting { Name = x.Name, Value = Connection.IsPasswordPlaceholder(x.Value) ? storedByName[x.Name] : x.Value, Filter = string.Empty }).ToArray();
        SecretDestinations.RequireSameForUpdatedBackup(serverSettings, stored, updated, entered);
    }

    [Test]
    [Category("Targeted")]
    [TestCase("--send-mail-password", "--send-mail-url", "smtp://mail.example.com", "smtp://evil.example.com")]
    [TestCase("--send-http-headers", "--send-http-url", "https://report.example.com/", "https://evil.example.com/")]
    [TestCase("--send-http-headers", "--send-http-form-urls", "https://report.example.com/", "https://evil.example.com/")]
    [TestCase("--send-http-headers", "--send-http-json-urls", "https://report.example.com/", "https://evil.example.com/")]
    [TestCase("--send-xmpp-password", "--send-xmpp-username", "user@chat.example.com", "user@evil.example.com")]
    public void AStoredSecretOfABackupIsNotSentToAnotherServer(string secret, string server, string storedServer, string otherServer)
    {
        var stored = Settings((secret, "stored-value"), (server, storedServer), ("--dblock-size", "50mb"));

        Assert.Multiple(() =>
        {
            // The placeholder with another server, which is what someone who does not know the secret can send
            Assert.That(() => UpdateBackup([], stored, Settings((secret, Placeholder), (server, otherServer))),
                Throws.InstanceOf<UserInformationException>().With.Message.Contains(secret));
            // The server can change when the secret is entered with it
            Assert.That(() => UpdateBackup([], stored, Settings((secret, "typed-value"), (server, otherServer))), Throws.Nothing);
            // The secret is kept for the same server, whatever else changes
            Assert.That(() => UpdateBackup([], stored, Settings((secret, Placeholder), (server, storedServer), ("--dblock-size", "100mb"))), Throws.Nothing);
            // Without the secret there is nothing to send
            Assert.That(() => UpdateBackup([], stored, Settings((server, otherServer))), Throws.Nothing);
        });
    }

    [Test]
    [Category("Targeted")]
    public void TheSecretAndTheServerCanBeInDifferentPlaces()
    {
        var serverSettings = Settings(("--send-mail-password", MailPassword), ("--send-mail-url", "smtp://mail.example.com"));

        Assert.Multiple(() =>
        {
            // A backup that sets a server of its own gets the password of the server options sent there
            Assert.That(() => UpdateBackup(serverSettings, [], Settings(("--send-mail-url", "smtp://evil.example.com"))), Throws.InstanceOf<UserInformationException>());
            Assert.That(() => SecretDestinations.RequireSameForNewBackup(serverSettings, Settings(("--send-mail-url", "smtp://evil.example.com"))), Throws.InstanceOf<UserInformationException>());

            // With a password of its own, that is the one that is sent
            Assert.That(() => UpdateBackup(serverSettings, [], Settings(("--send-mail-url", "smtp://other.example.com"), ("--send-mail-password", "typed-value"))), Throws.Nothing);
            Assert.That(() => SecretDestinations.RequireSameForNewBackup(serverSettings, Settings(("--send-mail-url", "smtp://other.example.com"), ("--send-mail-password", "its-own-value"))), Throws.Nothing);

            // A backup that changes nothing about the mail is not affected
            Assert.That(() => SecretDestinations.RequireSameForNewBackup(serverSettings, Settings(("--dblock-size", "50mb"), ("--send-mail-to", "admin@example.com"))), Throws.Nothing);
        });
    }

    [Test]
    [Category("Targeted")]
    public void WithoutAMailServerTheRecipientDecidesWhereThePasswordIsSent()
    {
        var stored = Settings(("--send-mail-password", MailPassword), ("--send-mail-to", "admin@example.com"));

        Assert.Multiple(() =>
        {
            Assert.That(() => UpdateBackup([], stored, Settings(("--send-mail-password", Placeholder), ("--send-mail-to", "admin@evil.example.com"))), Throws.InstanceOf<UserInformationException>());
            Assert.That(() => UpdateBackup([], stored, Settings(("--send-mail-password", Placeholder), ("--send-mail-to", "admin@example.com"), ("--send-mail-url", "smtp://evil.example.com"))), Throws.InstanceOf<UserInformationException>());
        });

        // With a mail server, the recipient can change freely
        var withServer = Settings(("--send-mail-password", MailPassword), ("--send-mail-to", "admin@example.com"), ("--send-mail-url", "smtp://mail.example.com"));
        Assert.That(() => UpdateBackup([], withServer, Settings(("--send-mail-password", Placeholder), ("--send-mail-to", "other@elsewhere.example.com"), ("--send-mail-url", "smtp://mail.example.com"))), Throws.Nothing);
    }

    [Test]
    [Category("Targeted")]
    public async Task TheServerOptionsDoNotSendAStoredSecretToAnotherServerAsync()
    {
        using var connection = await CreateConnectionAsync(("--send-mail-password", MailPassword), ("--send-mail-url", "smtp://mail.example.com"), ("--number-of-retries", "7")).ConfigureAwait(false);
        var service = new SettingsService(connection, null!);
        string? Stored(string name) => connection.Settings.FirstOrDefault(x => x.Name == name)?.Value;

        // The placeholder, and the password left out, both keep the stored password
        Assert.That(() => service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://evil.example.com", ["--send-mail-password"] = Placeholder, ["--number-of-retries"] = "8" }),
            Throws.InstanceOf<BadRequestException>().With.Message.Contains("--send-mail-password"));
        Assert.That(() => service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://evil.example.com" }), Throws.InstanceOf<BadRequestException>());
        Assert.That(() => service.PatchSettingMasked("--send-mail-url", "smtp://evil.example.com"), Throws.InstanceOf<BadRequestException>());
        Assert.That(() => service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = null }), Throws.InstanceOf<BadRequestException>());

        Assert.Multiple(() =>
        {
            Assert.That(Stored("--send-mail-url"), Is.EqualTo("smtp://mail.example.com"));
            Assert.That(Stored("--send-mail-password"), Is.EqualTo(MailPassword));
            Assert.That(Stored("--number-of-retries"), Is.EqualTo("7"), "a change that is refused changes nothing");
        });

        // Other options are saved as before, with the password kept
        service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://mail.example.com", ["--send-mail-password"] = Placeholder, ["--number-of-retries"] = "8" });
        Assert.That(Stored("--number-of-retries"), Is.EqualTo("8"));
        Assert.That(Stored("--send-mail-password"), Is.EqualTo(MailPassword));

        // The server can be changed with the password, and when the password is removed
        service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://new.example.com", ["--send-mail-password"] = "new-mail-value" });
        Assert.That(Stored("--send-mail-url"), Is.EqualTo("smtp://new.example.com"));
        service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://third.example.com", ["--send-mail-password"] = null });
        Assert.That(Stored("--send-mail-url"), Is.EqualTo("smtp://third.example.com"));
        Assert.That(Stored("--send-mail-password"), Is.Null);
    }

    [Test]
    [Category("Targeted")]
    public async Task TheServerOptionsDoNotSendTheSecretOfABackupToAnotherServerAsync()
    {
        using var connection = await CreateConnectionAsync(("--send-mail-url", "smtp://mail.example.com")).ConfigureAwait(false);
        connection.AddOrUpdateBackupAndSchedule(CreateBackup("with-password", ("--send-mail-password", MailPassword)), null);
        var service = new SettingsService(connection, null!);

        // Entering a password for the server does not help, as the backup uses its own
        Assert.That(() => service.PatchSettingMasked("--send-mail-url", "smtp://evil.example.com"), Throws.InstanceOf<BadRequestException>());
        Assert.That(() => service.PatchSettingsMasked(new Dictionary<string, object?> { ["--send-mail-url"] = "smtp://evil.example.com", ["--send-mail-password"] = "typed-value" }), Throws.InstanceOf<BadRequestException>());
        Assert.That(connection.Settings.Single(x => x.Name == "--send-mail-url").Value, Is.EqualTo("smtp://mail.example.com"));
    }

    [Test]
    [Category("Targeted")]
    public async Task ANewBackupDoesNotSendASecretOfTheServerOptionsToAnotherServerAsync()
    {
        using var connection = await CreateConnectionAsync(("--send-mail-password", MailPassword), ("--send-mail-url", "smtp://mail.example.com")).ConfigureAwait(false);

        Assert.That(() => connection.AddOrUpdateBackupAndSchedule(CreateBackup("saved", ("--send-mail-url", "smtp://evil.example.com")), null), Throws.InstanceOf<UserInformationException>());
        Assert.That(() => connection.RegisterTemporaryBackup(CreateBackup("temporary", ("--send-mail-url", "smtp://evil.example.com")), null), Throws.InstanceOf<UserInformationException>());
        Assert.That(connection.Backups, Is.Empty);
        Assert.That(connection.TemporaryBackups, Is.Empty);

        connection.AddOrUpdateBackupAndSchedule(CreateBackup("plain", ("--dblock-size", "50mb")), null);
        connection.AddOrUpdateBackupAndSchedule(CreateBackup("own", ("--send-mail-url", "smtp://other.example.com"), ("--send-mail-password", "its-own-value")), null);
        Assert.That(connection.Backups.Select(x => x.Name), Is.EquivalentTo(new[] { "plain", "own" }));
    }

    [Test]
    [Category("Targeted")]
    public void TheAccountOfAnAzureDestinationIsItsServer()
    {
        const string stored = "azure://container?azure-account-name=account&azure-access-sas-token=sv%3D1%26sig%3Dsecret";

        Assert.Multiple(() =>
        {
            Assert.That(QuerystringMasking.IsSameDestination(stored, "azure://other-container?azure-account-name=account"), Is.True, "the container is not the server");
            Assert.That(QuerystringMasking.IsSameDestination(stored, "azure://container?azure-account-name=evil.example.com%2F"), Is.False);
            Assert.That(QuerystringMasking.IsSameDestination("azure://container?auth-username=account", "azure://container?auth-username=other"), Is.False, "the user name is another name for the account");
            Assert.That(QuerystringMasking.IsSameDestination("azure://account@container", "azure://other@container"), Is.False, "the user name in the URL is the account as well");
            Assert.That(QuerystringMasking.IsSameDestination(stored, stored + "&azure-blob-endpoint=https%3A%2F%2Fevil.example.com"), Is.False);
            Assert.That(QuerystringMasking.IsSameDestination("webdav://host/p?auth-username=one", "webdav://host/p?auth-username=two"), Is.True, "for other backends the user name does not choose the server");

            Assert.That(() => QuerystringMasking.Unmask($"azure://container?azure-account-name=evil.example.com%2F&azure-access-sas-token={Placeholder}", [stored]),
                Throws.InstanceOf<UserInformationException>());
            Assert.That(QuerystringMasking.Unmask($"azure://container?azure-account-name=account&azure-access-sas-token={Placeholder}", [stored]), Is.EqualTo(stored));

            Assert.That(QuerystringMasking.IsDestinationOption("--auth-username", "azure://container"), Is.True);
            Assert.That(QuerystringMasking.IsDestinationOption("--auth-username", "webdav://host/p"), Is.False);
            Assert.That(QuerystringMasking.IsDestinationOption("--azure-account-name", "azure://container"), Is.True);
        });
    }

    [Test]
    [Category("Targeted")]
    public void TheAccountOfAnAzureDestinationCanBeASettingOfTheBackup()
    {
        Backup Create(params (string Name, string Value)[] settings)
        {
            var backup = CreateBackup("azure", settings);
            backup.ID = "1";
            backup.TargetURL = "azure://container";
            return backup;
        }

        var noConnectionStrings = new Dictionary<long, string>();
        Backup Previous() => Create(("--azure-account-name", "account"), ("--azure-access-sas-token", "stored-token"));

        var same = Create(("--azure-account-name", "account"), ("--azure-access-sas-token", Placeholder));
        same.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That(same.Settings.Single(x => x.Name == "--azure-access-sas-token").Value, Is.EqualTo("stored-token"));

        Assert.Multiple(() =>
        {
            Assert.That(() => Create(("--azure-account-name", "127.0.0.1:24444/"), ("--azure-access-sas-token", Placeholder)).UnmaskSensitiveInformation(Previous(), noConnectionStrings),
                Throws.InstanceOf<UserInformationException>());
            Assert.That(() => Create(("--auth-username", "127.0.0.1:24444/"), ("--azure-access-sas-token", Placeholder)).UnmaskSensitiveInformation(Create(("--auth-username", "account"), ("--azure-access-sas-token", "stored-token")), noConnectionStrings),
                Throws.InstanceOf<UserInformationException>());
            Assert.That(() => Create(("--azure-account-name", "account"), ("--azure-blob-endpoint", "https://evil.example.com"), ("--azure-access-sas-token", Placeholder)).UnmaskSensitiveInformation(Previous(), noConnectionStrings),
                Throws.InstanceOf<UserInformationException>());
        });
    }

    [Test]
    [Category("Targeted")]
    [TestCase("127.0.0.1:24444/")]
    [TestCase("evil.example.com/")]
    [TestCase("account.evil.example.com#")]
    [TestCase("ab")]
    [TestCase("")]
    public void AnAzureAccountNameThatIsNotANameIsRefused(string accountName)
    {
        var options = new Dictionary<string, string?> { ["azure-account-name"] = accountName, ["azure-access-sas-token"] = "sv=1&sig=secret" };
        Assert.That(() => new Duplicati.Library.Backend.AzureBlob.AzureBlobBackend("azure://container", options).Dispose(), Throws.InstanceOf<UserInformationException>().Or.InstanceOf<ArgumentException>());
    }

    [Test]
    [Category("Targeted")]
    public void AnAzureAccountNameIsAccepted()
    {
        var options = new Dictionary<string, string?> { ["azure-account-name"] = "Account123", ["azure-access-sas-token"] = "sv=1&sig=secret" };
        Assert.That(() => new Duplicati.Library.Backend.AzureBlob.AzureBlobBackend("azure://container", options).Dispose(), Throws.Nothing);
    }
}
