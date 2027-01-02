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

    /// <summary>
    /// The address a report is sent to is not a secret, but it can hold a user name and a password
    /// </summary>
    [Test]
    public async Task AnExportWithoutPasswordsHasNoPasswordsInReportAddresses()
    {
        const string httpPassword = "http-report-password-value";
        const string secondHttpPassword = "second-http-password-value";
        const string mailPassword = "mail-url-password-value";
        const string statusPassword = "status-url-password-value";
        const string bareMailPassword = "bare-mail-password-value";

        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        connection.Settings = connection.Settings.Concat(
        [
            new Setting { Name = "--send-http-url", Value = $"https://reporter:{httpPassword}@report.example.com/hook;https://other:{secondHttpPassword}@second.example.com/hook?id=7" },
            new Setting { Name = "--http-report-status-url", Value = $"https://status:{statusPassword}@status.example.com/a, https://plain.example.com/b" }
        ]).ToArray();

        Backup CreateWithAddresses()
        {
            var backup = CreateBackup();
            backup.Settings =
            [
                new Setting { Name = "dblock-size", Value = "1mb" },
                new Setting { Name = "--send-mail-url", Value = $"smtps://mailuser:{mailPassword}@mail.example.com:465;mailuser:{bareMailPassword}@fallback.example.com" },
                new Setting { Name = "--send-http-json-urls", Value = $"https://reporter:{httpPassword}@json.example.com/hook" }
            ];
            return backup;
        }

        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, CreateWithAddresses());
        var sanitized = CreateWithAddresses();
        sanitized.RemoveSensitiveInformation();

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, false),
            string.Join("\n", Runner.GetCommandLineParts(connection, task, false)),
            string.Join("\n", sanitized.Settings.Select(x => $"{x.Name}={x.Value}"))
        ];

        foreach (var export in exports)
        {
            foreach (var secret in new[] { httpPassword, secondHttpPassword, mailPassword, statusPassword, bareMailPassword })
                Assert.That(export, Does.Not.Contain(secret));

            // The addresses are still exported
            Assert.That(export, Does.Contain("mailuser@mail.example.com:465"));
            Assert.That(export, Does.Contain("mailuser@fallback.example.com"));
            Assert.That(export, Does.Contain("reporter@json.example.com/hook"));
        }

        // The options of the server are a part of the command line only
        foreach (var export in exports.Take(2))
        {
            Assert.That(export, Does.Contain("reporter@report.example.com/hook;https://other@second.example.com/hook?id=7"));
            Assert.That(export, Does.Contain("status@status.example.com/a"));
            Assert.That(export, Does.Contain("https://plain.example.com/b"));
        }

        // With passwords, the addresses are exported as they are stored
        Assert.That(Runner.GetCommandLine(connection, task, true), Does.Contain(httpPassword).And.Contain(mailPassword).And.Contain(statusPassword));
    }

    [Test]
    public void OnlyTheSecretsAreRemovedFromAReportAddress()
    {
        var names = Connection.PasswordFieldNames;
        Assert.Multiple(() =>
        {
            Assert.That(QuerystringMasking.RemoveFromUrlOption("--send-http-url", "https://user:secret@host.example.com/path?a=b", names), Is.EqualTo("https://user@host.example.com/path?a=b"));
            Assert.That(QuerystringMasking.RemoveFromUrlOption("send-http-form-urls", "https://host.example.com/a;https://u:secret@host.example.com/b", names), Is.EqualTo("https://host.example.com/a;https://u@host.example.com/b"));
            Assert.That(QuerystringMasking.RemoveFromUrlOption("--send-http-url", "https://host.example.com/path?token=kept", names), Is.EqualTo("https://host.example.com/path?token=kept"), "a value without a password is not changed");
            Assert.That(QuerystringMasking.RemoveFromUrlOption("--send-mail-url", "smtp://host.example.com:25", names), Is.EqualTo("smtp://host.example.com:25"));
            Assert.That(QuerystringMasking.RemoveFromUrlOption("--send-mail-url", "", names), Is.Empty);
            Assert.That(QuerystringMasking.RemoveFromUrlOption("--send-mail-to", "a:b@example.com", names), Is.EqualTo("a:b@example.com"), "other options are left as they are");
        });
    }

    private const string URL_PASSWORD = "url-user-password-value";
    private const string URL_QUERY_PASSWORD = "url-query-password-value";
    private const string TARGET_OPTION_PASSWORD = "target-option-password-value";
    private const string TARGET_LIST_PASSWORD = "target-list-password-value";

    /// <summary>
    /// A backup with additional destinations that hold a secret in each place one can be:
    /// the storage credentials the server adds, the url, an option and a list of further options
    /// </summary>
    private Backup CreateBackupWithAdditionalTargets()
    {
        var backup = CreateBackup();
        backup.TargetURL = $"file://{Path.Combine(serverDatafolder, "primary")}";
        backup.AdditionalTargetURLs =
        [
            new TargetUrlEntry { TargetUrl = $"{DuplicatiBackend.PROTOCOL}://", Mode = "inline" },
            new TargetUrlEntry
            {
                TargetUrl = $"ftp://ftpuser:{URL_PASSWORD}@ftp.example.com/folder?auth-password={URL_QUERY_PASSWORD}&ftp-passive=true",
                Mode = "inline",
                Options = new Dictionary<string, object>
                {
                    ["auth-password"] = TARGET_OPTION_PASSWORD,
                    ["dst-options"] = new List<object> { $"--passphrase={TARGET_LIST_PASSWORD}", "--number-of-retries=3" },
                    ["retry"] = "5"
                }
            }
        ];
        return backup;
    }

    /// <summary>
    /// Reads the configuration of the additional destinations from exported arguments
    /// </summary>
    private static System.Text.Json.JsonElement ExportedRemoteSyncConfig(string[] parts)
    {
        var prefix = $"--{Runner.REMOTE_SYNC_JSON_CONFIG_OPTION}=";
        var part = parts.Single(x => x.StartsWith(prefix, StringComparison.Ordinal));
        return System.Text.Json.JsonDocument.Parse(part[prefix.Length..]).RootElement.Clone();
    }

    private static readonly string[] AdditionalTargetSecrets = [API_KEY, URL_PASSWORD, URL_QUERY_PASSWORD, TARGET_OPTION_PASSWORD, TARGET_LIST_PASSWORD];

    [Test]
    public async Task ACommandLineExportedWithoutPasswordsHasTheAdditionalTargetsWithoutSecrets([Values] bool callerRemovesSecrets)
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);

        var backup = CreateBackupWithAdditionalTargets();

        // The export endpoints remove the secrets of the backup before building the command line,
        // but the export does not rely on it
        if (callerRemovesSecrets)
            backup.RemoveSensitiveInformation();
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup);

        var parts = Runner.GetCommandLineParts(connection, task, false);
        string[] exports =
        [
            Runner.GetCommandLine(connection, task, false),
            string.Join("\n", parts)
        ];

        foreach (var export in exports)
        {
            foreach (var secret in AdditionalTargetSecrets)
                Assert.That(export, Does.Not.Contain(secret));
            Assert.That(export, Does.Not.Contain(DuplicatiBackend.AUTH_API_KEY_OPTION));
            Assert.That(export, Does.Not.Contain("auth-password"));
            Assert.That(export, Does.Not.Contain("passphrase"));

            // The additional destinations and what is not a secret are exported
            Assert.That(export, Does.Contain($"--{Runner.REMOTE_SYNC_JSON_CONFIG_OPTION}="));
            Assert.That(export, Does.Contain("ftp.example.com"));
            Assert.That(export, Does.Contain("--number-of-retries=3"));
            Assert.That(export, Does.Contain("--dblock-size="));
        }

        var destinations = ExportedRemoteSyncConfig(parts).GetProperty("destinations").EnumerateArray().ToList();
        Assert.That(destinations, Has.Count.EqualTo(2));
        Assert.That(destinations[0].GetProperty("url").GetString(), Does.StartWith($"{DuplicatiBackend.PROTOCOL}://"));
        Assert.That(destinations[1].GetProperty("url").GetString(), Is.EqualTo("ftp://ftpuser@ftp.example.com/folder?ftp-passive=true"));
        Assert.That(destinations[1].GetProperty("retry").GetString(), Is.EqualTo("5"));
        Assert.That(destinations[1].GetProperty("dst-options").EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "--number-of-retries=3" }));
    }

    [Test]
    public async Task ACommandLineExportedWithPasswordsHasTheAdditionalTargetsAsTheBackupRunsThem()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);
        var backup = CreateBackupWithAdditionalTargets();
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup);

        var runOptions = new Dictionary<string, string?>();
        Runner.ApplyAdditionalTargetUrls(connection, backup, runOptions);

        var parts = Runner.GetCommandLineParts(connection, task, true);
        Assert.That(parts, Does.Contain($"--{Runner.REMOTE_SYNC_JSON_CONFIG_OPTION}={runOptions[Runner.REMOTE_SYNC_JSON_CONFIG_OPTION]}"));

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, true),
            string.Join("\n", parts)
        ];

        foreach (var export in exports)
            foreach (var secret in AdditionalTargetSecrets)
                Assert.That(export, Does.Contain(secret));
    }

    [Test]
    public async Task ACommandLineExportedWithoutPasswordsLeavesOutAnAdditionalTargetConfigurationThatCannotBeRead()
    {
        using var connection = await CreateConnectionAsync().ConfigureAwait(false);

        // Without additional destinations, a configuration that the user wrote as an option is used as it is
        var backup = CreateBackup();
        backup.Settings =
        [
            new Setting { Name = "dblock-size", Value = "1mb" },
            new Setting { Name = Runner.REMOTE_SYNC_JSON_CONFIG_OPTION, Value = $"{{\"destinations\": [{{\"url\": \"ftp://ftpuser:{URL_PASSWORD}@ftp.example.com/\"" }
        ];
        var task = Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup);

        string[] exports =
        [
            Runner.GetCommandLine(connection, task, false),
            string.Join("\n", Runner.GetCommandLineParts(connection, task, false))
        ];

        foreach (var export in exports)
        {
            Assert.That(export, Does.Not.Contain(URL_PASSWORD));
            Assert.That(export, Does.Not.Contain(Runner.REMOTE_SYNC_JSON_CONFIG_OPTION));
            Assert.That(export, Does.Contain("--dblock-size="));
        }

        // With passwords the option is exported as the user wrote it
        Assert.That(Runner.GetCommandLine(connection, task, true), Does.Contain(URL_PASSWORD));
    }

    [Test]
    public void SecretsAreRemovedFromAnAdditionalTargetConfigurationWhereverTheyAre()
    {
        var config = $$"""
            {
              // A configuration the user wrote
              "auth-password": "{{TARGET_OPTION_PASSWORD}}",
              "destinations": [
                { "url": "ftp://ftpuser:{{URL_PASSWORD}}@ftp.example.com/?auth-password={{URL_QUERY_PASSWORD}}", "retry": 5, "nested": { "passphrase": "{{TARGET_LIST_PASSWORD}}", "keep": true } },
                [ "--auth-password={{TARGET_OPTION_PASSWORD}}", "--backup-url=ftp://ftpuser:{{URL_PASSWORD}}@ftp.example.com/", "--keep" ],
              ]
            }
            """;

        var cleaned = Runner.RemoveSecretsFromRemoteSyncConfig(config, Connection.PasswordFieldNames);
        Assert.That(cleaned, Is.Not.Null);
        foreach (var secret in AdditionalTargetSecrets)
            Assert.That(cleaned, Does.Not.Contain(secret));

        using var doc = System.Text.Json.JsonDocument.Parse(cleaned!);
        var destinations = doc.RootElement.GetProperty("destinations");
        Assert.That(destinations[0].GetProperty("url").GetString(), Is.EqualTo("ftp://ftpuser@ftp.example.com/"));
        Assert.That(destinations[0].GetProperty("retry").GetInt32(), Is.EqualTo(5));
        Assert.That(destinations[0].GetProperty("nested").GetProperty("keep").GetBoolean(), Is.True);
        Assert.That(destinations[1].EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "--backup-url=ftp://ftpuser@ftp.example.com/", "--keep" }));

        Assert.That(Runner.RemoveSecretsFromRemoteSyncConfig("not json", Connection.PasswordFieldNames), Is.Null);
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
