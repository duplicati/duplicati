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
using Duplicati.Library.Backend.Duplicati;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Services.Settings;
using NUnit.Framework;
using Backup = Duplicati.Server.Database.Backup;

namespace Duplicati.UnitTest;

/// <summary>
/// The global options of the server apply to every backup and can hold secrets, such as a
/// passphrase or the password of a mail server. The client only gets a placeholder for them,
/// and a command line that is exported without passwords does not carry them.
/// </summary>
public class GlobalPasswordOptionMaskingTests : BasicSetupHelper
{
    private const string PASSPHRASE = "global-passphrase-value";
    private const string MAIL_PASSWORD = "global-mail-value";
    private const string API_KEY = "storage-api-key-value";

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

    private async Task<Connection> CreateConnectionAsync()
    {
        var dbpath = Path.Combine(serverDatafolder, Path.GetRandomFileName());
        var con = await SQLiteLoader.LoadConnectionAsync().ConfigureAwait(false);
        await SQLiteLoader.OpenDatabaseAsync(con, dbpath, null).ConfigureAwait(false);
        DatabaseUpgrader.UpgradeDatabase(con, dbpath, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));

        var connection = new Connection(con, true, null, serverDatafolder, () => { });
        connection.ApplicationSettings.RemoteControlStorageApiId = "storage-api-id";
        connection.ApplicationSettings.RemoteControlStorageApiKey = API_KEY;
        connection.ApplicationSettings.RemoteControlStorageEndpointUrl = "https://storage.example.com/";
        connection.Settings =
        [
            new Setting { Name = "--passphrase", Value = PASSPHRASE },
            new Setting { Name = "--send-mail-password", Value = MAIL_PASSWORD },
            new Setting { Name = "--auth-password", Value = "" },
            new Setting { Name = "--number-of-retries", Value = "7" }
        ];
        return connection;
    }

    private static Dictionary<string, string?> StoredGlobalOptions(Connection connection)
        => connection.Settings.ToDictionary(x => x.Name, x => x.Value);

    [Test]
    public async Task TheSettingsDoNotShowTheSecretsOfGlobalOptions()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var service = new SettingsService(connection, null!);

        var masked = service.GetSettingsMasked();
        Assert.That(masked["--passphrase"], Is.EqualTo(Connection.PASSWORD_PLACEHOLDER));
        Assert.That(masked["--send-mail-password"], Is.EqualTo(Connection.PASSWORD_PLACEHOLDER));
        Assert.That(masked["--number-of-retries"], Is.EqualTo("7"));
        // There is nothing to hide in an empty value, and nothing to restore when it is saved
        Assert.That(masked["--auth-password"], Is.Empty);

        Assert.That(service.GetSettingMasked("--PassPhrase"), Is.EqualTo(Connection.PASSWORD_PLACEHOLDER));
        Assert.That(service.GetSettingMasked("--number-of-retries"), Is.EqualTo("7"));

        // The stored options are left as they are
        Assert.That(StoredGlobalOptions(connection)["--passphrase"], Is.EqualTo(PASSPHRASE));
    }

    [Test]
    public async Task SavingAMaskedGlobalOptionKeepsTheStoredSecret()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var service = new SettingsService(connection, null!);

        // The client sends every global option back, with the ones it did not change still masked
        service.PatchSettingsMasked(new Dictionary<string, object?>
        {
            ["--passphrase"] = Connection.PASSWORD_PLACEHOLDER,
            ["--send-mail-password"] = "new-mail-value",
            ["--number-of-retries"] = "8"
        });

        var stored = StoredGlobalOptions(connection);
        Assert.That(stored["--passphrase"], Is.EqualTo(PASSPHRASE));
        Assert.That(stored["--send-mail-password"], Is.EqualTo("new-mail-value"));
        Assert.That(stored["--number-of-retries"], Is.EqualTo("8"));

        service.PatchSettingMasked("--passphrase", Connection.PASSWORD_PLACEHOLDER);
        Assert.That(StoredGlobalOptions(connection)["--passphrase"], Is.EqualTo(PASSPHRASE));

        service.PatchSettingMasked("--passphrase", "new-passphrase-value");
        Assert.That(StoredGlobalOptions(connection)["--passphrase"], Is.EqualTo("new-passphrase-value"));
    }

    [Test]
    public async Task AMaskedGlobalOptionWithoutAStoredSecretIsRejected()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var service = new SettingsService(connection, null!);

        Assert.Throws<BadRequestException>(() => service.PatchSettingsMasked(new Dictionary<string, object?>
        {
            ["--number-of-retries"] = "8",
            ["--ftp-password"] = Connection.PASSWORD_PLACEHOLDER
        }));
        Assert.Throws<BadRequestException>(() => service.PatchSettingMasked("--ftp-password", Connection.PASSWORD_PLACEHOLDER));

        // Nothing is saved from the request that was rejected
        var stored = StoredGlobalOptions(connection);
        Assert.That(stored.ContainsKey("--ftp-password"), Is.False);
        Assert.That(stored["--number-of-retries"], Is.EqualTo("7"));
    }

    private Backup CreateBackup()
        => new Backup
        {
            ID = "1",
            Name = "Export test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            // The storage credentials are not stored in the url; the server adds them when the options are applied
            TargetURL = $"{DuplicatiBackend.PROTOCOL}://",
            DBPath = Path.Combine(serverDatafolder, "export-test.sqlite"),
            Sources = [Path.Combine(serverDatafolder, "source")],
            Settings = [new Setting { Name = "dblock-size", Value = "1mb" }],
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

    [Test]
    public async Task ACommandLineExportedWithoutPasswordsHasNoGlobalSecrets()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, CreateBackup());

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, false),
            string.Join("\n", Runner.GetCommandLineParts(connection, task, false))
        ];

        foreach (var export in exports)
        {
            Assert.That(export, Does.Not.Contain(PASSPHRASE));
            Assert.That(export, Does.Not.Contain(MAIL_PASSWORD));
            Assert.That(export, Does.Not.Contain(API_KEY));
            Assert.That(export, Does.Not.Contain("--passphrase"));
            Assert.That(export, Does.Not.Contain("--send-mail-password"));
            Assert.That(export, Does.Not.Contain(DuplicatiBackend.AUTH_API_KEY_OPTION));

            // The options without a secret are still exported
            Assert.That(export, Does.Contain("--number-of-retries="));
            Assert.That(export, Does.Contain("--dblock-size="));
        }
    }

    [Test]
    public async Task ACommandLineExportedWithoutPasswordsHasNoStorageCredentialsForAdditionalTargets()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);

        var backup = CreateBackup();
        backup.TargetURL = $"file://{Path.Combine(serverDatafolder, "primary")}";
        backup.AdditionalTargetURLs =
        [
            new TargetUrlEntry { TargetUrl = $"{DuplicatiBackend.PROTOCOL}://", Mode = "inline" }
        ];

        // When the backup runs, the storage credentials are merged into the additional target,
        // so the export would carry them if it mapped the additional targets the same way
        var runOptions = new Dictionary<string, string?>();
        Runner.ApplyAdditionalTargetUrls(connection, backup, runOptions);
        Assert.That(runOptions["remote-sync-json-config"], Does.Contain(API_KEY));

        // The export endpoints remove the secrets of the backup before building the command line
        backup.RemoveSensitiveInformation();
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup);

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, false),
            string.Join("\n", Runner.GetCommandLineParts(connection, task, false))
        ];

        foreach (var export in exports)
        {
            Assert.That(export, Does.Not.Contain(API_KEY));
            Assert.That(export, Does.Not.Contain(DuplicatiBackend.AUTH_API_KEY_OPTION));
            Assert.That(export, Does.Not.Contain("remote-sync-json-config"));

            // The options without a secret are still exported
            Assert.That(export, Does.Contain("--dblock-size="));
        }
    }

    [Test]
    public async Task ACommandLineExportedWithPasswordsHasTheGlobalSecrets()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, CreateBackup());

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, true),
            string.Join("\n", Runner.GetCommandLineParts(connection, task, true))
        ];

        foreach (var export in exports)
        {
            Assert.That(export, Does.Contain(PASSPHRASE));
            Assert.That(export, Does.Contain(MAIL_PASSWORD));
            Assert.That(export, Does.Contain(API_KEY));
        }
    }
}
