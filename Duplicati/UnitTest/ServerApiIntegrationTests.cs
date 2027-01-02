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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Common.IO;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Endpoints.V1.Backup;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;
using ServerProgram = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

[NonParallelizable]
public partial class ServerApiIntegrationTests : BasicSetupHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// The webserver of the server started by the test
    /// </summary>
    private static Duplicati.WebserverCore.DuplicatiWebserver Webserver
        => ServerProgram.DuplicatiWebserver ?? throw new InvalidOperationException("The server is not started");

    [Test]
    [Category("Integration")]
    public async Task SavingAJobWithAnEmptyTargetIsABadRequest_Async()
    {
        const string passphrase = "integration-passphrase";
        var name = $"Missing target backup {Guid.NewGuid():N}";

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, passphrase, name).ConfigureAwait(false);

            var body = new { Backup = new { Name = name, TargetURL = "", Sources = new[] { this.DATAFOLDER }, Settings = new[] { new { Name = "passphrase", Value = passphrase } } } };
            var response = await httpClient.PutAsJsonAsync($"/api/v1/backup/{backupId}", body, JsonOptions).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), content);
            Assert.That(content, Does.Contain("Missing a target"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerBackupLifecycle_Async()
    {
        var backupPassphrase = "integration-passphrase";
        var backupName = $"API integration backup {Guid.NewGuid():N}";
        var importRestoreFolder = Path.Combine(BASEFOLDER, "restored-from-import");
        Directory.CreateDirectory(importRestoreFolder);

        var sampleFilePath = Path.Combine(this.DATAFOLDER, "sample.txt");
        var expectedContents = $"Sample content {Guid.NewGuid():N}";
        File.WriteAllText(sampleFilePath, expectedContents);

        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                var backupId = await CreateBackupAsync(httpClient, backupPassphrase, backupName).ConfigureAwait(false);
                var listedBackup = await AssertBackupListedAsync(httpClient, backupId, backupName).ConfigureAwait(false);
                var expectedTargetUrl = BuildFileBackendUrl(this.TARGETFOLDER);
                Assert.That(listedBackup.TargetURL, Is.EqualTo(expectedTargetUrl), "Backup list should report the configured target");

                var runTask = await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
                Assert.That(runTask.ID, Is.GreaterThan(0), "Running the backup should return a task identifier");

                await DirectoryDeleteSafeAsync(this.RESTOREFOLDER).ConfigureAwait(false);
                Directory.CreateDirectory(this.RESTOREFOLDER);
                await RestoreAndVerifyAsync(httpClient, backupId, backupPassphrase, this.RESTOREFOLDER, expectedContents).ConfigureAwait(false);

                var exportBytes = await ExportConfigurationAsync(httpClient, backupId).ConfigureAwait(false);
                Assert.That(exportBytes.Length, Is.GreaterThan(0), "Export configuration should produce a payload");
                var importedBackupId = await ImportConfigurationAsync(httpClient, exportBytes).ConfigureAwait(false);
                Assert.That(importedBackupId, Is.Not.Empty.And.Not.EqualTo(backupId), "Import should register a distinct backup");

                var backupsAfterImport = await GetBackupsAsync(httpClient).ConfigureAwait(false);
                Assert.That(backupsAfterImport.Select(entry => entry.Backup.ID), Does.Contain(backupId), "Original backup should remain listed after import");
                Assert.That(backupsAfterImport.Select(entry => entry.Backup.ID), Does.Contain(importedBackupId), "Imported backup should be listed");

                await DirectoryDeleteSafeAsync(importRestoreFolder).ConfigureAwait(false);
                Directory.CreateDirectory(importRestoreFolder);
                await RestoreAndVerifyAsync(httpClient, importedBackupId, backupPassphrase, importRestoreFolder, expectedContents).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            SafeDeleteDirectory(importRestoreFolder);
        }
    }

    /// <summary>
    /// A link in a folder listing keeps its own path, and its target is reported in symlinkTarget
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task AListedLinkReportsItsTargetSeparately_Async()
    {
        var folder = Path.Combine(this.DATAFOLDER, "links");
        var target = Path.Combine(folder, "target");
        var link = Path.Combine(folder, "link");
        Directory.CreateDirectory(Path.Combine(target, "sub"));
        MakeFolderLink(link, target);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var nodes = await ListFolderAsync(httpClient, Util.AppendDirSeparator(folder)).ConfigureAwait(false);
            var node = nodes.Single(x => x.GetProperty("text").GetString() == "link");

            Assert.That(node.GetProperty("symlink").GetBoolean(), Is.True);
            Assert.That(node.GetProperty("id").GetString(), Is.EqualTo(Util.AppendDirSeparator(link)));
            Assert.That(node.TryGetProperty("symlinkTarget", out var symlinkTarget) ? symlinkTarget.GetString() : null,
                Is.Not.Null.And.EqualTo(target).Or.EqualTo(Util.AppendDirSeparator(target)));
            Assert.That(node.GetProperty("resolvedpath").ValueKind, Is.EqualTo(JsonValueKind.Null),
                "The path of the link must not be replaced by its target");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Below a special folder, resolvedpath is the path of each entry, also for a link, and the
    /// link target is reported in symlinkTarget. The home folder is only read, not changed.
    /// A Windows profile has compatibility junctions such as Application Data
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ALinkBelowTheHomeFolderKeepsItsOwnResolvedPath_Async()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home) || !Directory.EnumerateFileSystemEntries(home).Any(x => new FileInfo(x).LinkTarget != null))
            Assert.Ignore("The home folder holds no link");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var nodes = await ListFolderAsync(httpClient, "%HOME%" + Path.DirectorySeparatorChar).ConfigureAwait(false);
            var links = nodes.Where(x => x.GetProperty("symlink").GetBoolean()).ToList();
            Assert.That(links, Is.Not.Empty);

            foreach (var node in links)
            {
                var name = node.GetProperty("text").GetString()!;
                var resolved = node.GetProperty("resolvedpath").GetString();
                Assert.That(resolved?.TrimEnd(Path.DirectorySeparatorChar), Is.EqualTo(Path.Combine(home, name)),
                    $"The resolved path of {name} must be its own path");
                Assert.That(node.TryGetProperty("symlinkTarget", out var symlinkTarget) ? symlinkTarget.GetString() : null,
                    Is.Not.Null.And.Not.Empty, $"The target of {name} must be reported");
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists a folder with the filesystem endpoint, including the hidden entries
    /// </summary>
    /// <param name="httpClient">The authenticated client</param>
    /// <param name="path">The folder to list</param>
    /// <returns>The listed nodes</returns>
    private static async Task<List<JsonElement>> ListFolderAsync(HttpClient httpClient, string path)
    {
        var response = await httpClient.PostAsJsonAsync("/api/v1/filesystem?onlyFolders=true&showHidden=true", new { path }, JsonOptions).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateArray().Select(x => x.Clone()).ToList();
    }

    /// <summary>
    /// Makes a link to a folder: a junction on Windows, which needs no privilege, and a symbolic link elsewhere
    /// </summary>
    /// <param name="path">The path of the link</param>
    /// <param name="target">The folder the link points to</param>
    private static void MakeFolderLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }

        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.That(p.ExitCode, Is.EqualTo(0), p.StandardError.ReadToEnd());
    }

    [Test]
    [Category("Integration")]
    public async Task ImportSupportsProvidingPassphraseOverride_Async()
    {
        var backupPassphrase = "integration-passphrase";

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase).ConfigureAwait(false);
            var exportBytes = await ExportConfigurationAsync(httpClient, backupId, exportPasswords: false).ConfigureAwait(false);
            Assert.That(exportBytes.Length, Is.GreaterThan(0), "Export configuration should produce a payload");

            var importRequest = new ImportBackupInputDto(
                Convert.ToBase64String(exportBytes),
                cmdline: false,
                import_metadata: true,
                direct: true,
                temporary: false,
                passphrase: null,
                replace_settings: new Dictionary<string, string>() { { "settings.passphrase", backupPassphrase } }
            );

            var response = await httpClient.PostAsJsonAsync("/api/v1/backups/import", importRequest, JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<ImportBackupOutputDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Import response was empty");

            Assert.That(result.Id, Is.Not.Null.And.Not.Empty, "Import should return a backup ID");

            var importedBackup = await AssertBackupListedAsync(httpClient, result.Id!).ConfigureAwait(false);
            Assert.That(importedBackup.IsUnencryptedOrPassphraseStored, Is.True, "Imported backup should be ready to run without prompting for a passphrase");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A temporary backup, as made for a direct restore, is listed with its passwords masked
    /// until it is deleted, so a client can offer to return to it
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TemporaryBackupsAreListedUntilDeleted_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.TemporaryBackupListExtension));

            var permanentId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            var secret = $"secret{Guid.NewGuid():N}";
            var request = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = "Direct restore draft",
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER) + "?auth-password=" + secret,
                }
            };
            var created = await httpClient.PostAsJsonAsync("/api/v1/backups?temporary=true", request, JsonOptions).ConfigureAwait(false);
            created.EnsureSuccessStatusCode();
            var temporaryId = (await created.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                ?? throw new InvalidOperationException("Temporary backup creation did not return an ID");

            var listed = await httpClient.GetFromJsonAsync<TemporaryBackupDto[]>("/api/v1/backups/temporary", JsonOptions).ConfigureAwait(false);
            Assert.That(listed!.Select(x => x.ID), Does.Contain(temporaryId).And.Not.Contain(permanentId));
            var entry = listed!.Single(x => x.ID == temporaryId);
            Assert.That(entry.Name, Is.EqualTo("Direct restore draft"));
            Assert.That(entry.TargetURL, Does.StartWith("file://").And.Contain("auth-password=").And.Not.Contain(secret));

            var deleted = await httpClient.DeleteAsync($"/api/v1/backup/{temporaryId}").ConfigureAwait(false);
            deleted.EnsureSuccessStatusCode();
            var deleteTask = await deleted.Content.ReadFromJsonAsync<DeleteBackupOutputDto>(JsonOptions).ConfigureAwait(false);
            await WaitForTaskCompletionAsync(httpClient, deleteTask?.ID ?? throw new InvalidOperationException("Delete did not start a task")).ConfigureAwait(false);

            listed = await httpClient.GetFromJsonAsync<TemporaryBackupDto[]>("/api/v1/backups/temporary", JsonOptions).ConfigureAwait(false);
            Assert.That(listed!.Select(x => x.ID), Does.Not.Contain(temporaryId));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The response to creating a job says whether the job is temporary,
    /// both for a new job and for the copy of a saved job.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheCreatedJobIsReportedAsTemporaryOnlyWhenItIs_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<CreateBackupDto> ReadAsync(HttpResponseMessage response)
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The response was empty");
            }

            BackupAndScheduleInputDto NewJob() => new()
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = $"Temporary flag {Guid.NewGuid():N}",
                    Description = "Integration test backup",
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[] { new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = "integration-passphrase" } },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };

            Directory.CreateDirectory(this.TARGETFOLDER);
            var permanent = await ReadAsync(await httpClient.PostAsJsonAsync("/api/v1/backups", NewJob(), JsonOptions).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(permanent.Temporary, Is.False, "A saved job is not temporary");

            var temporary = await ReadAsync(await httpClient.PostAsJsonAsync("/api/v1/backups?temporary=true", NewJob(), JsonOptions).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(temporary.Temporary, Is.True, "A job created with temporary=true is temporary");

            var copy = await ReadAsync(await httpClient.PostAsync($"/api/v1/backup/{permanent.ID}/copytotemp", null).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(copy.Temporary, Is.True, "The copy of a saved job is temporary");

            var listed = await httpClient.GetFromJsonAsync<TemporaryBackupDto[]>("/api/v1/backups/temporary", JsonOptions).ConfigureAwait(false);
            Assert.That(listed!.Select(x => x.ID), Does.Contain(temporary.ID).And.Contain(copy.ID).And.Not.Contain(permanent.ID));

            foreach (var id in new[] { temporary.ID, copy.ID })
            {
                var deleted = await httpClient.DeleteAsync($"/api/v1/backup/{id}").ConfigureAwait(false);
                deleted.EnsureSuccessStatusCode();
                var deleteTask = await deleted.Content.ReadFromJsonAsync<DeleteBackupOutputDto>(JsonOptions).ConfigureAwait(false);
                await WaitForTaskCompletionAsync(httpClient, deleteTask?.ID ?? throw new InvalidOperationException("Delete did not start a task")).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task ImportExpandsEnvironmentVariablesWhenAsked_Async(bool expand)
    {
        var variable = "DUPLICATI_TEST_IMPORT_" + Guid.NewGuid().ToString("N");
        var value = Path.Combine(BASEFOLDER, "expanded");
        var token = $"%{variable}%";
        var undefined = "%DUPLICATI_TEST_UNDEFINED_VARIABLE%";
        string Expected(string template) => expand ? template.Replace(token, value) : template;

        Environment.SetEnvironmentVariable(variable, value);
        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

                // A template made by editing an exported configuration
                var config = System.Text.Json.Nodes.JsonNode.Parse(await ExportConfigurationAsync(httpClient, backupId).ConfigureAwait(false))!;
                var backup = config["Backup"]!;
                var name = $"Template {token}";
                var description = $"Made for {token} on {undefined}";
                var targetUrl = $"file://{token}{Path.DirectorySeparatorChar}target";
                var source = $"{token}{Path.DirectorySeparatorChar}data{Path.DirectorySeparatorChar}";
                var scriptPath = $"{token}{Path.DirectorySeparatorChar}before.cmd";
                var filter = $"{token}{Path.DirectorySeparatorChar}skip{Path.DirectorySeparatorChar}";
                backup["Name"] = name;
                backup["Description"] = description;
                backup["TargetURL"] = targetUrl;
                backup["Sources"] = new System.Text.Json.Nodes.JsonArray(source, undefined);
                backup["Settings"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["Name"] = "run-script-before", ["Value"] = scriptPath, ["Filter"] = "" });
                backup["Filters"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["Order"] = 0, ["Include"] = false, ["Expression"] = filter });

                // Sent as plain JSON, the way ServerUtil and the UI send it
                var response = await httpClient.PostAsJsonAsync("/api/v1/backups/import", new
                {
                    config = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(config.ToJsonString())),
                    import_metadata = true,
                    direct = true,
                    expand_env_vars = expand
                }, JsonOptions).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<ImportBackupOutputDto>(JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Import response was empty");

                var getResponse = await httpClient.GetAsync($"/api/v1/backup/{result.Id}").ConfigureAwait(false);
                getResponse.EnsureSuccessStatusCode();
                var imported = (await getResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                                ?? throw new InvalidOperationException("Backup get response was empty")).Backup;

                Assert.That(imported.Name, Is.EqualTo(Expected(name)));
                Assert.That(imported.Description, Is.EqualTo(Expected(description)), "An undefined variable is left as it is");
                Assert.That(imported.TargetURL, Is.EqualTo(Expected(targetUrl)));
                Assert.That(imported.Sources, Is.EqualTo(new[] { Expected(source), undefined }));
                Assert.That(imported.Settings!.Single(x => x.Name == "run-script-before").Value, Is.EqualTo(Expected(scriptPath)));
                Assert.That(imported.Filters!.Single().Expression, Is.EqualTo(Expected(filter)));
            }).ConfigureAwait(false);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Test]
    [Category("Integration")]
    public async Task ExportKeepsGlobalOptionsApartAndImportDecides_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.ExportGlobalSettingsExtension));

            var globals = new Dictionary<string, string>
            {
                ["--send-mail-to"] = "global@example.com",
                ["--send-mail-password"] = "global-mail-secret",
                ["--blocksize"] = "1mb"
            };
            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", globals).ConfigureAwait(false)).EnsureSuccessStatusCode();

            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            // The export writes PascalCase names; the import response may use camelCase
            static JsonElement Property(JsonElement element, string name)
                => element.EnumerateObject().First(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

            static Dictionary<string, string?> ToDictionary(JsonElement settings)
                => settings.EnumerateArray().ToDictionary(x => Property(x, "Name").GetString()!, x => Property(x, "Value").GetString());

            // Export: the global options are in their own field, never in the backup's settings
            var withoutPasswords = await ExportConfigurationAsync(httpClient, backupId, exportPasswords: false).ConfigureAwait(false);
            using (var document = JsonDocument.Parse(withoutPasswords))
            {
                var exportedGlobals = ToDictionary(document.RootElement.GetProperty("GlobalSettings"));
                Assert.That(exportedGlobals.GetValueOrDefault("--send-mail-to"), Is.EqualTo("global@example.com"), "A global option should always be exported");
                Assert.That(exportedGlobals.GetValueOrDefault("--blocksize"), Is.EqualTo("1mb"), "A global option the backup also sets should be exported as it is");
                Assert.That(exportedGlobals.ContainsKey("--send-mail-password"), Is.False, "A global password must be removed when passwords are not exported");

                var backupSettings = ToDictionary(document.RootElement.GetProperty("Backup").GetProperty("Settings"));
                Assert.That(backupSettings.Keys.Where(x => x.StartsWith("--send-mail-", StringComparison.Ordinal)), Is.Empty, "The global options should not be mixed into the backup's settings");
            }

            var withPasswords = await ExportConfigurationAsync(httpClient, backupId, exportPasswords: true).ConfigureAwait(false);
            using (var document = JsonDocument.Parse(withPasswords))
                Assert.That(ToDictionary(document.RootElement.GetProperty("GlobalSettings")).GetValueOrDefault("--send-mail-password"), Is.EqualTo("global-mail-secret"), "A global password should be exported when passwords are exported");

            async Task<Dictionary<string, string?>> ImportedSettingsAsync(string? globalOptions)
            {
                var importedId = await ImportConfigurationAsync(httpClient, withPasswords, globalOptions).ConfigureAwait(false);
                var stored = await httpClient.GetFromJsonAsync<BackupGet.GetBackupResultDto>($"/api/v1/backup/{importedId}", JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Backup get response was empty");
                return stored.Backup.Settings!.ToDictionary(x => x.Name, x => (string?)x.Value);
            }

            async Task<Dictionary<string, string>> ServerGlobalsAsync()
                => await httpClient.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/serversettings", JsonOptions).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("Server settings response was empty");

            // Import, the default: the global options are ignored
            var ignored = await ImportedSettingsAsync(null).ConfigureAwait(false);
            Assert.That(ignored.Keys.Where(x => x.StartsWith("--send-mail-", StringComparison.Ordinal)), Is.Empty, "By default the global options should not be imported into the backup");

            // Import with merge: the options the backup does not set are added to it
            var merged = await ImportedSettingsAsync("merge").ConfigureAwait(false);
            Assert.That(merged.GetValueOrDefault("--send-mail-to"), Is.EqualTo("global@example.com"), "A merged global option should be in the backup");
            Assert.That(merged.ContainsKey("--send-mail-password"), Is.True, "A merged global password should be in the backup (the API shows it masked)");
            Assert.That(merged.ContainsKey("--blocksize"), Is.False, "A global option the backup sets itself should not be added");
            Assert.That(merged.GetValueOrDefault("blocksize"), Is.EqualTo("50kb"), "The backup's own value should win, as it does when the backup runs");

            // Import with apply: the options become global options of this server
            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string?> { ["--send-mail-to"] = "changed@example.com", ["--send-mail-password"] = null, ["--keep-time"] = "1M" }).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var applied = await ImportedSettingsAsync("apply").ConfigureAwait(false);
            Assert.That(applied.Keys.Where(x => x.StartsWith("--send-mail-", StringComparison.Ordinal)), Is.Empty, "Applied global options should not be put into the backup");
            var serverGlobals = await ServerGlobalsAsync().ConfigureAwait(false);
            Assert.That(serverGlobals.GetValueOrDefault("--send-mail-to"), Is.EqualTo("global@example.com"), "An applied option should replace the server's value");
            Assert.That(serverGlobals.ContainsKey("--send-mail-password"), Is.True, "An applied option the server did not have should be added");
            Assert.That(serverGlobals.GetValueOrDefault("--keep-time"), Is.EqualTo("1M"), "A global option that is not in the file should be kept");

            // Apply needs a direct import, and an unknown value is rejected
            foreach (var (direct, value) in new[] { (false, "apply"), (true, "everything") })
            {
                var response = await httpClient.PostAsJsonAsync("/api/v1/backups/import", new ImportBackupInputDto(
                    Convert.ToBase64String(withPasswords), cmdline: false, import_metadata: true, direct: direct, passphrase: null, temporary: false,
                    replace_settings: null, global_options: value), JsonOptions).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), $"global_options={value} with direct={direct} should be rejected");
            }

            // Not a direct import: the client gets the global options and decides itself
            var preview = await httpClient.PostAsJsonAsync("/api/v1/backups/import", new ImportBackupInputDto(
                Convert.ToBase64String(withPasswords), cmdline: false, import_metadata: true, direct: false, passphrase: null, temporary: false,
                replace_settings: null), JsonOptions).ConfigureAwait(false);
            preview.EnsureSuccessStatusCode();
            var previewData = await preview.Content.ReadFromJsonAsync<JsonElement>(JsonOptions).ConfigureAwait(false);
            var previewGlobals = Property(Property(previewData, "data"), "GlobalSettings");
            Assert.That(ToDictionary(previewGlobals).GetValueOrDefault("--send-mail-to"), Is.EqualTo("global@example.com"), "The global options should be returned to the client");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task TaskTimesAreReportedInUtc_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Directory.CreateDirectory(this.DATAFOLDER);
            File.WriteAllText(Path.Combine(this.DATAFOLDER, "utc.txt"), "utc");
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);
            var task = await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            using var state = JsonDocument.Parse(await httpClient.GetStringAsync($"/api/v1/task/{task.ID}").ConfigureAwait(false));
            string Time(string name)
                => state.RootElement.EnumerateObject().First(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).Value.GetString()!;

            // A UTC time is written with a Z; a local time is written with its offset, even on a server that runs in UTC
            Assert.That(Time("TaskStarted"), Does.EndWith("Z"), "The start time should be in UTC");
            Assert.That(Time("TaskFinished"), Does.EndWith("Z"), "The finish time should be in UTC, like the start time");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task HttpClientHelperStillCreatesClientsAfterTheServerStops_Async()
    {
        await WithAuthenticatedServerAsync(_ => Task.CompletedTask).ConfigureAwait(false);

        // Once the webserver has terminated, its service provider and client factory are disposed
        await Webserver.TerminationTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        Assert.DoesNotThrow(() => HttpClientHelper.CreateClient().Dispose(),
            "The helper must not keep using the client factory of a stopped server");
    }

    [Test]
    [Category("Integration")]
    public async Task SystemInfoReportsActiveSecretProvider_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);

            var hasActiveSecretProvider = systemInfo.TryGetProperty("activeSecretProvider", out var provider) || systemInfo.TryGetProperty("ActiveSecretProvider", out provider);
            Assert.That(hasActiveSecretProvider, Is.True, "System information should include the active secret provider field");
            Assert.That(provider.ValueKind, Is.EqualTo(JsonValueKind.Object), "The active secret provider should be reported as an object");

            Assert.That(GetStringProperty(provider, "key"), Is.EqualTo("env"), "The provider key should be the configured URL scheme");
            Assert.That(GetStringProperty(provider, "displayName"), Is.Not.Null.And.Not.Empty, "The provider display name should be populated");
            Assert.That(GetStringProperty(provider, "cachingLevel"), Is.EqualTo("InMemory"), "The caching level should reflect the server argument");
            Assert.That(GetStringProperty(provider, "pattern"), Is.EqualTo("$"), "The pattern should be the default when not configured");

            var hasIsSetSupported = provider.TryGetProperty("isSetSupported", out var isSetSupported) || provider.TryGetProperty("IsSetSupported", out isSetSupported);
            Assert.That(hasIsSetSupported && isSetSupported.ValueKind == JsonValueKind.False, Is.True, "The environment provider does not support storing secrets");

            var hasDefaultSecretProvider = systemInfo.TryGetProperty("defaultSecretProvider", out var defaultProvider) || systemInfo.TryGetProperty("DefaultSecretProvider", out defaultProvider);
            Assert.That(hasDefaultSecretProvider, Is.True, "System information should include the default secret provider field");
            Assert.That(defaultProvider.ValueKind, Is.EqualTo(JsonValueKind.Null), "No default secret provider should be reported when it is disabled");
        }, null, "127.0.0.1", ["--secret-provider=env://", "--secret-provider-cache=InMemory", "--disable-default-secret-provider=true"]).ConfigureAwait(false);
    }

    private static string? GetStringProperty(JsonElement element, string camelCaseName)
    {
        var pascalCaseName = char.ToUpperInvariant(camelCaseName[0]) + camelCaseName[1..];
        if (element.TryGetProperty(camelCaseName, out var value) || element.TryGetProperty(pascalCaseName, out value))
            return value.GetString();

        Assert.Fail($"Property {camelCaseName} was not found");
        return null;
    }

    [Test]
    [Category("Integration")]
    public async Task ServerMetadataEndpointsReturnData_Async()
    {
        var entryAssemblyLocation = Duplicati.Library.Utility.Utility.getEntryAssembly().Location;
        var installationRoot = Path.GetDirectoryName(entryAssemblyLocation) ?? ".";
        var licensesRoot = Path.Combine(installationRoot, "licenses");
        var integrationLicenseFolder = Path.Combine(licensesRoot, $"integration-{Guid.NewGuid():N}");
        var licenseTitle = Path.GetFileName(integrationLicenseFolder);
        var licensesRootAlreadyExists = Directory.Exists(licensesRoot);

        Directory.CreateDirectory(integrationLicenseFolder);
        await File.WriteAllTextAsync(Path.Combine(integrationLicenseFolder, "license.txt"), "Integration test license").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(integrationLicenseFolder, "homepage.txt"), "https://duplicati.com/integration-test").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(integrationLicenseFolder, "licensedata.json"), "{\"license\":\"integration\"}").ConfigureAwait(false);

        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);
                Assert.That(systemInfo.ValueKind, Is.EqualTo(JsonValueKind.Object), "System info should be returned as a JSON object");

                if (!systemInfo.TryGetProperty("apiVersion", out var apiVersionElement) && !systemInfo.TryGetProperty("APIVersion", out apiVersionElement))
                    Assert.Fail("System info payload did not contain an API version");
                Assert.That(apiVersionElement.GetInt32(), Is.GreaterThan(0), "API version should be a positive integer");

                if (!systemInfo.TryGetProperty("serverVersionName", out var serverVersionNameElement) && !systemInfo.TryGetProperty("ServerVersionName", out serverVersionNameElement))
                    Assert.Fail("System info payload did not contain a server version name");
                Assert.That(serverVersionNameElement.GetString(), Is.Not.Null.And.Not.Empty, "Server version name should be populated");

                Assert.That(GetStringProperty(systemInfo, "entryAssembly"), Is.EqualTo(Duplicati.Library.Utility.Utility.getEntryAssembly().GetName().Name), "System info should report the entry assembly");
                Assert.That(Path.GetFullPath(GetStringProperty(systemInfo, "installationFolder")!), Is.EqualTo(Path.GetFullPath(Util.AppendDirSeparator(installationRoot))), "System info should report the entry assembly folder as the installation folder");

                var dataFolder = GetStringProperty(systemInfo, "dataFolder");
                Assert.That(dataFolder, Is.Not.Null.And.Not.Empty, "System info should report the data folder");
                Assert.That(File.Exists(Path.Combine(dataFolder!, DataFolderManager.SERVER_DATABASE_FILENAME)), Is.True, "The reported data folder should hold the server database");

                var hasOptionsProperty = systemInfo.TryGetProperty("options", out var optionsElement) || systemInfo.TryGetProperty("Options", out optionsElement);
                Assert.That(hasOptionsProperty && optionsElement.ValueKind == JsonValueKind.Array, Is.True, "System information should include option metadata");

                var hasActiveSecretProvider = systemInfo.TryGetProperty("activeSecretProvider", out var activeSecretProviderElement) || systemInfo.TryGetProperty("ActiveSecretProvider", out activeSecretProviderElement);
                Assert.That(hasActiveSecretProvider, Is.True, "System information should include the active secret provider field");
                Assert.That(activeSecretProviderElement.ValueKind, Is.EqualTo(JsonValueKind.Null), "No secret provider should be reported when the server runs without one");

                // The default provider is the OS credential store, which is always present on Windows and macOS
                // but depends on libsecret being available on Linux
                var hasDefaultSecretProvider = systemInfo.TryGetProperty("defaultSecretProvider", out var defaultSecretProviderElement) || systemInfo.TryGetProperty("DefaultSecretProvider", out defaultSecretProviderElement);
                Assert.That(hasDefaultSecretProvider, Is.True, "System information should include the default secret provider field");
                if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                {
                    Assert.That(defaultSecretProviderElement.ValueKind, Is.EqualTo(JsonValueKind.Object), "The default secret provider should be reported on Windows and macOS");
                    Assert.That(GetStringProperty(defaultSecretProviderElement, "key"), Is.EqualTo(OperatingSystem.IsWindows() ? "wincred" : "keychain"), "The default provider should be the OS credential store");
                    Assert.That(GetStringProperty(defaultSecretProviderElement, "cachingLevel"), Is.Null, "The default provider does not resolve option secrets, so it has no caching level");
                    Assert.That(GetStringProperty(defaultSecretProviderElement, "pattern"), Is.Null, "The default provider does not resolve option secrets, so it has no pattern");
                }
                else
                {
                    Assert.That(defaultSecretProviderElement.ValueKind, Is.AnyOf(JsonValueKind.Object, JsonValueKind.Null), "The default secret provider should be an object or null");
                }

                var logPollResponse = await httpClient.GetAsync("/api/v1/logdata/poll?level=Warning&id=0&pagesize=25").ConfigureAwait(false);
                logPollResponse.EnsureSuccessStatusCode();
                var logPoll = await logPollResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions).ConfigureAwait(false);
                Assert.That(logPoll.ValueKind, Is.EqualTo(JsonValueKind.Array), "Log poll should return an array result");

                var logResponse = await httpClient.GetAsync("/api/v1/logdata/log?pagesize=25").ConfigureAwait(false);
                logResponse.EnsureSuccessStatusCode();
                var logRecords = await logResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions).ConfigureAwait(false);
                Assert.That(logRecords.ValueKind, Is.EqualTo(JsonValueKind.Array), "Log history should be returned as a JSON array");
                if (logRecords.GetArrayLength() > 0)
                {
                    var firstRecord = logRecords.EnumerateArray().First();
                    Assert.That(firstRecord.ValueKind, Is.EqualTo(JsonValueKind.Object), "Log entries should be JSON objects");
                    Assert.That(firstRecord.EnumerateObject().Any(), Is.True, "Log entry objects should expose columns");
                }

                var licenseResponse = await httpClient.GetAsync("/api/v1/licenses").ConfigureAwait(false);
                licenseResponse.EnsureSuccessStatusCode();
                var licenses = await licenseResponse.Content.ReadFromJsonAsync<LicenseDto[]>(JsonOptions).ConfigureAwait(false)
                                ?? throw new InvalidOperationException("License response was empty");
                Assert.That(licenses.Select(license => license.Title), Does.Contain(licenseTitle), "Licenses endpoint should include the integration license entry");
            }).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (Directory.Exists(integrationLicenseFolder))
                    Directory.Delete(integrationLicenseFolder, true);
            }
            catch
            {
                // Ignore cleanup errors
            }

            if (!licensesRootAlreadyExists)
            {
                try
                {
                    if (Directory.Exists(licensesRoot) && !Directory.EnumerateFileSystemEntries(licensesRoot).Any())
                        Directory.Delete(licensesRoot, true);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }
    }

    /// <summary>
    /// A folder that may not be listed, such as the compatibility junctions of a Windows profile
    /// (Everyone is denied List folder on Cookies and Application Data), is reported as forbidden,
    /// and a folder next to it is still listed
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ListingAFolderThatMayNotBeListedIsForbidden_Async()
    {
        var deniedFolder = Path.Combine(this.DATAFOLDER, "cannot-list");
        var openFolder = Path.Combine(this.DATAFOLDER, "can-list");
        Directory.CreateDirectory(Path.Combine(deniedFolder, "sub"));
        Directory.CreateDirectory(Path.Combine(openFolder, "sub"));

        DenyListing(deniedFolder, true);
        try
        {
            try
            {
                Directory.GetFileSystemEntries(deniedFolder);
                Assert.Ignore("The folder can still be listed, so the test cannot deny it (running as root?)");
            }
            catch (UnauthorizedAccessException)
            {
            }

            await WithAuthenticatedServerAsync(async httpClient =>
            {
                var denied = await httpClient.PostAsJsonAsync("/api/v1/filesystem?onlyFolders=true&showHidden=true", new { path = Util.AppendDirSeparator(deniedFolder) }, JsonOptions).ConfigureAwait(false);
                var deniedBody = await denied.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), deniedBody);
                using (var error = JsonDocument.Parse(deniedBody))
                {
                    Assert.That(error.RootElement.GetProperty("Code").GetInt32(), Is.EqualTo(403));
                    Assert.That(error.RootElement.GetProperty("Error").GetString(), Does.Contain(deniedFolder));
                }

                var open = await httpClient.PostAsJsonAsync("/api/v1/filesystem?onlyFolders=true&showHidden=true", new { path = Util.AppendDirSeparator(openFolder) }, JsonOptions).ConfigureAwait(false);
                var openBody = await open.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(open.StatusCode, Is.EqualTo(HttpStatusCode.OK), openBody);
                Assert.That(openBody, Does.Contain("\"text\":\"sub\""));
            }).ConfigureAwait(false);
        }
        finally
        {
            DenyListing(deniedFolder, false);
        }
    }

    /// <summary>
    /// Denies or allows listing a folder that the test created, for the account that runs the test
    /// </summary>
    /// <param name="folder">The folder</param>
    /// <param name="deny"><c>true</c> to deny listing the folder, <c>false</c> to allow it again</param>
    private static void DenyListing(string folder, bool deny)
    {
        if (OperatingSystem.IsWindows())
        {
            var directory = new DirectoryInfo(folder);
            var security = directory.GetAccessControl();
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.AccessControlType.Deny);
            if (deny)
                security.AddAccessRule(rule);
            else
                security.RemoveAccessRule(rule);
            directory.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(folder, deny
                ? UnixFileMode.None
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    [Category("Integration")]
    public async Task ServerBackupListMasksTargetUrl_Async()
    {
        var secret = $"secret-{Guid.NewGuid():N}";
        var backupName = $"API masking backup {Guid.NewGuid():N}";
        Directory.CreateDirectory(this.TARGETFOLDER);
        var targetUrl = BuildFileBackendUrl(this.TARGETFOLDER) + "?auth-username=user&auth-password=" + secret;

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = backupName,
                    Description = "Masking test backup",
                    TargetURL = targetUrl,
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[] { new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = "integration-passphrase" } },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };

            var response = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var created = await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false)
                          ?? throw new InvalidOperationException("Backup creation response was empty");

            var listedBackup = await AssertBackupListedAsync(httpClient, created.ID!, backupName).ConfigureAwait(false);
            Assert.That(listedBackup.TargetURL, Does.Not.Contain(secret), "Backup list should not expose the target URL password");
            Assert.That(listedBackup.TargetURL, Does.Contain(Duplicati.Server.Database.Connection.PASSWORD_PLACEHOLDER), "Backup list should mask the target URL password");
            Assert.That(listedBackup.TargetURL, Does.Contain("auth-username=user"), "Backup list should keep non-secret query parameters");

            var getResponse = await httpClient.GetAsync($"/api/v1/backup/{created.ID}").ConfigureAwait(false);
            getResponse.EnsureSuccessStatusCode();
            var single = await getResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Backup get response was empty");
            Assert.That(single.Backup.TargetURL, Is.EqualTo(listedBackup.TargetURL), "List and single-backup GET should mask the target URL the same way");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task BackupCanBeDisabledAndEnabledThroughTheApi_Async()
    {
        const string passphrase = "integration-passphrase";
        var name = $"Enabled flag backup {Guid.NewGuid():N}";

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<bool> IsEnabledAsync(string id)
            {
                var listed = await AssertBackupListedAsync(httpClient, id).ConfigureAwait(false);
                var getResponse = await httpClient.GetAsync($"/api/v1/backup/{id}").ConfigureAwait(false);
                getResponse.EnsureSuccessStatusCode();
                var single = await getResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Backup get response was empty");
                Assert.That(single.Backup.Enabled, Is.EqualTo(listed.Enabled), "List and single-backup GET should agree on the enabled flag");
                return listed.Enabled;
            }

            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.BackupEnableDisableExtension),
                "System info should advertise that backups can be enabled and disabled");

            var backupId = await CreateBackupAsync(httpClient, passphrase, name).ConfigureAwait(false);
            Assert.That(await IsEnabledAsync(backupId).ConfigureAwait(false), Is.True, "A new backup should be enabled");

            (await httpClient.PostAsync($"/api/v1/backup/{backupId}/disable", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await IsEnabledAsync(backupId).ConfigureAwait(false), Is.False, "Disabling should be reflected by the API");

            // A client that does not know about the flag must not re-enable the backup when it saves it
            var update = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = name,
                    Description = "Updated without the enabled flag",
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[] { new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = passphrase } },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };
            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{backupId}", update, JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await IsEnabledAsync(backupId).ConfigureAwait(false), Is.False, "Saving without the flag should keep the backup disabled");

            // An exported disabled backup is imported as disabled
            var exportBytes = await ExportConfigurationAsync(httpClient, backupId).ConfigureAwait(false);
            var importedId = await ImportConfigurationAsync(httpClient, exportBytes).ConfigureAwait(false);
            Assert.That(await IsEnabledAsync(importedId).ConfigureAwait(false), Is.False, "Import should keep the disabled flag");

            (await httpClient.PostAsync($"/api/v1/backup/{backupId}/enable", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await IsEnabledAsync(backupId).ConfigureAwait(false), Is.True, "Enabling should be reflected by the API");

            var missing = await httpClient.PostAsync("/api/v1/backup/999999/disable", null).ConfigureAwait(false);
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Disabling an unknown backup should return 404");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task BackupRunsAfterAnotherBackupThroughTheApi_Async()
    {
        const string passphrase = "integration-passphrase";
        var secondTarget = Path.Combine(this.TARGETFOLDER, "run-after-second");

        // Built as dictionaries, so that a missing field is left out of the JSON,
        // as with a client that does not know about the run-after fields
        object BackupBody(string jobName, Dictionary<string, object?> extra)
        {
            var backup = new Dictionary<string, object?>
            {
                ["Name"] = jobName,
                ["Description"] = "",
                ["Tags"] = Array.Empty<string>(),
                ["TargetURL"] = BuildFileBackendUrl(secondTarget),
                ["Sources"] = new[] { this.DATAFOLDER },
                ["Settings"] = new[] { new { Name = "passphrase", Value = passphrase, Filter = "" } },
                ["Filters"] = Array.Empty<object>(),
                ["Metadata"] = new Dictionary<string, string>()
            };
            foreach (var kvp in extra)
                backup[kvp.Key] = kvp.Value;
            return new { Backup = backup };
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<BackupDto> GetAsync(string id)
            {
                var listed = await AssertBackupListedAsync(httpClient, id).ConfigureAwait(false);
                var single = await httpClient.GetFromJsonAsync<BackupGet.GetBackupResultDto>($"/api/v1/backup/{id}", JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Backup get response was empty");
                Assert.That(single.Backup.RunAfterBackupID, Is.EqualTo(listed.RunAfterBackupID), "List and single-backup GET should agree on the backup to run after");
                Assert.That(single.Backup.RunAfterCondition, Is.EqualTo(listed.RunAfterCondition), "List and single-backup GET should agree on the run-after condition");
                return listed;
            }

            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.BackupRunAfterExtension),
                "System info should advertise that a backup can run after another backup");

            var firstId = await CreateBackupAsync(httpClient, passphrase, $"Run-after first {Guid.NewGuid():N}").ConfigureAwait(false);
            Assert.That((await GetAsync(firstId).ConfigureAwait(false)).RunAfterBackupID, Is.Null, "A new backup should not run after another backup");

            Directory.CreateDirectory(secondTarget);
            var secondName = $"Run-after second {Guid.NewGuid():N}";
            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", BackupBody(secondName, new() { ["RunAfterBackupID"] = firstId }), JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var secondId = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                           ?? throw new InvalidOperationException("No backup ID in the response");

            var second = await GetAsync(secondId).ConfigureAwait(false);
            Assert.That(second.RunAfterBackupID, Is.EqualTo(firstId));
            Assert.That(second.RunAfterCondition, Is.EqualTo(Duplicati.Server.Serialization.RunAfterCondition.Success), "The condition should default to a successful run");

            // A client that does not know about the fields must not remove the reference when it saves the backup
            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{secondId}", BackupBody(secondName, new()), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That((await GetAsync(secondId).ConfigureAwait(false)).RunAfterBackupID, Is.EqualTo(firstId), "Saving without the field should keep the reference");

            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{secondId}", BackupBody(secondName, new() { ["RunAfterCondition"] = "Always" }), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            second = await GetAsync(secondId).ConfigureAwait(false);
            Assert.That(second.RunAfterBackupID, Is.EqualTo(firstId), "Changing only the condition should keep the reference");
            Assert.That(second.RunAfterCondition, Is.EqualTo(Duplicati.Server.Serialization.RunAfterCondition.Always));

            // References that cannot work are rejected
            var loop = await httpClient.PutAsJsonAsync($"/api/v1/backup/{firstId}", new { Backup = new Dictionary<string, object?> { ["RunAfterBackupID"] = secondId } }, JsonOptions).ConfigureAwait(false);
            Assert.That(loop.IsSuccessStatusCode, Is.False, "Two backups that run after each other should be rejected");
            var missing = await httpClient.PutAsJsonAsync($"/api/v1/backup/{secondId}", BackupBody(secondName, new() { ["RunAfterBackupID"] = "999999" }), JsonOptions).ConfigureAwait(false);
            Assert.That(missing.IsSuccessStatusCode, Is.False, "Running after an unknown backup should be rejected");
            Assert.That((await GetAsync(secondId).ConfigureAwait(false)).RunAfterBackupID, Is.EqualTo(firstId), "A rejected save should not change the reference");

            // A backup ID has no meaning in an exported configuration
            var importedId = await ImportConfigurationAsync(httpClient, await ExportConfigurationAsync(httpClient, secondId).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That((await GetAsync(importedId).ConfigureAwait(false)).RunAfterBackupID, Is.Null, "Import should not bring a reference along");

            // Running the first backup runs the second one after it
            Assert.That((await GetAsync(secondId).ConfigureAwait(false)).Metadata?.ContainsKey("LastBackupFinished") ?? false, Is.False);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{firstId}/run").ConfigureAwait(false);

            var stopwatch = Stopwatch.StartNew();
            while (!((await GetAsync(secondId).ConfigureAwait(false)).Metadata?.ContainsKey("LastBackupFinished") ?? false))
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMinutes(2)), "The second backup should run after the first one");
                await Task.Delay(250).ConfigureAwait(false);
            }
            Assert.That((await GetAsync(importedId).ConfigureAwait(false)).Metadata?.ContainsKey("LastBackupFinished") ?? false, Is.False,
                "A backup without a reference should not run");

            // An explicit null removes the reference
            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{secondId}", BackupBody(secondName, new() { ["RunAfterBackupID"] = null }), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That((await GetAsync(secondId).ConfigureAwait(false)).RunAfterBackupID, Is.Null, "Saving a null reference should remove it");

            // Deleting a backup keeps the backups that ran after it
            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{secondId}", BackupBody(secondName, new() { ["RunAfterBackupID"] = firstId }), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            (await httpClient.DeleteAsync($"/api/v1/backup/{firstId}").ConfigureAwait(false)).EnsureSuccessStatusCode();
            stopwatch.Restart();
            while ((await GetBackupsAsync(httpClient).ConfigureAwait(false)).Any(x => x.Backup.ID == firstId))
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMinutes(2)), "The first backup should be deleted");
                await Task.Delay(250).ConfigureAwait(false);
            }
            Assert.That((await GetAsync(secondId).ConfigureAwait(false)).RunAfterBackupID, Is.Null, "Deleting a backup should remove the references to it");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task AFailedUpdateCheckIsReportedInTheStatus_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.UpdateCheckErrorExtension),
                "System info should advertise the update check error");

            async Task<(string? Finished, string? Error)> GetResultAsync()
            {
                var state = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/serverstate", JsonOptions).ConfigureAwait(false);
                string? Read(string name) => state.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                return (state.GetProperty("UpdaterState").GetString() == "Waiting" ? Read("UpdateCheckFinished") : null, Read("UpdateCheckError"));
            }

            // A client tells that the check it started has finished by the finish time changing,
            // as it can miss the checking state when the check is quick
            async Task<string?> CheckAndWaitAsync()
            {
                var before = (await GetResultAsync().ConfigureAwait(false)).Finished;
                (await httpClient.PostAsync("/api/v1/updates/check", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
                var stopwatch = Stopwatch.StartNew();
                while (true)
                {
                    var (finished, error) = await GetResultAsync().ConfigureAwait(false);
                    if (finished != null && finished != before)
                        return error;
                    Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMinutes(1)), "The update check should finish");
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }

            // The real check, pointed at a closed port so it fails without reaching the update server
            var poller = (UpdatePollThread)Webserver.Provider.GetService(typeof(UpdatePollThread))!;
            var url = $"http://127.0.0.1:{GetFreeTcpPort()}/latest.manifest";
            poller.CheckForUpdate = channel => (UpdaterManager.CheckForUpdate(channel, [url], out var error), error);

            Assert.That((await CheckAndWaitAsync().ConfigureAwait(false)), Is.Not.Empty, "A check that reached no server should say why in the status");
            Assert.That((await CheckAndWaitAsync().ConfigureAwait(false)), Is.Not.Empty, "A second failed check should be told apart from the first by its finish time");

            // A check that is done clears the error, whether or not it found an update
            poller.CheckForUpdate = _ => (null, null);
            Assert.That((await CheckAndWaitAsync().ConfigureAwait(false)), Is.Null);
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task QueueCompletionActionIsRefusedOnAnIdleServer_Async()
    {
        // Only the idle server is tested here: an accepted action would shut down the computer running the tests
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<string?> GetActionAsync()
            {
                var state = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/serverstate", JsonOptions).ConfigureAwait(false);
                return state.TryGetProperty("QueueCompletionAction", out var action) ? action.GetString() : null;
            }

            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.QueueCompletionActionExtension),
                "System info should advertise the queue completion action");
            Assert.That(await GetActionAsync().ConfigureAwait(false), Is.EqualTo("None"), "No action should be pending on a new server");

            // Which actions are supported depends on the computer and the account running the tests
            var capabilities = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/serverstate/queue-completion-action", JsonOptions).ConfigureAwait(false);
            Assert.That(capabilities.GetProperty("PendingAction").GetString(), Is.EqualTo("None"));
            Assert.That(capabilities.GetProperty("SupportedActions").EnumerateArray().Select(x => x.GetString()), Is.SubsetOf(new[] { "Shutdown", "Reboot" }),
                "The script should not be offered when none is set");

            // The script is set through the server settings, and is offered when the file exists.
            // It is never chosen here, so it never runs.
            var script = Path.Combine(this.DATAFOLDER, "post-queue-script");
            Directory.CreateDirectory(this.DATAFOLDER);
            File.WriteAllText(script, "");
            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string> { [Duplicati.Server.Database.ServerSettings.CONST.POST_QUEUE_PROCESSING_SCRIPT] = script }, JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();

            var settings = await httpClient.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/serversettings", JsonOptions).ConfigureAwait(false);
            Assert.That(settings?[Duplicati.Server.Database.ServerSettings.CONST.POST_QUEUE_PROCESSING_SCRIPT], Is.EqualTo(script));

            capabilities = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/serverstate/queue-completion-action", JsonOptions).ConfigureAwait(false);
            Assert.That(capabilities.GetProperty("SupportedActions").EnumerateArray().Select(x => x.GetString()), Does.Contain("RunScript"));

            foreach (var action in new[] { "Shutdown", "Reboot", "RunScript" })
            {
                var refused = await httpClient.PostAsJsonAsync("/api/v1/serverstate/queue-completion-action", new { Action = action }, JsonOptions).ConfigureAwait(false);
                Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), $"{action} should be refused when nothing is running or queued");
                Assert.That(await GetActionAsync().ConfigureAwait(false), Is.EqualTo("None"), "A refused action should not be pending");
            }

            (await httpClient.PostAsJsonAsync("/api/v1/serverstate/queue-completion-action", new { Action = "None" }, JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();

            var invalid = await httpClient.PostAsJsonAsync("/api/v1/serverstate/queue-completion-action", new { Action = "Explode" }, JsonOptions).ConfigureAwait(false);
            Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "An unknown action should be rejected");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task SavingASyncJobWithoutTheOperationTypeKeepsItASyncJob_Async()
    {
        var name = $"Sync job {Guid.NewGuid():N}";
        Directory.CreateDirectory(this.TARGETFOLDER);

        // Built as anonymous objects, so that a missing field is left out of the JSON,
        // as with the web client that suppresses a warning (issue #7850)
        object BackupBody(string jobName, string? operationType)
        {
            var backup = new Dictionary<string, object?>
            {
                ["Name"] = jobName,
                ["Description"] = "",
                ["Tags"] = Array.Empty<string>(),
                ["TargetURL"] = BuildFileBackendUrl(this.TARGETFOLDER),
                ["Sources"] = new[] { this.DATAFOLDER },
                ["Settings"] = new[] { new { Name = "--no-encryption", Value = "true", Filter = "" } },
                ["Filters"] = Array.Empty<object>(),
                ["Metadata"] = new Dictionary<string, string>()
            };
            if (operationType != null)
                backup["OperationType"] = operationType;
            return new { Backup = backup };
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<Duplicati.Server.Serialization.OperationType> GetOperationTypeAsync(string id)
            {
                var single = await httpClient.GetFromJsonAsync<BackupGet.GetBackupResultDto>($"/api/v1/backup/{id}", JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Backup get response was empty");
                return single.Backup.OperationType;
            }

            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", BackupBody(name, "Sync"), JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var id = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                     ?? throw new InvalidOperationException("No backup ID in the response");
            Assert.That(await GetOperationTypeAsync(id).ConfigureAwait(false), Is.EqualTo(Duplicati.Server.Serialization.OperationType.Sync));

            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{id}", BackupBody(name, null), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await GetOperationTypeAsync(id).ConfigureAwait(false), Is.EqualTo(Duplicati.Server.Serialization.OperationType.Sync), "Saving without the operation type should keep the job a sync job");

            (await httpClient.PutAsJsonAsync($"/api/v1/backup/{id}", BackupBody(name, "Backup"), JsonOptions).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await GetOperationTypeAsync(id).ConfigureAwait(false), Is.EqualTo(Duplicati.Server.Serialization.OperationType.Backup), "An operation type that is sent should still be applied");

            var secondResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", BackupBody(name + " 2", null), JsonOptions).ConfigureAwait(false);
            secondResponse.EnsureSuccessStatusCode();
            var secondId = (await secondResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                           ?? throw new InvalidOperationException("No backup ID in the response");
            Assert.That(await GetOperationTypeAsync(secondId).ConfigureAwait(false), Is.EqualTo(Duplicati.Server.Serialization.OperationType.Backup), "A new job without the operation type should be a backup job");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task BackupEnableDisableExtensionCanBeHidden_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var extensions = await GetApiExtensionsAsync(httpClient).ConfigureAwait(false);
            Assert.That(extensions, Does.Not.Contain(SystemInfoProvider.BackupEnableDisableExtension),
                "A disabled API extension should not be reported by system info");
            Assert.That(extensions, Is.Not.Empty, "Hiding one extension should keep the others");
        }, null, "127.0.0.1", [$"--webservice-disable-api-extensions={SystemInfoProvider.BackupEnableDisableExtension}"]).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task NextScheduledRunCanBeSkippedThroughTheApi_Async()
    {
        var firstRun = DateTime.UtcNow.AddHours(1);
        firstRun = new DateTime(firstRun.Ticks - firstRun.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.SkipNextRunExtension),
                "System info should advertise that the next scheduled run can be skipped");

            BackupAndScheduleInputDto CreateRequest(string name, BackupAndScheduleInputDto.ScheduleInputDto? schedule) => new()
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = name,
                    Description = "Skip next run",
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[] { new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = "integration-passphrase" } },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                },
                Schedule = schedule
            };

            async Task<string> CreateAsync(BackupAndScheduleInputDto request)
            {
                var response = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Backup creation response was empty");
                return result.ID ?? throw new InvalidOperationException("Backup creation did not return an ID");
            }

            var scheduledId = await CreateAsync(CreateRequest($"Skip next run {Guid.NewGuid():N}",
                new BackupAndScheduleInputDto.ScheduleInputDto { Time = firstRun, Repeat = "1D", Rule = "" })).ConfigureAwait(false);

            var skip = await httpClient.PostAsync($"/api/v1/backup/{scheduledId}/skip-next-run", null).ConfigureAwait(false);
            skip.EnsureSuccessStatusCode();
            var skipped = await skip.Content.ReadFromJsonAsync<SkipNextRunOutputDto>(JsonOptions).ConfigureAwait(false)
                          ?? throw new InvalidOperationException("Skip response was empty");
            Assert.That(skipped.NextScheduledRun.ToUniversalTime(), Is.EqualTo(firstRun.AddDays(1)),
                "Skipping should report the slot after the skipped run");

            var getResponse = await httpClient.GetAsync($"/api/v1/backup/{scheduledId}").ConfigureAwait(false);
            getResponse.EnsureSuccessStatusCode();
            var stored = await getResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Backup get response was empty");
            Assert.That(stored.Schedule?.Time.ToUniversalTime(), Is.EqualTo(firstRun.AddDays(1)),
                "The stored schedule should start from the slot after the skipped run");

            var unscheduledId = await CreateAsync(CreateRequest($"Unscheduled {Guid.NewGuid():N}", null)).ConfigureAwait(false);
            var unscheduled = await httpClient.PostAsync($"/api/v1/backup/{unscheduledId}/skip-next-run", null).ConfigureAwait(false);
            Assert.That(unscheduled.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "A backup without a schedule has no run to skip");

            var missing = await httpClient.PostAsync("/api/v1/backup/999999/skip-next-run", null).ConfigureAwait(false);
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Skipping a run of an unknown backup should return 404");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The system information tells whether the server database is encrypted and where
    /// preload settings are read from, so a user can check both in the UI (issue #6611)
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    [Category("Integration")]
    public async Task SystemInfoReportsDatabaseEncryptionAndPreloadPaths_Async(bool encryptDatabase)
    {
        string[] serverArgs = encryptDatabase
            ? [$"--settings-encryption-key=key{Guid.NewGuid():N}", "--disable-db-encryption=false"]
            : ["--disable-db-encryption=true"];

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);

            Assert.That(systemInfo.TryGetProperty("DatabaseFieldsEncrypted", out var encrypted), Is.True, "System information should tell whether the database is encrypted");
            Assert.That(encrypted.GetBoolean(), Is.EqualTo(encryptDatabase));

            Assert.That(systemInfo.TryGetProperty("PreloadSettingsPaths", out var paths), Is.True, "System information should list the preload settings paths");
            var reported = paths.EnumerateArray()
                .Select(x => (Path: x.GetProperty("Path").GetString(), Exists: x.GetProperty("Exists").GetBoolean()))
                .ToArray();
            var expected = PreloadSettingsLoader.GetPreloadSettingsPaths().Select(x => (Path: (string?)x.Path, x.Exists)).ToArray();
            Assert.That(reported, Is.EqualTo(expected));
            Assert.That(reported.Select(x => x.Path), Does.Contain(Path.Combine(Path.GetDirectoryName(typeof(PreloadSettingsLoader).Assembly.Location) ?? "", "preload.json")));
        }, null, "127.0.0.1", serverArgs).ConfigureAwait(false);
    }

    private static async Task<string[]> GetApiExtensionsAsync(HttpClient httpClient)
    {
        var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);
        var found = systemInfo.TryGetProperty("apiExtensions", out var extensions) || systemInfo.TryGetProperty("APIExtensions", out extensions);
        Assert.That(found, Is.True, "System information should include the API extensions");
        return extensions.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
    }

    // The trailing semicolon is the value from issue #7425; the second value has an interval
    // (48 months) bigger than the timeframe it is in (2 years), which the issue ran into next.
    [TestCase("2W:U,2M:60D,4M:16W,2Y:48M;")]
    [TestCase("2W:U,2M:60D,4M:16W,2Y:48M")]
    [Category("Integration")]
    public async Task SavingABackupWithAnInvalidRetentionPolicyIsRejected_Async(string retentionPolicy)
    {
        const string validRetentionPolicy = "1W:1D,4W:1W,12M:1M";
        Directory.CreateDirectory(this.TARGETFOLDER);

        BackupAndScheduleInputDto CreateRequest(string name, string policy) => new()
        {
            Backup = new BackupAndScheduleInputDto.BackupInputDto
            {
                Name = name,
                Description = "Retention policy validation test",
                TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                Sources = new[] { this.DATAFOLDER },
                Settings = new[]
                {
                    new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = "integration-passphrase" },
                    new BackupAndScheduleInputDto.SettingInputDto { Name = "retention-policy", Value = policy }
                },
                Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                Metadata = new Dictionary<string, string>()
            }
        };

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var createInvalid = await httpClient.PostAsJsonAsync("/api/v1/backups", CreateRequest($"Invalid retention {Guid.NewGuid():N}", retentionPolicy), JsonOptions).ConfigureAwait(false);
            var createInvalidBody = await createInvalid.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(createInvalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                $"Creating a backup with the retention policy '{retentionPolicy}' should be rejected; got {(int)createInvalid.StatusCode}: {createInvalidBody}");
            Assert.That(createInvalidBody, Does.Contain("retention-policy"), "The error should name the option");

            // The issue edits an existing backup, so the update must be rejected as well, and leave the stored value alone
            var name = $"Valid retention {Guid.NewGuid():N}";
            var createValid = await httpClient.PostAsJsonAsync("/api/v1/backups", CreateRequest(name, validRetentionPolicy), JsonOptions).ConfigureAwait(false);
            var createValidBody = await createValid.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(createValid.IsSuccessStatusCode, Is.True,
                $"Creating a backup with the retention policy '{validRetentionPolicy}' should succeed; got {(int)createValid.StatusCode}: {createValidBody}");
            var created = JsonSerializer.Deserialize<CreateBackupDto>(createValidBody, JsonOptions)
                          ?? throw new InvalidOperationException("Backup creation response was empty");

            var update = await httpClient.PutAsJsonAsync($"/api/v1/backup/{created.ID}", CreateRequest(name, retentionPolicy), JsonOptions).ConfigureAwait(false);
            var updateBody = await update.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                $"Changing the retention policy to '{retentionPolicy}' should be rejected; got {(int)update.StatusCode}: {updateBody}");
            Assert.That(updateBody, Does.Contain("retention-policy"), "The error should name the option");

            var getResponse = await httpClient.GetAsync($"/api/v1/backup/{created.ID}").ConfigureAwait(false);
            getResponse.EnsureSuccessStatusCode();
            var stored = await getResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Backup get response was empty");
            Assert.That(stored.Backup.Settings?.Single(x => x.Name == "retention-policy").Value, Is.EqualTo(validRetentionPolicy),
                "A rejected update should not change the stored retention policy");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageBrowsesAndDownloadsExactSnapshot_Async()
    {
        var partition = Path.Combine(DATAFOLDER, "disk", "part_GPT_1");
        var blocks = Path.Combine(partition, "fs_NTFS");
        Directory.CreateDirectory(blocks);
        const int blockSize = 64 * 1024;
        var volume = DiskImage.Ntfs.NtfsImageBrowserTests.BuildVolume();
        for (var offset = 0; offset < volume.Length; offset += blockSize)
            File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016")), volume.AsSpan(offset, blockSize).ToArray());
        File.WriteAllText(Path.Combine(partition, "partitioninfo.json"), """{"Version":1,"Filesystem":{"Type":"NTFS","BlockSize":65536}}""");

        // A second partition with a FAT32 file system
        var fatPartition = Path.Combine(DATAFOLDER, "disk", "part_GPT_2");
        var fatBlocks = Path.Combine(fatPartition, "fs_FAT32");
        Directory.CreateDirectory(fatBlocks);
        var fatVolume = DiskImage.Fat32.FatImageBrowserTests.BuildVolume();
        for (var offset = 0; offset < fatVolume.Length; offset += blockSize)
            File.WriteAllBytes(Path.Combine(fatBlocks, offset.ToString("X016")), fatVolume.AsSpan(offset, blockSize).ToArray());
        File.WriteAllText(Path.Combine(fatPartition, "partitioninfo.json"), """{"Version":1,"Filesystem":{"Type":"FAT32","BlockSize":65536}}""");

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            filesetsResponse.EnsureSuccessStatusCode();
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            // V2 reports errors in the envelope, with HTTP 200
            using var missing = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time.AddSeconds(1)), JsonOptions).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(missing).ConfigureAwait(false), Is.EqualTo("HTTP-404"));
            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            list.EnsureSuccessStatusCode();
            var partitions = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(partitions, Has.Length.EqualTo(2), "Both the NTFS and the FAT32 partition can be browsed");
            var item = partitions[0];
            // Plain folders carry no partition name, so the label falls back to the table type, number and disk folder
            Assert.That(item.Label, Does.StartWith("GPT partition 1 (").And.EndWith("/disk)"));
            Assert.That(partitions[1].Label, Does.StartWith("GPT partition 2 ("));

            using var fatRoot = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partitions[1].Id), JsonOptions).ConfigureAwait(false);
            fatRoot.EnsureSuccessStatusCode();
            var fatEntries = (await fatRoot.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(fatEntries.Select(x => x.Name), Is.EqualTo(new[] { "EFI", "BADSUM~1.TXT", "empty.txt", "Long file name.txt", "readme.txt", "Spanning name.txt" }));
            var readme = fatEntries.Single(x => x.Name == "readme.txt");
            using var fatDownload = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, partitions[1].Id, readme.ParentRecord, readme.Record, readme.Name), JsonOptions).ConfigureAwait(false);
            fatDownload.EnsureSuccessStatusCode();
            Assert.That(await fatDownload.Content.ReadAsStringAsync().ConfigureAwait(false), Is.EqualTo("hello"));

            using var root = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, item.Id, PageSize: 1), JsonOptions).ConfigureAwait(false);
            root.EnsureSuccessStatusCode();
            var rootPage = await root.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false);
            Assert.That(rootPage!.PageInfo!.Total, Is.EqualTo(4));
            var docs = rootPage.Data!.Single();
            Assert.That(docs.Name, Is.EqualTo("Docs"));

            using var folder = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, item.Id, docs.Record), JsonOptions).ConfigureAwait(false);
            folder.EnsureSuccessStatusCode();
            var page = await folder.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false);
            var file = page!.Data!.Single(x => x.Name == "big.bin");

            // A name that is not in the folder is refused, so the request cannot pick another entry
            using var wrongName = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, item.Id, docs.Record, file.Record, "a.txt"), JsonOptions).ConfigureAwait(false);
            Assert.That(await ReadV2StatusCodeAsync(wrongName).ConfigureAwait(false), Is.EqualTo("HTTP-404"));
            using var download = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, item.Id, docs.Record, file.Record, file.Name), JsonOptions).ConfigureAwait(false);
            download.EnsureSuccessStatusCode();
            var expected = new byte[10000];
            Array.Copy(volume, 20 * 4096, expected, 0, 8192);
            Array.Copy(volume, 40 * 4096, expected, 8192, expected.Length - 8192);
            Assert.That(await download.Content.ReadAsByteArrayAsync().ConfigureAwait(false), Is.EqualTo(expected));
            Assert.That(download.Headers.CacheControl?.NoStore, Is.True);
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageBrowsesExt4_Async()
    {
        if (!DiskImage.UnitTests.ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        // The names of Linux can hold characters that a download name cannot
        const string name = "dev\\x2ddisk.swap";
        const int blockSize = 1024 * 1024;
        using var source = new Library.Utility.TempFolder();
        using var image = new Library.Utility.TempFile();
        Directory.CreateDirectory(Path.Combine(source, "etc", "systemd"));
        File.WriteAllText(Path.Combine(source, "etc", "systemd", name), "content");
        DiskImage.UnitTests.ExtImageBrowserTests.CreateFilesystem(image, source, "-t ext4", 16 * blockSize);

        var partition = Path.Combine(DATAFOLDER, "disk", "part_GPT_1");
        var blocks = Path.Combine(partition, "fs_Ext4");
        Directory.CreateDirectory(blocks);
        var volume = File.ReadAllBytes(image);
        for (var offset = 0; offset < volume.Length; offset += blockSize)
            File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016", System.Globalization.CultureInfo.InvariantCulture)), volume.AsSpan(offset, blockSize).ToArray());
        File.WriteAllText(Path.Combine(partition, "partitioninfo.json"), """{"Version":1,"Filesystem":{"Type":"Ext4","BlockSize":1048576}}""");

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            var item = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!.Single();

            async Task<DiskImageEntryDto[]> ListAsync(long? record)
            {
                using var response = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, item.Id, record), JsonOptions).ConfigureAwait(false);
                return (await response.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!.ToArray();
            }

            var root = await ListAsync(null).ConfigureAwait(false);
            Assert.That(root.Select(x => x.Name), Is.EqualTo(new[] { "etc", "lost+found" }));
            using var listed = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, item.Id, null), JsonOptions).ConfigureAwait(false);
            Assert.That((await listed.Content.ReadFromJsonAsync<DiskImageFolderResponseDto>(JsonOptions).ConfigureAwait(false))!.WasInUse, Is.False);
            var systemd = (await ListAsync(root[0].Record).ConfigureAwait(false)).Single();
            var file = (await ListAsync(systemd.Record).ConfigureAwait(false)).Single();
            Assert.That(file.Name, Is.EqualTo(name));

            using var download = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, item.Id, file.ParentRecord, file.Record, file.Name), JsonOptions).ConfigureAwait(false);
            download.EnsureSuccessStatusCode();
            Assert.That(await download.Content.ReadAsStringAsync().ConfigureAwait(false), Is.EqualTo("content"));
            Assert.That(download.Content.Headers.ContentDisposition?.FileName?.Trim('"'), Is.EqualTo("dev_x2ddisk.swap"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageBrowsesLogicalPartitions_Async()
    {
        const int blockSize = DiskImage.UnitTests.LogicalPartitionReaderTests.BlockSize;
        void WritePartition(int number, byte type, byte[] data)
        {
            var partition = Path.Combine(DATAFOLDER, "disk", $"part_MBR_{number}");
            var blocks = Path.Combine(partition, "fs_Unknown");
            Directory.CreateDirectory(blocks);
            for (var offset = 0; offset < data.Length; offset += blockSize)
                File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016")), data.AsSpan(offset, Math.Min(blockSize, data.Length - offset)).ToArray());
            File.WriteAllText(Path.Combine(partition, "partitioninfo.json"),
                $$$"""{"Version":1,"Partition":{"Number":{{{number}}},"Size":{{{data.Length}}},"MbrTypeByte":{{{type}}}},"Filesystem":{"Type":"Unknown","BlockSize":{{{blockSize}}}}}""");
        }

        // The same content in a partition that is not an extended partition must not be followed
        var extended = DiskImage.UnitTests.LogicalPartitionReaderTests.BuildExtendedPartition();
        WritePartition(1, 0x83, extended);
        WritePartition(2, 0x05, extended);

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            filesetsResponse.EnsureSuccessStatusCode();
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            list.EnsureSuccessStatusCode();
            var partitions = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(partitions, Has.Length.EqualTo(2), "The NTFS and FAT32 partitions are listed, the unformatted one is not");
            Assert.That(partitions[0].Label, Does.StartWith("Partition 5 (Logical, "));
            Assert.That(partitions[1].Label, Does.StartWith("Partition 7 (Logical, "));

            using var root = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partitions[0].Id), JsonOptions).ConfigureAwait(false);
            root.EnsureSuccessStatusCode();
            var entries = (await root.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(entries.Select(x => x.Name), Does.Contain("Docs"));

            using var fatRoot = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partitions[1].Id), JsonOptions).ConfigureAwait(false);
            fatRoot.EnsureSuccessStatusCode();
            var readme = (await fatRoot.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!.Single(x => x.Name == "readme.txt");
            using var download = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, partitions[1].Id, readme.ParentRecord, readme.Record, readme.Name), JsonOptions).ConfigureAwait(false);
            download.EnsureSuccessStatusCode();
            Assert.That(await download.Content.ReadAsStringAsync().ConfigureAwait(false), Is.EqualTo("hello"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageBrowsesLvmVolumes_Async()
    {
        if (!DiskImage.UnitTests.ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mke2fs and debugfs");

        const int blockSize = 1024 * 1024;
        void WritePartition(string name, string geometry, byte[] data)
        {
            var partition = Path.Combine(DATAFOLDER, "disk", name);
            var blocks = Path.Combine(partition, "fs_Unknown");
            Directory.CreateDirectory(blocks);
            for (var offset = 0; offset < data.Length; offset += blockSize)
                File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016", System.Globalization.CultureInfo.InvariantCulture)), data.AsSpan(offset, Math.Min(blockSize, data.Length - offset)).ToArray());
            File.WriteAllText(Path.Combine(partition, "partitioninfo.json"),
                $$$"""{"Version":1,"Partition":{{{{geometry}}},"Size":{{{data.Length}}}},"Filesystem":{"Type":"Unknown","BlockSize":{{{blockSize}}}}}""");
        }

        using var source = new Library.Utility.TempFolder();
        File.WriteAllText(Path.Combine(source, "hostname"), "in lvm");
        var physical = DiskImage.UnitTests.LvmVolumeReaderTests.BuildPhysicalVolume(source);
        WritePartition("part_GPT_3", "\"Number\":3", physical);
        WritePartition("part_GPT_4", "\"Number\":4", new byte[2 * blockSize]);

        // Debian puts LVM in a logical partition of MBR disks
        const int gap = DiskImage.UnitTests.LogicalPartitionReaderTests.Gap;
        var extended = new byte[gap + physical.Length];
        DiskImage.UnitTests.LogicalPartitionReaderTests.WriteRecord(extended, 0, 0x8E, gap, physical.Length, 0, 0);
        physical.CopyTo(extended, gap);
        WritePartition("part_MBR_2", "\"Number\":2,\"MbrTypeByte\":5", extended);

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            list.EnsureSuccessStatusCode();
            var partitions = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(partitions, Has.Length.EqualTo(2), "The swap volumes and the empty partition are not listed");
            Assert.That(partitions.Select(x => x.Id), Is.Unique);
            foreach (var partition in partitions)
            {
                Assert.That(partition.Label, Does.StartWith("vg-0/root (LVM, "));
                using var root = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partition.Id), JsonOptions).ConfigureAwait(false);
                root.EnsureSuccessStatusCode();
                var file = (await root.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!.Single(x => x.Name == "hostname");
                using var download = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, partition.Id, file.ParentRecord, file.Record, file.Name), JsonOptions).ConfigureAwait(false);
                download.EnsureSuccessStatusCode();
                Assert.That(await download.Content.ReadAsStringAsync().ConfigureAwait(false), Is.EqualTo("in lvm"));
            }
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageBrowsesXfs_Async()
    {
        if (!DiskImage.UnitTests.XfsImageBrowserTests.ToolsExist || !DiskImage.UnitTests.ExtImageBrowserTests.ToolsExist)
            Assert.Ignore("The test needs mkfs.xfs, mke2fs and debugfs");

        const int blockSize = 1024 * 1024;
        void WritePartition(string name, string geometry, byte[] data)
        {
            var partition = Path.Combine(DATAFOLDER, "disk", name);
            var blocks = Path.Combine(partition, "fs_Unknown");
            Directory.CreateDirectory(blocks);
            // Blocks that are not in the backup read as zeros
            for (var offset = 0; offset < data.Length; offset += blockSize)
                if (data.AsSpan(offset, Math.Min(blockSize, data.Length - offset)).ContainsAnyExcept((byte)0))
                    File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016", System.Globalization.CultureInfo.InvariantCulture)), data.AsSpan(offset, Math.Min(blockSize, data.Length - offset)).ToArray());
            File.WriteAllText(Path.Combine(partition, "partitioninfo.json"),
                $$$"""{"Version":1,"Partition":{{{{geometry}}},"Size":{{{data.Length}}}},"Filesystem":{"Type":"Unknown","BlockSize":{{{blockSize}}}}}""");
        }

        using var source = new Library.Utility.TempFolder();
        using var image = new Library.Utility.TempFile();
        File.WriteAllText(Path.Combine(source, "hostname"), "content");
        DiskImage.UnitTests.XfsImageBrowserTests.CreateFilesystem(image, source, "");
        WritePartition("part_GPT_2", "\"Number\":2", File.ReadAllBytes(image));

        // An ext4 filesystem in a logical partition is also in raw blocks
        DiskImage.UnitTests.ExtImageBrowserTests.CreateFilesystem(image, source, "-t ext4", 16 * blockSize);
        var ext = File.ReadAllBytes(image);
        const int gap = DiskImage.UnitTests.LogicalPartitionReaderTests.Gap;
        var extended = new byte[gap + ext.Length];
        DiskImage.UnitTests.LogicalPartitionReaderTests.WriteRecord(extended, 0, 0x83, gap, ext.Length, 0, 0);
        ext.CopyTo(extended, gap);
        WritePartition("part_MBR_4", "\"Number\":4,\"MbrTypeByte\":5", extended);

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            list.EnsureSuccessStatusCode();
            var partitions = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!;
            Assert.That(partitions, Has.Length.EqualTo(2));
            Assert.That(partitions[0].Label, Does.StartWith("GPT partition 2"));
            Assert.That(partitions[1].Label, Does.StartWith("Partition 5 (Logical, "));
            foreach (var partition in partitions)
            {
                using var root = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partition.Id), JsonOptions).ConfigureAwait(false);
                root.EnsureSuccessStatusCode();
                var file = (await root.Content.ReadFromJsonAsync<PagedResponseEnvelope<DiskImageEntryDto>>(JsonOptions).ConfigureAwait(false))!.Data!.Single(x => x.Name == "hostname");
                using var download = await client.PostAsJsonAsync(route + "/files/download", new DiskImageFileRequestDto(backupId, time, partition.Id, file.ParentRecord, file.Record, file.Name), JsonOptions).ConfigureAwait(false);
                download.EnsureSuccessStatusCode();
                Assert.That(await download.Content.ReadAsStringAsync().ConfigureAwait(false), Is.EqualTo("content"));
            }
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerDiskImageTellsWhyAPartitionCannotBeBrowsed_Async()
    {
        const int blockSize = 1024 * 1024;
        // The filesystem is found by its superblock, and refused when it is opened, as it is marked as in need of a repair
        var data = new byte[2 * blockSize];
        DiskImage.UnitTests.RawFilesystemDetectorTests.CreateXfsStart(256, DiskImage.UnitTests.RawFilesystemDetectorTests.XfsNeedsRepair).CopyTo(data, 0);

        var folder = Path.Combine(DATAFOLDER, "disk", "part_GPT_2");
        var blocks = Path.Combine(folder, "fs_Unknown");
        Directory.CreateDirectory(blocks);
        for (var offset = 0; offset < data.Length; offset += blockSize)
            File.WriteAllBytes(Path.Combine(blocks, offset.ToString("X016", System.Globalization.CultureInfo.InvariantCulture)), data.AsSpan(offset, blockSize).ToArray());
        File.WriteAllText(Path.Combine(folder, "partitioninfo.json"),
            $$$"""{"Version":1,"Partition":{"Number":2,"Size":{{{data.Length}}}},"Filesystem":{"Type":"Unknown","BlockSize":{{{blockSize}}}}}""");

        await WithAuthenticatedServerAsync(async client =>
        {
            const string route = "/api/v2/backup/disk-image";
            var backupId = await CreateBackupAsync(client, "disk-image-test-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(client, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            using var filesetsResponse = await client.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false);
            var time = new DateTimeOffset(filesets!.Data!.Single().Time.ToUniversalTime());

            using var list = await client.PostAsJsonAsync(route + "/partitions", new DiskImageSnapshotRequestDto(backupId, time), JsonOptions).ConfigureAwait(false);
            list.EnsureSuccessStatusCode();
            var partition = (await list.Content.ReadFromJsonAsync<ResponseEnvelope<DiskImagePartitionDto[]>>(JsonOptions).ConfigureAwait(false))!.Data!.Single();

            using var root = await client.PostAsJsonAsync(route + "/folders", new DiskImageFolderRequestDto(backupId, time, partition.Id), JsonOptions).ConfigureAwait(false);
            var body = await root.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(root.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            var result = JsonSerializer.Deserialize<ResponseEnvelope>(body, JsonOptions)!;
            Assert.That(result.Success, Is.False, body);
            Assert.That(result.StatusCode, Is.EqualTo("DiskImageBrowseUnsupportedPartition"), body);
            Assert.That(result.Error, Does.Contain("needs a repair"), body);
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ServerRepairUpdateListsRootPaths_Async()
    {
        var backupPassphrase = "repair-update-passphrase";
        var sampleFilePath = Path.Combine(this.DATAFOLDER, "sample.txt");
        File.WriteAllText(sampleFilePath, "Repair update sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var backupResponse = await httpClient.GetAsync($"/api/v1/backup/{backupId}").ConfigureAwait(false);
            backupResponse.EnsureSuccessStatusCode();
            var backup = await backupResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Backup retrieval response was empty");
            Assert.That(backup.Backup.ID, Is.EqualTo(backupId), "Backup GET should return the created backup");

            var listFilesetsRequest = new ListFilesetsRequestDto { BackupId = backupId };
            var listFilesetsResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-filesets", listFilesetsRequest, JsonOptions).ConfigureAwait(false);
            listFilesetsResponse.EnsureSuccessStatusCode();
            var listFilesets = await listFilesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false)
                                ?? throw new InvalidOperationException("list-filesets response was empty");
            Assert.That(listFilesets.Data, Is.Not.Null.And.Not.Empty, "list-filesets should return at least one fileset");
            var latestFileset = listFilesets.Data!.OrderByDescending(fileset => fileset.Time).First();
            var timestamp = latestFileset.Time.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);

            var repairPayload = new Dictionary<string, object?>
            {
                ["only_paths"] = true,
                ["time"] = timestamp,
            };
            var repairResponse = await httpClient.PostAsync(
                $"/api/v1/backup/{backupId}/repairupdate",
                JsonContent.Create(repairPayload, options: JsonOptions)).ConfigureAwait(false);
            repairResponse.EnsureSuccessStatusCode();
            var repairTask = await repairResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("Repair update response was empty");
            await WaitForTaskCompletionAsync(httpClient, repairTask.ID).ConfigureAwait(false);

            var listFolderRequest = new ListFolderContentRequestDto
            {
                BackupId = backupId,
                Time = timestamp,
                Paths = null,
                Page = 0,
                PageSize = 0,
                ReturnExtended = false
            };
            var listFolderResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-folder", listFolderRequest, JsonOptions).ConfigureAwait(false);
            listFolderResponse.EnsureSuccessStatusCode();
            var listFolder = await listFolderResponse.Content.ReadFromJsonAsync<ListFolderContentResponseDto>(JsonOptions).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("list-folder response was empty");
            Assert.That(listFolder.Success, Is.True, "list-folder should succeed");
            Assert.That(listFolder.Data, Is.Not.Null.And.Not.Empty, "list-folder should return folder entries");

            var expectedRoot = Util.AppendDirSeparator(Path.GetFullPath(this.DATAFOLDER));
            bool rootFound = listFolder.Data!
                .Where(entry => entry.IsDirectory)
                .Select(entry => Util.AppendDirSeparator(Path.GetFullPath(entry.Path)))
                .Any(entryPath => string.Equals(entryPath, expectedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

            Assert.That(rootFound, Is.True, "list-folder root listing should include the original data folder");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A run-script-before script that exits with 1 stops the operation it runs for, and
    /// that includes creating a bug report. The report is not made then, so there is no
    /// file to register for download. Registering the missing path failed the task with
    /// "NOT NULL constraint failed: TempFile.Path" (#4798).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task BugReportStoppedByTheRunScriptDoesNotFail_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        var script = Path.Combine(this.DATAFOLDER, OperatingSystem.IsWindows() ? "stop.bat" : "stop.sh");
        if (OperatingSystem.IsWindows())
            File.WriteAllText(script, "@exit /b 1\r\n");
        else
        {
            File.WriteAllText(script, "#!/bin/sh\nexit 1\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase",
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "--run-script-before", Value = script }]).ConfigureAwait(false);

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/createreport").ConfigureAwait(false);

            var notifications = await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false);
            Assert.That(notifications!.Select(x => x.Title), Has.None.EqualTo("Bugreport ready"),
                "A bug report that was not made must not be offered for download");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A restore that could not restore a file finishes without throwing and reports the
    /// failure as an error in its results. The task state has to carry an error message then,
    /// as that is what the web UI uses to tell a failed restore from a successful one
    /// (#4644). The status stays "Completed", which clients use to see that the task is done.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task RestoreWithErrorsReportsAnErrorMessage_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            // A file in the way that the restore cannot read, so checking it fails
            await DirectoryDeleteSafeAsync(this.RESTOREFOLDER).ConfigureAwait(false);
            Directory.CreateDirectory(this.RESTOREFOLDER);
            var blocked = Path.Combine(this.RESTOREFOLDER, "sample.txt");
            File.WriteAllText(blocked, "Other content");

            FileStream? holder = null;
            if (OperatingSystem.IsWindows())
                holder = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None);
            else
                File.SetUnixFileMode(blocked, UnixFileMode.None);

            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        using (File.OpenRead(blocked)) { }
                        Assert.Ignore("The file can still be read (running as root?), so the restore would not fail");
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                var restoreResponse = await httpClient.PostAsJsonAsync(
                    $"/api/v1/backup/{backupId}/restore",
                    new RestoreInputDto(null, null, backupPassphrase, "now", this.RESTOREFOLDER, true, false, false, null, null),
                    JsonOptions).ConfigureAwait(false);
                restoreResponse.EnsureSuccessStatusCode();
                var task = await restoreResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("Restore start response was empty");

                var state = await WaitForTaskToFinishAsync(httpClient, task.ID).ConfigureAwait(false);
                Assert.That(state.Status, Is.EqualTo("Completed").IgnoreCase, "The restore ran to the end");
                Assert.That(state.ErrorMessage, Is.Not.Null.And.Not.Empty, "The restore that could not restore the file was reported without an error");
            }
            finally
            {
                holder?.Dispose();
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The restore described in #4644 and #4051: the destination is not there, for instance
    /// because the drive holding it is not connected. The restore fails, and the task is
    /// reported as "Failed" with the reason rather than as a success.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task RestoreFromAMissingDestinationReportsFailure_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // No retries, so the missing destination is reported without waiting for them
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "number-of-retries", Value = "0" }]).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            await DirectoryDeleteSafeAsync(this.RESTOREFOLDER).ConfigureAwait(false);
            Directory.CreateDirectory(this.RESTOREFOLDER);

            var moved = this.TARGETFOLDER.TrimEnd(Path.DirectorySeparatorChar) + "-moved";
            Directory.Move(this.TARGETFOLDER, moved);
            try
            {
                var restoreResponse = await httpClient.PostAsJsonAsync(
                    $"/api/v1/backup/{backupId}/restore",
                    new RestoreInputDto(null, null, backupPassphrase, "now", this.RESTOREFOLDER, true, false, false, null, null),
                    JsonOptions).ConfigureAwait(false);
                restoreResponse.EnsureSuccessStatusCode();
                var task = await restoreResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("Restore start response was empty");

                var state = await WaitForTaskToFinishAsync(httpClient, task.ID).ConfigureAwait(false);
                Assert.That(state.Status, Is.EqualTo("Failed").IgnoreCase, "The restore from a missing destination was not reported as failed");
                Assert.That(state.ErrorMessage, Is.Not.Null.And.Not.Empty, "The failed restore was reported without a reason");
            }
            finally
            {
                Directory.Move(moved, this.TARGETFOLDER);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The runner stamps a task as finished before the task's failure is stored. A client that
    /// asked for the state of the task in between was told it had completed, and the restore
    /// from a missing destination above was then reported as a success. The state is read when
    /// the runner sends the progress update that follows the stamp.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task FailedTaskIsNotReportedAsCompletedBeforeItsFailureIsStored_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "number-of-retries", Value = "0" }]).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var provider = Webserver.Provider;
            var eventPollNotify = (EventPollNotify)provider.GetService(typeof(EventPollNotify))!;
            var queueRunner = (IQueueRunnerService)provider.GetService(typeof(IQueueRunnerService))!;
            var taskQueue = (ITaskQueueService)provider.GetService(typeof(ITaskQueueService))!;

            // The state of each task that is current and stamped as finished, as a client
            // asking at that moment would get it
            var seen = new ConcurrentQueue<(long TaskID, string Status)>();
            void OnProgressUpdate(object? sender, Func<IProgressEventData>? progress)
            {
                var current = queueRunner.GetCurrentTask();
                if (current?.TaskFinished != null)
                    seen.Enqueue((current.TaskID, taskQueue.GetTaskInfo(current.TaskID).Status));
            }

            var moved = this.TARGETFOLDER.TrimEnd(Path.DirectorySeparatorChar) + "-moved";
            Directory.Move(this.TARGETFOLDER, moved);
            eventPollNotify.ProgressUpdate += OnProgressUpdate;
            try
            {
                var restoreResponse = await httpClient.PostAsJsonAsync(
                    $"/api/v1/backup/{backupId}/restore",
                    new RestoreInputDto(null, null, backupPassphrase, "now", this.RESTOREFOLDER, true, false, false, null, null),
                    JsonOptions).ConfigureAwait(false);
                restoreResponse.EnsureSuccessStatusCode();
                var task = await restoreResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("Restore start response was empty");

                var state = await WaitForTaskToFinishAsync(httpClient, task.ID).ConfigureAwait(false);
                await WaitForTaskResultAsync(task.ID).ConfigureAwait(false);

                var states = seen.Where(x => x.TaskID == task.ID).Select(x => x.Status).ToList();
                TestContext.Progress.WriteLine($"Restore task {task.ID}: polled {state.Status}, seen while finishing: {string.Join(", ", states)}");
                Assert.That(states, Is.Not.Empty, "The restore was not seen while it was finishing");
                Assert.That(states, Has.None.EqualTo("Completed").IgnoreCase, "The failed restore was reported as completed while it was finishing");
            }
            finally
            {
                eventPollNotify.ProgressUpdate -= OnProgressUpdate;
                Directory.Move(moved, this.TARGETFOLDER);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The transferred totals in the progress count every completed transfer. A local destination
    /// copies a volume in milliseconds, so its transfers are rarely seen as active; counting only
    /// the active transfers showed no backend activity at all.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ProgressCountsTransfersThatCompleteBetweenReads_Async()
    {
        var rnd = new Random(3);
        for (var i = 0; i < 4; i++)
        {
            var data = new byte[1024 * 1024];
            rnd.NextBytes(data);
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, $"file{i}.bin"), data);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            var eventPollNotify = (EventPollNotify)Webserver.Provider.GetService(typeof(EventPollNotify))!;
            IProgressEventData? last = null;
            void OnProgressUpdate(object? sender, Func<IProgressEventData>? progress)
            {
                var value = progress?.Invoke();
                if (value?.BackupID == backupId)
                    last = value;
            }

            eventPollNotify.ProgressUpdate += OnProgressUpdate;
            try
            {
                await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            }
            finally
            {
                eventPollNotify.ProgressUpdate -= OnProgressUpdate;
            }

            var uploadedFiles = Directory.GetFiles(this.TARGETFOLDER).Sum(x => new FileInfo(x).Length);
            Assert.That(last, Is.Not.Null, "no progress was reported for the backup");
            Assert.That(last!.BackendBytesUploaded, Is.EqualTo(uploadedFiles), "every uploaded volume is counted");
            Assert.That(last.BackendBytesDownloaded, Is.GreaterThanOrEqualTo(0));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A backup that warns on every run keeps one notification, for its latest run, rather than
    /// one more for each run (#6420). Before, the notifications piled up into the thousands,
    /// which made dismissing them all hang the browser (#4719).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task BackupWarningReplacesTheNotificationOfTheEarlierRun_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // An option the backup does not know makes each run end with a warning
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "not-a-real-option", Value = "true" }]).ConfigureAwait(false);

            var connection = (Duplicati.Server.Database.Connection)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))!;
            var otherNotifications = connection.GetNotifications().Count(n => n.BackupID != backupId);

            for (var i = 0; i < 3; i++)
                await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var notifications = connection.GetNotifications();
            var forBackup = notifications.Where(n => n.BackupID == backupId).ToList();
            Assert.That(forBackup.Select(n => n.Type), Is.EqualTo(new[] { Duplicati.Server.Serialization.NotificationType.Warning }),
                $"Expected one warning notification for the backup, got: {string.Join(" | ", forBackup.Select(n => $"{n.Type} {n.Title}: {n.Message}"))}");
            Assert.That(notifications.Count(n => n.BackupID != backupId), Is.EqualTo(otherNotifications),
                "The notifications of others were changed");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The server stores the task configuration in the backup when --store-task-config is set,
    /// and takes the option out before running the backup. It was left in for the other
    /// operations, so a restore of such a backup warned that the option is not supported
    /// (forum topic 22816).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task StoreTaskConfigIsNotPassedToOtherOperations_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "store-task-config", Value = "Self" }]).ConfigureAwait(false);
            var connection = (Duplicati.Server.Database.Connection)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))!;

            void AssertNoWarningForTheOption(string operation)
            {
                var notifications = connection.GetNotifications().Where(n => n.BackupID == backupId).ToList();
                Assert.That(notifications.Where(n => n.Message?.Contains("store-task-config") ?? false), Is.Empty,
                    $"The {operation} warned about the option: {string.Join(" | ", notifications.Select(n => $"{n.Type} {n.Title}: {n.Message}"))}");
            }

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            AssertNoWarningForTheOption("backup");

            await DirectoryDeleteSafeAsync(this.RESTOREFOLDER).ConfigureAwait(false);
            Directory.CreateDirectory(this.RESTOREFOLDER);
            await RestoreAndVerifyAsync(httpClient, backupId, backupPassphrase, this.RESTOREFOLDER, "Sample content").ConfigureAwait(false);
            AssertNoWarningForTheOption("restore");

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/verify").ConfigureAwait(false);
            AssertNoWarningForTheOption("verify");

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/compact").ConfigureAwait(false);
            AssertNoWarningForTheOption("compact");

            // The backup still stores the task configuration
            var configResponse = await httpClient.PostAsync($"/api/v1/backup/{backupId}/restore-task-config", null).ConfigureAwait(false);
            configResponse.EnsureSuccessStatusCode();
            var storedConfig = await configResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions).ConfigureAwait(false);
            Assert.That(storedConfig.ValueKind == JsonValueKind.Array ? storedConfig.GetArrayLength() : -1, Is.EqualTo(1),
                $"The backup did not store its task configuration: {storedConfig}");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A script run by a restore of a job gets the sources of the job in DUPLICATI__BACKUP_SOURCES,
    /// while DUPLICATI__LOCALPATH holds the paths being restored (#5212)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ScriptsSeeTheBackupSourcesOfTheJob_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        // Outside the source folder, so the backup does not hold the script
        var seen = Path.Combine(BASEFOLDER, $"backup-sources-{Guid.NewGuid():N}.txt");
        string script;
        if (OperatingSystem.IsWindows())
        {
            script = Path.Combine(BASEFOLDER, $"backup-sources-{Guid.NewGuid():N}.bat");
            File.WriteAllLines(script, [$"echo %DUPLICATI__OPERATIONNAME%=%DUPLICATI__BACKUP_SOURCES%>>\"{seen}\"", "exit 0"]);
        }
        else
        {
            script = Path.Combine(BASEFOLDER, $"backup-sources-{Guid.NewGuid():N}.sh");
            File.WriteAllLines(script, ["#!/bin/sh", $"echo \"$DUPLICATI__OPERATIONNAME=$DUPLICATI__BACKUP_SOURCES\" >>\"{seen}\"", "exit 0"]);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                    extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "run-script-after", Value = script }]).ConfigureAwait(false);

                await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

                await DirectoryDeleteSafeAsync(this.RESTOREFOLDER).ConfigureAwait(false);
                Directory.CreateDirectory(this.RESTOREFOLDER);
                await RestoreAndVerifyAsync(httpClient, backupId, backupPassphrase, this.RESTOREFOLDER, "Sample content").ConfigureAwait(false);

                // The internal option is not warned about as unsupported
                var connection = (Duplicati.Server.Database.Connection)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))!;
                var notifications = connection.GetNotifications().Where(n => n.BackupID == backupId).ToList();
                Assert.That(notifications, Is.Empty, string.Join(" | ", notifications.Select(n => $"{n.Type} {n.Title}: {n.Message}")));
            }).ConfigureAwait(false);

            Assert.That(File.ReadAllLines(seen), Is.EqualTo(new[] { $"Backup={this.DATAFOLDER}", $"Restore={this.DATAFOLDER}" }));
        }
        finally
        {
            File.Delete(script);
            File.Delete(seen);
        }
    }

    /// <summary>
    /// The new UI lists several folders of a backup at the same time, for example when folders are
    /// opened quickly in the restore tree. Such listings must wait for each other instead of failing
    /// with DatabaseLocked, which only a running operation such as a backup should cause.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ListingsOfOneBackupAtTheSameTimeDoNotFail_Async()
    {
        foreach (var folder in new[] { "a", "b", "c" })
        {
            Directory.CreateDirectory(Path.Combine(this.DATAFOLDER, folder));
            File.WriteAllText(Path.Combine(this.DATAFOLDER, folder, "file.txt"), folder);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var source = Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);
            var listings = Enumerable.Range(0, 12)
                .Select(i => httpClient.PostAsJsonAsync("/api/v2/backup/list-folder", new { BackupId = backupId, Paths = new[] { source + new[] { "a", "b", "c" }[i % 3] + Path.DirectorySeparatorChar }, PageSize = 1000, Page = 0, Time = (string?)null }))
                .ToList();
            var bodies = new List<string>();
            foreach (var response in await Task.WhenAll(listings).ConfigureAwait(false))
                bodies.Add(await response.Content.ReadAsStringAsync().ConfigureAwait(false));

            Assert.That(bodies, Has.None.Contains("DatabaseLocked"), string.Join(Environment.NewLine, bodies.Where(b => b.Contains("DatabaseLocked"))));
            Assert.That(bodies, Has.All.Contains("file.txt"));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// While a queued operation such as a backup holds the database, a listing still fails at once
    /// with DatabaseLocked instead of waiting for it.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task AListingFailsAtOnceWhileAnOperationHoldsTheDatabase_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "file.txt"), "content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var provider = Webserver.Provider;
            var connection = (Duplicati.Server.Database.Connection)provider.GetService(typeof(Duplicati.Server.Database.Connection))!;
            var tracker = (Duplicati.WebserverCore.Abstractions.IDatabaseLockTracker)provider.GetService(typeof(Duplicati.WebserverCore.Abstractions.IDatabaseLockTracker))!;
            var held = tracker.TryAcquire(Duplicati.Server.Runner.GetEffectiveDBPath(connection.GetBackup(backupId)!)!); // A stored backup has a database path
            Assert.That(held, Is.Not.Null);
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var response = await httpClient.PostAsJsonAsync("/api/v2/backup/list-folder", new { BackupId = backupId, Paths = new[] { Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER) }, PageSize = 1000, Page = 0, Time = (string?)null }).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                Assert.That(body, Does.Contain("DatabaseLocked"));
                Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "The listing should not wait for the operation");
            }
            finally
            {
                await held!.DisposeAsync().ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A queued task is reported as finished once its result is stored, before its OnFinished
    /// callback runs. The database must be free by then: a client that sees the task finished and
    /// lists the files at once was refused with DatabaseLocked, as the lock was only released last.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheDatabaseIsFreeWhenAQueuedTaskIsReportedFinished_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "file.txt"), "content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            var provider = Webserver.Provider;
            var connection = (Duplicati.Server.Database.Connection)provider.GetService(typeof(Duplicati.Server.Database.Connection))!;
            var tracker = (IDatabaseLockTracker)provider.GetService(typeof(IDatabaseLockTracker))!;
            var queue = (IQueueRunnerService)provider.GetService(typeof(IQueueRunnerService))!;
            var backup = connection.GetBackup(backupId)!;
            var dbPath = Duplicati.Server.Runner.GetEffectiveDBPath(backup)!; // A stored backup has a database path

            string? stateWhenFinished = null;
            bool? databaseFree = null;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = Duplicati.Server.Runner.CreateTask(Duplicati.Server.Serialization.DuplicatiOperation.BackupOrSync, backup);
            task.OnFinished = async ex =>
            {
                try
                {
                    stateWhenFinished = (await GetTaskStateAsync(httpClient, task.TaskID).ConfigureAwait(false)).Status;
                    var held = tracker.TryAcquire(dbPath);
                    databaseFree = held != null;
                    if (held != null)
                        await held.DisposeAsync().ConfigureAwait(false);
                    finished.TrySetResult();
                }
                catch (Exception e)
                {
                    finished.TrySetException(e);
                }
            };

            queue.AddTask(task);
            await finished.Task.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);

            Assert.That(stateWhenFinished, Is.EqualTo("Completed"), "The task should be reported as finished when its OnFinished runs");
            Assert.That(databaseFree, Is.True, "The database should be free once the task is reported as finished");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// By default (--store-task-config=Auto) the task configuration is stored in an encrypted backup.
    /// A backup with a passphrase and no encryption-module is encrypted with the default module, so its
    /// configuration must be stored too.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task StoreTaskConfigAutoStoresTheConfigWhenTheDefaultEncryptionModuleIsUsed_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // The settings have a passphrase and no encryption-module
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            Assert.That(Directory.GetFiles(this.TARGETFOLDER, "*.aes"), Is.Not.Empty, "The backup should be encrypted with the default module");

            var configResponse = await httpClient.PostAsync($"/api/v1/backup/{backupId}/restore-task-config", null).ConfigureAwait(false);
            configResponse.EnsureSuccessStatusCode();
            var storedConfig = await configResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions).ConfigureAwait(false);
            Assert.That(storedConfig.ValueKind == JsonValueKind.Array ? storedConfig.GetArrayLength() : -1, Is.EqualTo(1),
                $"The backup did not store its task configuration: {storedConfig}");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The old UI lists the files of one version to choose what to restore. The all-versions option
    /// of the backup or the server must not turn that into a list of every version, or it shows
    /// files that the restore of the version then leaves out (#5055).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task FileListOfOneVersionIgnoresTheAllVersionsSetting_Async()
    {
        var backupPassphrase = "integration-passphrase";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "kept.txt"), "kept");
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "deleted.txt"), "deleted");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, backupPassphrase,
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "all-versions", Value = "true" }]).ConfigureAwait(false);

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            File.Delete(Path.Combine(this.DATAFOLDER, "deleted.txt"));
            await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var listFilesetsResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            listFilesetsResponse.EnsureSuccessStatusCode();
            var listFilesets = await listFilesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false)
                               ?? throw new InvalidOperationException("list-filesets response was empty");
            Assert.That(listFilesets.Data, Has.Count.EqualTo(2));
            var latest = listFilesets.Data!.OrderByDescending(fileset => fileset.Time).First().Time.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            var folderFilter = Uri.EscapeDataString("@" + Util.AppendDirSeparator(this.DATAFOLDER));

            async Task<string[]> ListFileNamesAsync(string query)
            {
                var response = await httpClient.GetAsync($"/api/v1/backup/{backupId}/files?prefix-only=false&folder-contents=true&filter={folderFilter}&{query}").ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
                var files = JsonDocument.Parse(body).RootElement.EnumerateObject()
                    .Single(p => string.Equals(p.Name, "Files", StringComparison.OrdinalIgnoreCase)).Value;
                return files.EnumerateArray()
                    .Select(f => f.EnumerateObject().Single(p => string.Equals(p.Name, "Path", StringComparison.OrdinalIgnoreCase)).Value.GetString()!)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Select(n => n!)
                    .ToArray();
            }

            // The latest version, which is what the restore of that version gives back
            Assert.That(await ListFileNamesAsync($"time={Uri.EscapeDataString(latest)}").ConfigureAwait(false), Is.EquivalentTo(new[] { "kept.txt" }));

            // Asking for every version still lists the deleted file
            Assert.That(await ListFileNamesAsync("all-versions=true").ConfigureAwait(false), Does.Contain("deleted.txt"));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A scheduled run that is due while the server is paused, as it is for a while after a start,
    /// waits in the queue. If the schedule is removed in the meantime, the run is no longer wanted
    /// and must not start when the server resumes (#5045). A run whose schedule is kept still starts.
    /// </summary>
    [Test]
    [Category("Integration")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task QueuedScheduledRunStartsOnlyWhileItIsScheduled_Async(bool removeSchedule)
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sample content");
        Directory.CreateDirectory(this.TARGETFOLDER);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var queueRunner = (IQueueRunnerService)Webserver.Provider.GetService(typeof(IQueueRunnerService))!;
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();

            var backup = new BackupAndScheduleInputDto.BackupInputDto
            {
                Name = $"Scheduled backup {Guid.NewGuid():N}",
                Description = "Integration test backup",
                TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                Sources = new[] { this.DATAFOLDER },
                Settings = new[] { new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = "integration-passphrase" } },
                Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                Metadata = new Dictionary<string, string>()
            };
            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", new BackupAndScheduleInputDto
            {
                Backup = backup,
                Schedule = new BackupAndScheduleInputDto.ScheduleInputDto { Time = DateTime.UtcNow.AddHours(-1), Repeat = "1D" }
            }, JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var backupId = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))!.ID;

            // The run is overdue, so the scheduler queues it while the server is paused
            var stopwatch = Stopwatch.StartNew();
            while (!queueRunner.GetCurrentTasks().Any(t => t.BackupID == backupId))
            {
                if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                    Assert.Fail("The scheduler did not queue the overdue run");
                await Task.Delay(100).ConfigureAwait(false);
            }

            if (removeSchedule)
            {
                var updateResponse = await httpClient.PutAsJsonAsync($"/api/v1/backup/{backupId}", new BackupAndScheduleInputDto { Backup = backup }, JsonOptions).ConfigureAwait(false);
                updateResponse.EnsureSuccessStatusCode();
            }

            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();

            stopwatch.Restart();
            while (queueRunner.GetCurrentTasks().Count > 0 || queueRunner.GetCurrentTask() != null)
            {
                if (stopwatch.Elapsed > TimeSpan.FromMinutes(1))
                    Assert.Fail("The queue did not empty");
                await Task.Delay(100).ConfigureAwait(false);
            }

            if (removeSchedule)
                Assert.That(Directory.GetFiles(this.TARGETFOLDER), Is.Empty, "The run of the removed schedule backed up");
            else
                Assert.That(Directory.GetFiles(this.TARGETFOLDER, "*.dlist.*"), Has.Length.EqualTo(1), "The scheduled run did not back up");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the task is no longer current, so its result has been stored.
    /// </summary>
    private static async Task WaitForTaskResultAsync(long taskId)
    {
        var queueRunner = (IQueueRunnerService)Webserver.Provider.GetService(typeof(IQueueRunnerService))!;
        var stopwatch = Stopwatch.StartNew();
        while (queueRunner.GetCurrentTask()?.TaskID == taskId)
        {
            if (stopwatch.Elapsed > TimeSpan.FromMinutes(1))
                throw new TimeoutException($"Task {taskId} is still current");
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The server tries the ports it is given in turn when one cannot be used. A port that the
    /// system refuses (Windows reserves ranges of ports for Hyper-V, WSL and Docker) made the
    /// default localhost binding fail with an error that was not recognized, so the server
    /// stopped instead of trying the next port (#7330).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ServerMovesOnFromAPortItIsNotAllowedToUse_Async()
    {
        int refused;
        if (OperatingSystem.IsWindows())
        {
            // A port in a range Windows has excluded, as in the issue. Listing the ranges does not
            // need administrator rights, but adding one does, so the test uses one that is there.
            var reserved = GetExcludedPort();
            if (reserved == null)
                Assert.Ignore("Windows has no excluded port range for both IPv4 and IPv6 here");
            refused = reserved!.Value;
        }
        else
        {
            // A privileged port is refused to a user that is not root
            refused = 1;
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                probe.Bind(new IPEndPoint(IPAddress.Loopback, refused));
                Assert.Ignore("Port 1 can be used here (running as root?), so it is not refused");
            }
            catch (SocketException)
            {
            }
        }

        var next = GetFreeTcpPort();

        // The default interface binds localhost on both IPv4 and IPv6, as the tray icon does
        await WithAuthenticatedServerAsync(httpClient =>
        {
            Assert.That(Webserver.Port, Is.EqualTo(next), "The server did not move on to the next port");
            return Task.CompletedTask;
        }, ports: $"{refused},{next}", listenInterface: "loopback").ConfigureAwait(false);
    }

    /// <summary>
    /// Finds a TCP port that Windows has excluded for both IPv4 and IPv6, as listed by
    /// <c>netsh interface ipvN show excludedportrange</c>.
    /// </summary>
    /// <returns>The port, or <c>null</c> if there is none.</returns>
    private static int? GetExcludedPort()
    {
        static List<(int Start, int End)> Ranges(string family)
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", $"interface {family} show excludedportrange protocol=tcp")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            // The headers are localized, the rows are two numbers
            return output
                .Split('\n')
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(parts => parts.Length >= 2 && int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _))
                .Select(parts => (int.Parse(parts[0]), int.Parse(parts[1])))
                .ToList();
        }

        var v6 = Ranges("ipv6");
        return Ranges("ipv4")
            .SelectMany(r => Enumerable.Range(r.Start, r.End - r.Start + 1))
            .Where(port => port > 1024 && v6.Any(r => port >= r.Start && port <= r.End))
            .Select(port => (int?)port)
            .FirstOrDefault();
    }

    /// <summary>
    /// A destination folder that is already there is the desired outcome of an
    /// automatic creation, the way the backend manager treats it. These tests use a
    /// backend that reports the folder as missing and then reports it as already
    /// existing, which is what happens when the folder appears between the test and
    /// the create.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task DestinationAutoCreateAcceptsExistingFolder_Async()
    {
        FolderExistsBackend.Reset();
        BackendLoader.AddBackend(new FolderExistsBackend());

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var response = await httpClient.PostAsJsonAsync(
                "/api/v1/remoteoperation/test?autocreate=true",
                new { path = "folderexists://existing" },
                JsonOptions).ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(response.IsSuccessStatusCode, Is.True,
                $"Testing a destination that is already there should succeed; got {(int)response.StatusCode}: {body}");
            Assert.That(FolderExistsBackend.CreateFolderCalls, Is.EqualTo(1), "The folder should have been created once");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DestinationAutoCreateAcceptsExistingFolderV2_Async()
    {
        FolderExistsBackend.Reset();
        BackendLoader.AddBackend(new FolderExistsBackend());

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new DestinationTestRequestDto
            {
                DestinationUrl = "folderexists://existing",
                Options = new Dictionary<string, string>(),
                AutoCreate = true
            };

            var response = await httpClient.PostAsJsonAsync("/api/v2/destination/test", request, JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<DestinationTestResponseDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("destination/test response was empty");

            Assert.That(result.Success, Is.True, $"Testing a destination that is already there should succeed; got {result.StatusCode}: {result.Error}");
            Assert.That(result.StatusCode, Is.EqualTo("OK"));
            // The client reads the folder state from the payload, so the test has to
            // continue after the folder was reported as existing
            Assert.That(result.Data, Is.Not.Null, "The folder state should be reported");
            Assert.That(result.Data!.FolderExists, Is.True);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The folder of a restore destination is only created when that is asked for
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task RestoreDestinationTestCreatesAMissingFolder_Async()
    {
        var folder = Path.Combine(BASEFOLDER, "missing-restore-destination");
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<DestinationTestResponseDto> TestAsync(bool autoCreate, bool readOnlyTest)
            {
                var request = new DestinationTestRequestDto
                {
                    DestinationUrl = "file://" + folder,
                    DestinationType = RemoteDestinationType.RestoreDestinationProvider,
                    AutoCreate = autoCreate,
                    ReadOnlyTest = readOnlyTest,
                    Options = new Dictionary<string, string>()
                };
                var response = await httpClient.PostAsJsonAsync("/api/v2/destination/test", request, JsonOptions).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<DestinationTestResponseDto>(JsonOptions).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("destination/test response was empty");
            }

            Assert.That((await TestAsync(false, false).ConfigureAwait(false)).StatusCode, Is.EqualTo("missing-folder"));
            Assert.That((await TestAsync(true, true).ConfigureAwait(false)).Success, Is.False, "A read-only test does not create the folder");
            Assert.That(Directory.Exists(folder), Is.False);

            var result = await TestAsync(true, false).ConfigureAwait(false);
            Assert.That(result.Success, Is.True, $"got {result.StatusCode}: {result.Error}");
            Assert.That(Directory.GetFileSystemEntries(folder), Is.Empty, "The folder is there, without the file of the test");

            Directory.Delete(folder);
            var v1 = await httpClient.PostAsJsonAsync("/api/v1/remoteoperation/test?autocreate=true&type=RestoreDestinationProvider", new { path = "file://" + folder }, JsonOptions).ConfigureAwait(false);
            Assert.That(v1.IsSuccessStatusCode, Is.True, await v1.Content.ReadAsStringAsync().ConfigureAwait(false));
            Assert.That(Directory.Exists(folder));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DestinationTestIgnoresTestFileOfAnotherTestV2_Async()
    {
        // The folder only holds the test file of another test of the same destination
        // that is still running, so it should still be reported as empty
        var folder = Path.Combine(BASEFOLDER, "destination-with-test-file");
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        var otherTestFile = Path.Combine(folder,
            Library.Utility.BackendExtensions.TEST_FILE_PREFIX + "othertest" + Library.Utility.BackendExtensions.TEST_FILE_EXTENSION);
        File.WriteAllText(otherTestFile, Library.Utility.BackendExtensions.TEST_FILE_CONTENT);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new DestinationTestRequestDto
            {
                DestinationUrl = "file://" + folder,
                Options = new Dictionary<string, string>(),
                AutoCreate = false
            };

            var response = await httpClient.PostAsJsonAsync("/api/v2/destination/test", request, JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<DestinationTestResponseDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("destination/test response was empty");

            Assert.That(result.Success, Is.True, $"The test should succeed; got {result.StatusCode}: {result.Error}");
            Assert.That(result.Data, Is.Not.Null, "The folder state should be reported");
            Assert.That(result.Data!.FolderIsEmpty, Is.True, "A test file of another test should not count as a file in the folder");
            Assert.That(File.Exists(otherTestFile), Is.True, "The test file of the other test should be left alone");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DestinationTestReportsAnUnsupportedSchemeV2_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new DestinationTestRequestDto
            {
                DestinationUrl = "nosuchbackend://folder",
                Options = new Dictionary<string, string>(),
                AutoCreate = false
            };

            var response = await httpClient.PostAsJsonAsync("/api/v2/destination/test", request, JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<DestinationTestResponseDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("destination/test response was empty");

            Assert.That(result.Success, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo("BackendNotSupported"), $"Got {result.StatusCode}: {result.Error}");
            Assert.That(result.Error, Does.Contain("nosuchbackend://folder"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DestinationTestDoesNotCreateWhenReadOnly_Async()
    {
        FolderExistsBackend.Reset();
        BackendLoader.AddBackend(new FolderExistsBackend());

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var response = await httpClient.PostAsJsonAsync(
                "/api/v1/remoteoperation/test?autocreate=true&readOnlyTest=true",
                new { path = "folderexists://existing" },
                JsonOptions).ConfigureAwait(false);

            Assert.That(response.IsSuccessStatusCode, Is.False, "A read-only test of a missing folder should fail");
            Assert.That(FolderExistsBackend.CreateFolderCalls, Is.EqualTo(0), "A read-only test should not create anything");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A sync job has its own database schema and result type, but is shown in the same
    /// places as a backup. The last run must be reported through the sync metadata keys,
    /// and the result of the run must be readable from the job log.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task SyncJobReportsLastRunAndLogs_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sync sample");
        File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "empty.md"), Array.Empty<byte>());
        Directory.CreateDirectory(this.TARGETFOLDER);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = $"API integration sync {Guid.NewGuid():N}",
                    Description = "Integration test sync",
                    OperationType = Duplicati.Server.Serialization.OperationType.Sync,
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[]
                    {
                        // The server validation looks for the setting with the leading dashes
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "--no-encryption", Value = "true" },
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "snapshot-policy", Value = "Off" }
                    },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };

            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var backupId = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                ?? throw new InvalidOperationException("Sync job creation did not return an ID");

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            Assert.That(File.Exists(Path.Combine(this.TARGETFOLDER, "sample.txt")), Is.True, "The sync should have copied the file");
            Assert.That(File.Exists(Path.Combine(this.TARGETFOLDER, "empty.md")), Is.True, "The sync should have copied the empty file");

            var backupResponse = await httpClient.GetAsync($"/api/v1/backup/{backupId}").ConfigureAwait(false);
            backupResponse.EnsureSuccessStatusCode();
            var backup = await backupResponse.Content.ReadFromJsonAsync<BackupGet.GetBackupResultDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Backup retrieval response was empty");

            var metadata = backup.Backup.Metadata ?? new Dictionary<string, string>();
            foreach (var key in new[] { "LastSyncStarted", "LastSyncFinished", "LastSyncDuration", "SourceFilesCount", "SourceFilesSize", "SourceSizeString" })
                Assert.That(metadata.ContainsKey(key), Is.True, $"The key {key} should be written for a sync job");
            foreach (var key in new[] { "LastBackupStarted", "LastBackupFinished", "LastBackupDuration" })
                Assert.That(metadata.ContainsKey(key), Is.False, $"The backup key {key} should not be written for a sync job");
            Assert.That(metadata["SourceFilesCount"], Is.EqualTo("2"));

            var logResponse = await httpClient.GetAsync($"/api/v1/backup/{backupId}/log?pagesize=25").ConfigureAwait(false);
            Assert.That(logResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The log of a sync job should be readable");
            var log = await logResponse.Content.ReadFromJsonAsync<List<Dictionary<string, JsonElement>>>(JsonOptions).ConfigureAwait(false);
            Assert.That(log, Is.Not.Null.And.Count.EqualTo(1), "A sync run should write one result entry to the log");
            Assert.That(log![0]["Type"].GetString(), Is.EqualTo("Result"));
            using (var resultJson = JsonDocument.Parse(log[0]["Message"].GetString()!))
            {
                Assert.That(resultJson.RootElement.GetProperty("MainOperation").GetString(), Is.EqualTo("Sync"));
                Assert.That(resultJson.RootElement.GetProperty("FilesUploaded").GetInt64(), Is.EqualTo(2));
            }

            var remoteLogResponse = await httpClient.GetAsync($"/api/v1/backup/{backupId}/remotelog?pagesize=25").ConfigureAwait(false);
            Assert.That(remoteLogResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The remote log of a sync job should be readable");
            var remoteLog = await remoteLogResponse.Content.ReadFromJsonAsync<List<Dictionary<string, JsonElement>>>(JsonOptions).ConfigureAwait(false);
            // The sync handler does not currently record its remote operations in the
            // database, so only the request succeeding is verified, not the contents
            Assert.That(remoteLog, Is.Not.Null, "The remote log of a sync job should be a list");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A sync job with snapshot folders lists one version per run, browses a version under
    /// the original source path and restores an older version through the same endpoints
    /// the restore of a backup uses. Operations that need a backup database are still
    /// refused (forum topic 22782), and the sync database still works afterwards.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task SyncJobListsAndRestoresSnapshots_Async()
    {
        var samplePath = Path.Combine(this.DATAFOLDER, "sample.txt");
        File.WriteAllText(samplePath, "First version");
        Directory.CreateDirectory(this.TARGETFOLDER);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var extensions = await GetApiExtensionsAsync(httpClient).ConfigureAwait(false);
            Assert.That(extensions, Does.Contain(SystemInfoProvider.SyncSnapshotsExtension),
                "System info should advertise snapshot folders for Sync jobs");
            Assert.That(extensions, Does.Contain(SystemInfoProvider.SyncRestoreExtension),
                "System info should advertise that Sync jobs can be restored");

            var request = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = $"API integration sync {Guid.NewGuid():N}",
                    Description = "Integration test sync",
                    OperationType = Duplicati.Server.Serialization.OperationType.Sync,
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[]
                    {
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "--no-encryption", Value = "true" },
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "snapshot-policy", Value = "Off" },
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "--" + Duplicati.Library.Main.Options.SYNC_SNAPSHOT_FOLDERS_OPTION, Value = "true" }
                    },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };

            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var backupId = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                ?? throw new InvalidOperationException("Sync job creation did not return an ID");

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            File.WriteAllText(samplePath, "Second version");
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            // The restore page starts by listing the versions: one per snapshot, newest first
            var listFilesetsResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            var listFilesetsBody = await listFilesetsResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(listFilesetsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listFilesetsBody);
            string olderTime;
            using (var listFilesets = JsonDocument.Parse(listFilesetsBody))
            {
                Assert.That(listFilesets.RootElement.GetProperty("Success").GetBoolean(), Is.True, listFilesetsBody);
                var versions = listFilesets.RootElement.GetProperty("Data").EnumerateArray().ToArray();
                Assert.That(versions, Has.Length.EqualTo(2), listFilesetsBody);
                Assert.That(versions[0].GetProperty("Version").GetInt64(), Is.EqualTo(0), listFilesetsBody);
                olderTime = versions[1].GetProperty("Time").GetDateTime().ToUniversalTime().ToString("o");
            }

            // The file tree starts at the source folder, as it does for a backup
            var sourceFolder = Duplicati.Library.Common.IO.Util.AppendDirSeparator(this.DATAFOLDER);
            var rootResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-folder", new ListFolderContentRequestDto { BackupId = backupId, Paths = null, Time = olderTime, PageSize = 1000, Page = 0 }, JsonOptions).ConfigureAwait(false);
            var rootBody = await rootResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(rootResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), rootBody);
            using (var root = JsonDocument.Parse(rootBody))
                Assert.That(root.RootElement.GetProperty("Data").EnumerateArray().Select(x => x.GetProperty("Path").GetString()), Is.EqualTo(new[] { sourceFolder }), rootBody);

            var folderResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-folder", new ListFolderContentRequestDto { BackupId = backupId, Paths = new[] { sourceFolder }, Time = olderTime, PageSize = 1000, Page = 0 }, JsonOptions).ConfigureAwait(false);
            var folderBody = await folderResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            using (var folder = JsonDocument.Parse(folderBody))
                Assert.That(folder.RootElement.GetProperty("Data").EnumerateArray().Select(x => x.GetProperty("Path").GetString()), Does.Contain(samplePath), folderBody);

            // Restore the older version of the folder, the way the restore page asks for it
            if (Directory.Exists(this.RESTOREFOLDER))
                Directory.Delete(this.RESTOREFOLDER, true);
            var restoreResponse = await httpClient.PostAsJsonAsync(
                $"/api/v1/backup/{backupId}/restore",
                new RestoreInputDto(new[] { sourceFolder + "*" }, null, null, olderTime, this.RESTOREFOLDER, true, false, false, null, null),
                JsonOptions).ConfigureAwait(false);
            var restoreBody = await restoreResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(restoreResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), restoreBody);
            var restoreTask = await restoreResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Restore did not return a task");
            await WaitForTaskCompletionAsync(httpClient, restoreTask.ID).ConfigureAwait(false);
            await AssertTaskCompletedAsync(httpClient, restoreTask.ID).ConfigureAwait(false);
            Assert.That(File.ReadAllText(Path.Combine(this.RESTOREFOLDER, "sample.txt")), Is.EqualTo("First version"));

            // Operations that need a backup database are still refused
            var verifyResponse = await httpClient.PostAsync($"/api/v1/backup/{backupId}/verify", null).ConfigureAwait(false);
            var verifyBody = await verifyResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(verifyResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), verifyBody);
            using (var verify = JsonDocument.Parse(verifyBody))
                Assert.That(GetStringProperty(verify.RootElement, "helpId"), Is.EqualTo("SyncJobNotSupported"), verifyBody);

            // Listing and restoring did not damage the sync database
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Deleting the remote files of a job removes the backup volumes at the destination. A
    /// sync job has no volumes there, only the copied files, so the option is ignored: the
    /// job is deleted and the copy is kept, including files that look like backup volumes,
    /// as when a backup folder is synced (forum topic 22782).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task SyncJobCanBeDeletedWithItsRemoteFiles_Async()
    {
        const string volumeLikeName = "duplicati-20260101T000000Z.dlist.zip";
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Sync sample");
        File.WriteAllText(Path.Combine(this.DATAFOLDER, volumeLikeName), "Synced backup volume");
        Directory.CreateDirectory(this.TARGETFOLDER);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var request = new BackupAndScheduleInputDto
            {
                Backup = new BackupAndScheduleInputDto.BackupInputDto
                {
                    Name = $"API integration sync {Guid.NewGuid():N}",
                    Description = "Integration test sync",
                    OperationType = Duplicati.Server.Serialization.OperationType.Sync,
                    TargetURL = BuildFileBackendUrl(this.TARGETFOLDER),
                    Sources = new[] { this.DATAFOLDER },
                    Settings = new[]
                    {
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "--no-encryption", Value = "true" },
                        new BackupAndScheduleInputDto.SettingInputDto { Name = "snapshot-policy", Value = "Off" }
                    },
                    Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                    Metadata = new Dictionary<string, string>()
                }
            };

            var createResponse = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
            createResponse.EnsureSuccessStatusCode();
            var backupId = (await createResponse.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false))?.ID
                ?? throw new InvalidOperationException("Sync job creation did not return an ID");

            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            Assert.That(File.Exists(Path.Combine(this.TARGETFOLDER, volumeLikeName)), Is.True, "The sync should have copied the file");

            var deleteResponse = await httpClient.DeleteAsync($"/api/v1/backup/{backupId}?delete-remote-files=true&delete-local-db=true").ConfigureAwait(false);
            deleteResponse.EnsureSuccessStatusCode();
            var delete = await deleteResponse.Content.ReadFromJsonAsync<DeleteBackupOutputDto>(JsonOptions).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("Delete response was empty");
            Assert.That(delete.ID, Is.Not.Null, $"{delete.Status}: {delete.Reason}");

            var state = await WaitForTaskToFinishAsync(httpClient, delete.ID!.Value).ConfigureAwait(false);
            Assert.That(state.Status, Is.EqualTo("Completed").IgnoreCase, state.ErrorMessage);

            var backupResponse = await httpClient.GetAsync($"/api/v1/backup/{backupId}").ConfigureAwait(false);
            Assert.That(backupResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "The sync job should be deleted");
            Assert.That(File.Exists(Path.Combine(this.TARGETFOLDER, "sample.txt")), Is.True, "The synced copy should be kept");
            Assert.That(File.Exists(Path.Combine(this.TARGETFOLDER, volumeLikeName)), Is.True, "The synced copy should be kept");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DeleteAllNotificationsRemovesEveryNotificationInOneRequest_Async()
    {
        // Repeated warnings can leave thousands of notifications, and dismissing them one request
        // at a time floods the browser (#4719)
        const int count = 200;

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // The server may have registered notifications of its own when it started
            var existing = await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false);
            RegisterNotifications(count);

            var before = await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false);
            Assert.That(before, Has.Count.EqualTo(existing!.Count + count));
            var stateBefore = await GetServerStateAsync(httpClient).ConfigureAwait(false);
            Assert.That(stateBefore.GetProperty("HasWarning").GetBoolean(), Is.True);

            var response = await httpClient.DeleteAsync("/api/v1/notifications").ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Deleting all notifications should succeed");

            var after = await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false);
            Assert.That(after, Is.Empty, "All notifications should be deleted");

            var stateAfter = await GetServerStateAsync(httpClient).ConfigureAwait(false);
            Assert.That(stateAfter.GetProperty("HasWarning").GetBoolean(), Is.False, "No unacknowledged warning should be left");
            Assert.That(stateAfter.GetProperty("LastNotificationUpdateID").GetInt64() - stateBefore.GetProperty("LastNotificationUpdateID").GetInt64(),
                Is.EqualTo(1), "Deleting all notifications should signal one notification update");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task DeleteNotificationRemovesOnlyThatNotification_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            RegisterNotifications(3);

            var notifications = (await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false))!;
            var removed = notifications.Single(x => x.Title == "Warning 1").ID;

            var response = await httpClient.DeleteAsync($"/api/v1/notification/{removed}").ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var after = await httpClient.GetFromJsonAsync<List<NotificationDto>>("/api/v1/notifications", JsonOptions).ConfigureAwait(false);
            Assert.That(after!.Select(x => x.ID), Is.EquivalentTo(notifications.Where(x => x.ID != removed).Select(x => x.ID)));

            var missing = await httpClient.DeleteAsync($"/api/v1/notification/{removed}").ConfigureAwait(false);
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "Deleting a notification that is gone should report it as not found");
        }).ConfigureAwait(false);
    }

    private static void RegisterNotifications(int count)
    {
        var connection = (Duplicati.Server.Database.Connection?)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))
            ?? throw new InvalidOperationException("The server has no database connection");
        for (var i = 0; i < count; i++)
            connection.RegisterNotification(Duplicati.Server.Serialization.NotificationType.Warning, $"Warning {i}", $"Message {i}",
                null, null, "backup:show-log", null, null, null, (self, all) => self);
    }

    private static async Task<JsonElement> GetServerStateAsync(HttpClient httpClient)
    {
        using var doc = JsonDocument.Parse(await httpClient.GetStringAsync("/api/v1/serverstate").ConfigureAwait(false));
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Changing the password resets the JWT signing key and drops all token families,
    /// so tokens issued before the change stop working right away, without a restart.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ChangingThePasswordInvalidatesExistingTokens_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };
            var connection = (Duplicati.Server.Database.Connection?)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection))
                ?? throw new InvalidOperationException("The server has no database connection");

            var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("RefreshToken_", StringComparison.Ordinal) && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)).Split(';')[0];
            var tokens = await login.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false);
            var oldJwtConfig = connection.ApplicationSettings.JWTConfig;

            using var oldSocket = await ConnectAuthenticatedWebsocketAsync(httpClient.BaseAddress!, tokens!.AccessToken!).ConfigureAwait(false);

            var change = await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string> { ["server-passphrase"] = "new-integration-test-password" }).ConfigureAwait(false);
            change.EnsureSuccessStatusCode();

            Assert.That(connection.ApplicationSettings.JWTConfig, Is.Not.Null.And.Not.EqualTo(oldJwtConfig), "The JWT config should be replaced");
            Assert.That(await ReadUntilClosedAsync(oldSocket).ConfigureAwait(false), Is.EqualTo((System.Net.WebSockets.WebSocketCloseStatus)4401), "A websocket authenticated before the change should be closed");

            using var oldAccess = new HttpRequestMessage(HttpMethod.Get, "/api/v1/serverstate");
            oldAccess.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens!.AccessToken);
            Assert.That((await client.SendAsync(oldAccess).ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "An access token from before the change should be rejected");

            var callerAccess = await httpClient.GetAsync("/api/v1/serverstate").ConfigureAwait(false);
            Assert.That(callerAccess.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "The token used to change the password should be rejected too");

            using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { nonce = tokens.RefreshNonce }) };
            refresh.Headers.Add("Cookie", cookie);
            Assert.That((await client.SendAsync(refresh).ConfigureAwait(false)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "A refresh token from before the change should be rejected");

            var oldPassword = await client.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions).ConfigureAwait(false);
            Assert.That(oldPassword.IsSuccessStatusCode, Is.False, "The old password should no longer log in");

            await AuthenticateAsync(httpClient, "new-integration-test-password").ConfigureAwait(false);
            var afterLogin = await httpClient.GetAsync("/api/v1/serverstate").ConfigureAwait(false);
            Assert.That(afterLogin.StatusCode, Is.EqualTo(HttpStatusCode.OK), "A login with the new password should work");

            // The websocket authenticator is long-lived, so it must also validate with the new key
            using var newSocket = await ConnectAuthenticatedWebsocketAsync(httpClient.BaseAddress!, httpClient.DefaultRequestHeaders.Authorization!.Parameter!).ConfigureAwait(false);
            await newSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The tray icon follows the server state over the websocket the server offers, rather
    /// than with a long poll, and takes the state as the server sends it there (issue #5273)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheTrayIconFollowsTheServerStateOverTheWebsocket_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var messages = new ConcurrentQueue<Library.Logging.LogEntry>();
            using var scope = Library.Logging.Log.StartScope(messages.Enqueue);

            var passwords = await Duplicati.GUI.TrayIcon.PasswordStorageHelper.CreateAsync($"{httpClient.BaseAddress}", true, "integration-test-password",
                Duplicati.GUI.TrayIcon.Program.PasswordSource.SuppliedPassword, new Dictionary<string, string?>()).ConfigureAwait(false);
            using var tray = new Duplicati.GUI.TrayIcon.HttpServerConnection(null, Duplicati.GUI.TrayIcon.Program.PasswordSource.SuppliedPassword,
                false, "", false, new Dictionary<string, string?>(), passwords);

            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tray.OnStatusUpdated = status =>
            {
                if (status.ProgramState == Duplicati.Server.Serialization.LiveControlState.Paused)
                    paused.TrySetResult();
                return Task.CompletedTask;
            };

            // Wait for the tray to set up the websocket, then change the state
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!messages.Any(x => x.Id == "TrayIconWebsocketConnected" || x.Id == "TrayIconWebsocketUnavailable") && DateTime.UtcNow < deadline)
                await Task.Delay(100).ConfigureAwait(false);

            Assert.That(messages.Where(x => x.Id == "TrayIconWebsocketUnavailable").Select(x => x.FormattedMessage), Is.Empty, "the tray should not fall back to the long poll");
            Assert.That(messages.Any(x => x.Id == "TrayIconWebsocketConnected"), Is.True, "the tray should set up the websocket");

            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Assert.That(tray.Status.ProgramState, Is.EqualTo(Duplicati.Server.Serialization.LiveControlState.Paused));

            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a notifications websocket and authenticates it with the token, failing the test if it is rejected
    /// </summary>
    private static async Task<System.Net.WebSockets.ClientWebSocket> ConnectAuthenticatedWebsocketAsync(Uri baseAddress, string token)
    {
        var socket = new System.Net.WebSockets.ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{baseAddress.Authority}/notifications"), CancellationToken.None).ConfigureAwait(false);
        await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Version = 1, Token = token })), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);

        var buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
        Assert.That(result.MessageType, Is.EqualTo(System.Net.WebSockets.WebSocketMessageType.Text), $"The websocket was closed: {result.CloseStatus} {result.CloseStatusDescription}");
        using var reply = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
        Assert.That(reply.RootElement.GetProperty("Success").GetBoolean(), Is.True, $"The websocket rejected the token: {reply.RootElement}");
        return socket;
    }

    /// <summary>
    /// Reads from the websocket until the server closes it, returning the close status
    /// </summary>
    private static async Task<System.Net.WebSockets.WebSocketCloseStatus?> ReadUntilClosedAsync(System.Net.WebSockets.ClientWebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                return result.CloseStatus;
        }
    }

    /// <summary>
    /// The refresh token cookie was set for the domain the request named in its Host header.
    /// Behind a reverse proxy that does not pass the Host header on, that is the address of
    /// the server, not the name the browser uses, so the browser rejected the cookie, every
    /// refresh failed, and the login looped (issue #6042). A cookie without a domain is for
    /// the host the browser asked, whatever the server sees.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheRefreshCookieHasNoDomain_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // Handle the cookies here, to see what the server sets
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };

            static string RefreshCookie(HttpResponseMessage response)
            {
                var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
                var set = cookies
                    .Where(c => c.StartsWith("RefreshToken_", StringComparison.Ordinal))
                    .Where(c => !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.That(set, Has.Count.EqualTo(1), $"one refresh cookie should be set: {string.Join(" | ", cookies)}");
                Assert.That(set[0], Does.Not.Contain("domain=").IgnoreCase, "the refresh cookie should have no domain");
                return set[0].Split(';')[0];
            }

            var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var cookie = RefreshCookie(login);
            var tokens = await login.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false);

            // The cookie works for a refresh, which sets a new one the same way
            using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { nonce = tokens!.RefreshNonce }) };
            refresh.Headers.Add("Cookie", cookie);
            var refreshed = await client.SendAsync(refresh).ConfigureAwait(false);
            refreshed.EnsureSuccessStatusCode();
            RefreshCookie(refreshed);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A browser can send a refresh and never get the answer, for example when the computer
    /// goes to sleep, and then send the same refresh token again. The server has already moved
    /// the token family one step on, so it accepts a token that is one step behind for a short
    /// while instead of logging the user out (issue #5508). A token two steps behind is still
    /// treated as a re-used token.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ARefreshTokenOneStepBehindIsAccepted_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };

            var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { password = "integration-test-password", rememberMe = true }, JsonOptions).ConfigureAwait(false);
            login.EnsureSuccessStatusCode();
            var cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("RefreshToken_", StringComparison.Ordinal) && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)).Split(';')[0];
            var nonce = (await login.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false))!.RefreshNonce;

            async Task<HttpStatusCode> RefreshAsync()
            {
                using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { nonce }) };
                refresh.Headers.Add("Cookie", cookie);
                return (await client.SendAsync(refresh).ConfigureAwait(false)).StatusCode;
            }

            Assert.That(await RefreshAsync().ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK), "The first refresh should be accepted");
            Assert.That(await RefreshAsync().ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK), "The same token again, one step behind, should be accepted");
            Assert.That(await RefreshAsync().ConfigureAwait(false), Is.EqualTo(HttpStatusCode.Unauthorized), "The same token two steps behind should be rejected");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The server opened, created or upgraded its database before it checked that no other
    /// server was running. Two servers started at the same time, such as from two startup
    /// entries, then upgraded the same database at once, and the one that failed copied its
    /// copy of the old database back over it (forum 22694: "no such column: OperationType").
    /// A second server must stop before it touches the database.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ASecondServerDoesNotTouchTheDatabaseAsync()
    {
        // The test holds the instance lock and starts the second server in its own process.
        // On Linux and macOS the lock is a POSIX record lock (lockf), which belongs to the
        // process, so a second lock from the same process does not conflict and the server
        // would start. On Windows the lock is a file opened with FileShare.None, which
        // conflicts within one process as well. The order checked here is the same everywhere.
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("The instance lock does not conflict within one process outside Windows.");

        var serverDataFolder = Path.Combine(BASEFOLDER, $"server-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(serverDataFolder);
        var databasePath = Path.Combine(serverDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);

        var previousDataFolderEnv = Environment.GetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME);
        Environment.SetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME, serverDataFolder);
        var portableModeEnvName = $"{AutoUpdateSettings.AppName}__{DataFolderManager.PORTABLE_MODE_OPTION.Replace('-', '_')}".ToUpperInvariant();
        var previousPortableModeEnv = Environment.GetEnvironmentVariable(portableModeEnvName);
        Environment.SetEnvironmentVariable(portableModeEnvName, "false");

        try
        {
            // The server that is already running
            using var running = new SingleInstance(serverDataFolder);
            Assert.That(running.IsFirstInstance, Is.True);

            // Any origin but the server itself, so that the second server throws instead of exiting the process
            var applicationSettings = new ApplicationSettings { Origin = "Test" };
            string[] serverArgs =
            [
                $"--{WebServerLoader.OPTION_PORT}={GetFreeTcpPort()}",
                $"--{WebServerLoader.OPTION_INTERFACE}=127.0.0.1",
                $"--{DataFolderManager.SERVER_DATAFOLDER_OPTION}={serverDataFolder}",
                "--webservice-api-only=true"
            ];

            Assert.ThrowsAsync<SingleInstance.MultipleInstanceException>(
                () => RunServerInBackgroundAsync(applicationSettings, serverArgs).WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.That(File.Exists(databasePath), Is.False, "The second server created or opened the database before it found the running one");
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME, previousDataFolderEnv);
            Environment.SetEnvironmentVariable(portableModeEnvName, previousPortableModeEnv);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            SafeDeleteDirectory(serverDataFolder);
        }
    }

    /// <summary>
    /// A page loaded with a refresh cookie that is no longer valid, for example from before an
    /// update, tried to refresh it, and every such attempt was logged as an error in the server
    /// log (forum 22685). It is an expected answer, so it must not be an error.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task AnInvalidRefreshCookieIsNotLoggedAsAnErrorAsync()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };
            using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { nonce = "" }) };
            refresh.Headers.Add("Cookie", $"RefreshToken_{httpClient.BaseAddress!.Port}=not-a-token");
            var response = await client.SendAsync(refresh).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            var errors = await httpClient.GetStringAsync("/api/v1/logdata/poll?level=Error&id=0&pagesize=100").ConfigureAwait(false);
            Assert.That(errors, Does.Not.Contain("Failed to refresh token"));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The exceptions that the endpoints throw for an expected answer, such as unauthorized or not
    /// found, are logged by ASP.NET as unhandled. That log category is turned off, but the event
    /// log of Windows has a filter rule of its own, which the general rule did not reach, so each
    /// of them was written to the event log as an error (forum 22685, event 1000).
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheExceptionHandlerLogsNothingAsync()
    {
        await WithAuthenticatedServerAsync(httpClient =>
        {
            var loggerFactory = (Microsoft.Extensions.Logging.ILoggerFactory)Webserver.Provider.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory))!;
            var logger = loggerFactory.CreateLogger("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware");
            Assert.That(logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Error), Is.False);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    private Task WithAuthenticatedServerAsync(Func<HttpClient, Task> testBody, string? ports = null, string listenInterface = "127.0.0.1")
        => WithAuthenticatedServerAsync(testBody, ports, listenInterface, []);

    private async Task WithAuthenticatedServerAsync(Func<HttpClient, Task> testBody, string? ports, string listenInterface, string[] extraServerArgs)
    {
        var serverPassword = "integration-test-password";
        var serverDataFolder = Path.Combine(BASEFOLDER, $"server-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(serverDataFolder);

        var previousDataFolderEnv = Environment.GetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME);
        Environment.SetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME, serverDataFolder);

        // Debug builds default to portable mode, which keeps the data next to the test assembly
        // and wins over the data folder variable. The data folder option in the server
        // arguments does not help either, as the data folder is read from the process command
        // line, so every test would share one server database.
        var portableModeEnvName = $"{AutoUpdateSettings.AppName}__{DataFolderManager.PORTABLE_MODE_OPTION.Replace('-', '_')}".ToUpperInvariant();
        var previousPortableModeEnv = Environment.GetEnvironmentVariable(portableModeEnvName);
        Environment.SetEnvironmentVariable(portableModeEnvName, "false");

        ApplicationSettings? applicationSettings = null;
        Task<int>? serverTask = null;
        Duplicati.Server.Database.Connection? serverConnection = null;

        try
        {
            applicationSettings = new ApplicationSettings();
            string[] serverArgs =
            [
                $"--{WebServerLoader.OPTION_PORT}={ports ?? GetFreeTcpPort().ToString()}",
                $"--{WebServerLoader.OPTION_INTERFACE}={listenInterface}",
                $"--{WebServerLoader.OPTION_WEBSERVICE_PASSWORD}={serverPassword}",
                $"--{DataFolderManager.SERVER_DATAFOLDER_OPTION}={serverDataFolder}",
                "--webservice-api-only=true",
                .. extraServerArgs
            ];

            ServerProgram.ServerStartedEvent.Reset();
            serverTask = RunServerInBackgroundAsync(applicationSettings, serverArgs);

            if (!ServerProgram.ServerStartedEvent.WaitOne(TimeSpan.FromSeconds(60)))
                Assert.Fail("Server did not start within the allotted time");

            // Each test gets a server database of its own, not one shared with the other tests
            Assert.That(File.Exists(Path.Combine(serverDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME)), Is.True,
                $"The server did not keep its database in the test data folder, but in {applicationSettings.DataFolder}");

            // The server does not close its database when it stops, as a process that stops exits,
            // so the test closes it to be able to remove the data folder
            serverConnection = (Duplicati.Server.Database.Connection?)Webserver.Provider.GetService(typeof(Duplicati.Server.Database.Connection));

            var port = Webserver.Port;
            var baseUri = new Uri($"http://127.0.0.1:{port}");

            using var httpClient = new HttpClient { BaseAddress = baseUri };
            await AuthenticateAsync(httpClient, serverPassword).ConfigureAwait(false);

            await testBody(httpClient).ConfigureAwait(false);

            applicationSettings.SignalApplicationExit();
            if (serverTask != null)
                Assert.That(await serverTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.EqualTo(0));
        }
        finally
        {
            if (serverTask != null && !serverTask.IsCompleted)
            {
                applicationSettings?.SignalApplicationExit();
                try
                {
                    await serverTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore shutdown errors during cleanup
                }
            }

            Environment.SetEnvironmentVariable(DataFolderManager.DATAFOLDER_ENV_NAME, previousDataFolderEnv);
            Environment.SetEnvironmentVariable(portableModeEnvName, previousPortableModeEnv);

            // Closing the connection returns it to the pool, which keeps the file open until cleared
            serverConnection?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            SafeDeleteDirectory(serverDataFolder);
            ServerProgram.ServerStartedEvent.Reset();
        }
    }

    private static async Task AuthenticateAsync(HttpClient httpClient, string password)
    {
        var response = await httpClient.PostAsJsonAsync("/api/v1/auth/login", new { password, rememberMe = true }, JsonOptions).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AccessTokenOutputDto>(JsonOptions).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Authentication response was empty");
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
    }

    /// <summary>
    /// The purge-files endpoint passes SuppressCompact on to the task as no-auto-compact, only when it is set,
    /// and only for this operation. The value given for the operation overrides the setting of the backup,
    /// and the stored settings of the backup are not changed (duplicati/ngclient#216).
    /// </summary>
    /// <param name="requestValue">The JSON value of SuppressCompact in the request, or an empty string to leave it out</param>
    /// <param name="jobNoAutoCompact">The no-auto-compact setting stored on the backup, if any</param>
    /// <param name="expectedEffective">The no-auto-compact value the purge runs with, or <c>null</c> if it is not set</param>
    [Test]
    [Category("Integration")]
    [TestCase("", null, null)]
    [TestCase("null", null, null)]
    [TestCase("true", null, true)]
    [TestCase("false", null, false)]
    [TestCase("false", "true", false)]
    [TestCase("", "true", true)]
    public async Task PurgeFilesPassesSuppressCompactToItsTaskOnly_Async(string requestValue, string? jobNoAutoCompact, bool? expectedEffective)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var provider = Webserver.Provider;
            var queueRunner = (IQueueRunnerService)provider.GetService(typeof(IQueueRunnerService))!;
            var connection = (Duplicati.Server.Database.Connection)provider.GetService(typeof(Duplicati.Server.Database.Connection))!;

            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase",
                extraSettings: jobNoAutoCompact == null
                    ? null
                    : [new BackupAndScheduleInputDto.SettingInputDto { Name = "no-auto-compact", Value = jobNoAutoCompact }]).ConfigureAwait(false);

            // Keep the task in the queue, so its options can be read before it runs
            (await httpClient.PostAsync("/api/v1/serverstate/pause", null).ConfigureAwait(false)).EnsureSuccessStatusCode();

            var path = Path.Combine(this.DATAFOLDER, "purged.txt");
            var suppressCompact = requestValue == "" ? "" : $",\"SuppressCompact\":{requestValue}";
            var body = $"{{\"BackupId\":{JsonSerializer.Serialize(backupId)},\"Filters\":[{JsonSerializer.Serialize(path)}],\"Versions\":[0,2]{suppressCompact}}}";
            var response = await httpClient.PostAsync("/api/v2/backup/purge-files",
                new StringContent(body, System.Text.Encoding.UTF8, "application/json")).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync().ConfigureAwait(false));

            var task = queueRunner.GetCurrentTasks().OfType<Runner.IRunnerData>()
                .Single(t => t.BackupID == backupId && t.Operation == Duplicati.Server.Serialization.DuplicatiOperation.PurgeFiles);

            Assert.That(task.FilterStrings, Is.EqualTo(new[] { path }));
            Assert.That(task.ExtraOptions?["version"], Is.EqualTo("0,2"));

            if (requestValue is "" or "null")
                Assert.That(task.ExtraOptions!.ContainsKey("no-auto-compact"), Is.False, "An unset SuppressCompact must not add an option");
            else
                Assert.That(Utility.ParseBool(task.ExtraOptions!["no-auto-compact"], !bool.Parse(requestValue)), Is.EqualTo(bool.Parse(requestValue)));

            // The options the task runs with: the backup's settings, then the task's own options, as Runner does
            var backup = connection.GetBackup(backupId)!;
            var options = Runner.ApplyOptions(connection, backup, Runner.GetCommonOptions(connection), false, out _);
            foreach (var option in task.ExtraOptions!)
                options[option.Key] = option.Value;

            if (expectedEffective == null)
                Assert.That(options.ContainsKey("no-auto-compact"), Is.False);
            else
                Assert.That(Utility.ParseBool(options["no-auto-compact"], !expectedEffective.Value), Is.EqualTo(expectedEffective.Value));

            // The stored settings of the backup stay as they were
            var stored = backup.Settings.Where(s => s.Name == "no-auto-compact").Select(s => s.Value).ToArray();
            Assert.That(stored, Is.EqualTo(jobNoAutoCompact == null ? Array.Empty<string>() : new[] { jobNoAutoCompact }));

            (await httpClient.PostAsync("/api/v1/serverstate/resume", null).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var stopwatch = Stopwatch.StartNew();
            while (queueRunner.GetCurrentTasks().Count > 0 || queueRunner.GetCurrentTask() != null)
            {
                if (stopwatch.Elapsed > TimeSpan.FromMinutes(1))
                    Assert.Fail("The queue did not empty");
                await Task.Delay(100).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private string BuildFileBackendUrl(string folder)
    {
        var normalized = Util.AppendDirSeparator(Path.GetFullPath(folder));
        return new Uri(normalized).AbsoluteUri;
    }

    private async Task<string> CreateBackupAsync(HttpClient httpClient, string passphrase, string? backupName = null, string? targetFolder = null, IEnumerable<BackupAndScheduleInputDto.SettingInputDto>? extraSettings = null, Dictionary<string, string>? metadata = null, string[]? sources = null)
    {
        var backupTarget = targetFolder ?? this.TARGETFOLDER;
        Directory.CreateDirectory(backupTarget);

        var settings = new[]
        {
            new BackupAndScheduleInputDto.SettingInputDto { Name = "passphrase", Value = passphrase },
            new BackupAndScheduleInputDto.SettingInputDto { Name = "dblock-size", Value = "1mb" },
            new BackupAndScheduleInputDto.SettingInputDto { Name = "blocksize", Value = "50kb" },
            new BackupAndScheduleInputDto.SettingInputDto { Name = "compression-module", Value = "zip" },
            new BackupAndScheduleInputDto.SettingInputDto { Name = "snapshot-policy", Value = "Off" }
        }
        .Concat(extraSettings ?? [])
        .ToArray();

        var request = new BackupAndScheduleInputDto
        {
            Backup = new BackupAndScheduleInputDto.BackupInputDto
            {
                Name = backupName ?? $"API integration backup {Guid.NewGuid():N}",
                Description = "Integration test backup",
                TargetURL = BuildFileBackendUrl(backupTarget),
                Sources = sources ?? new[] { this.DATAFOLDER },
                Settings = settings,
                Filters = Array.Empty<BackupAndScheduleInputDto.FilterInputDto>(),
                Metadata = metadata ?? new Dictionary<string, string>()
            }
        };

        var response = await httpClient.PostAsJsonAsync("/api/v1/backups", request, JsonOptions).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<CreateBackupDto>(JsonOptions).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Backup creation response was empty");
        if (string.IsNullOrWhiteSpace(result.ID))
            throw new InvalidOperationException("Backup creation did not return an ID");
        return result.ID;
    }

    private async Task RestoreAndVerifyAsync(HttpClient httpClient, string backupId, string passphrase, string restoreFolder, string expectedContents)
    {
        var restoreResponse = await httpClient.PostAsJsonAsync(
            $"/api/v1/backup/{backupId}/restore",
            new RestoreInputDto(null, null, passphrase, "now", restoreFolder, true, false, false, null, null),
            JsonOptions).ConfigureAwait(false);
        restoreResponse.EnsureSuccessStatusCode();
        var task = await restoreResponse.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("Restore start response was empty");

        await WaitForTaskCompletionAsync(httpClient, task.ID).ConfigureAwait(false);
        await AssertTaskCompletedAsync(httpClient, task.ID).ConfigureAwait(false);

        var restoredFiles = Directory.GetFiles(restoreFolder, "*", SearchOption.AllDirectories);
        Assert.That(restoredFiles.Length, Is.EqualTo(1), "Expected a single restored file");
        var restoredContent = await File.ReadAllTextAsync(restoredFiles[0]).ConfigureAwait(false);
        Assert.That(restoredContent, Is.EqualTo(expectedContents));
    }

    private async Task<TaskStartedDto> RunTaskAndWaitAsync(HttpClient httpClient, string relativeUrl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, relativeUrl);
        var response = await httpClient.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("Task response was empty");
        await WaitForTaskCompletionAsync(httpClient, task.ID).ConfigureAwait(false);
        await AssertTaskCompletedAsync(httpClient, task.ID).ConfigureAwait(false);
        return task;
    }

    private static async Task WaitForTaskCompletionAsync(HttpClient httpClient, long taskId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var state = await GetTaskStateAsync(httpClient, taskId).ConfigureAwait(false);

            if (string.Equals(state.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                return;
            if (string.Equals(state.Status, "Failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(state.ErrorMessage ?? state.Exception ?? "Task failed");

            if (stopwatch.Elapsed > TimeSpan.FromMinutes(2))
                throw new TimeoutException($"Task {taskId} did not complete in the allotted time");

            await Task.Delay(250).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits for a task to finish, whether it completed or failed, and returns its final state.
    /// </summary>
    private static async Task<GetTaskStateDto> WaitForTaskToFinishAsync(HttpClient httpClient, long taskId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var state = await GetTaskStateAsync(httpClient, taskId).ConfigureAwait(false);

            if (string.Equals(state.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state.Status, "Failed", StringComparison.OrdinalIgnoreCase))
                return state;

            if (stopwatch.Elapsed > TimeSpan.FromMinutes(2))
                throw new TimeoutException($"Task {taskId} did not finish in the allotted time");

            await Task.Delay(250).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ExportConfigurationAsync(HttpClient httpClient, string backupId, bool exportPasswords = true)
    {
        var exportResponse = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/export", new { ExportPasswords = exportPasswords, Passphrase = (string?)null }).ConfigureAwait(false);
        exportResponse.EnsureSuccessStatusCode();
        return await exportResponse.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    private static async Task<string> ImportConfigurationAsync(HttpClient httpClient, byte[] configBytes, string? globalOptions = null)
    {
        var importRequest = new ImportBackupInputDto(
            Convert.ToBase64String(configBytes),
            cmdline: false,
            import_metadata: true,
            direct: true,
            temporary: false,
            passphrase: null,
            replace_settings: null,
            global_options: globalOptions);

        var response = await httpClient.PostAsJsonAsync("/api/v1/backups/import", importRequest, JsonOptions).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ImportBackupOutputDto>(JsonOptions).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Import response was empty");
        if (string.IsNullOrWhiteSpace(result.Id))
            throw new InvalidOperationException("Import did not return a backup ID");
        return result.Id;
    }

    private static async Task<BackupAndScheduleOutputDto[]> GetBackupsAsync(HttpClient httpClient)
    {
        var response = await httpClient.GetAsync("/api/v1/backups").ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BackupAndScheduleOutputDto[]>(JsonOptions).ConfigureAwait(false)
               ?? throw new InvalidOperationException("Backups list response was empty");
    }

    private static async Task<BackupDto> AssertBackupListedAsync(HttpClient httpClient, string backupId, string? expectedName = null)
    {
        var backups = await GetBackupsAsync(httpClient).ConfigureAwait(false);
        Assert.That(backups, Is.Not.Null.And.Not.Empty, "Backup list should not be empty");
        var match = backups
            .Select(entry => entry.Backup)
            .FirstOrDefault(backup => string.Equals(backup.ID, backupId, StringComparison.Ordinal));

        Assert.That(match, Is.Not.Null, $"Backup list should contain backup '{backupId}'");
        if (expectedName != null)
            Assert.That(match!.Name, Is.EqualTo(expectedName), "Backup list should report the expected name");

        return match!;
    }

    private static async Task AssertTaskCompletedAsync(HttpClient httpClient, long taskId)
    {
        var state = await GetTaskStateAsync(httpClient, taskId).ConfigureAwait(false);
        Assert.That(state.Status, Is.EqualTo("Completed").IgnoreCase, $"Task {taskId} should be completed");
        Assert.That(state.TaskFinished, Is.Not.Null, $"Task {taskId} should report a completion time");
        Assert.That(state.ErrorMessage, Is.Null, $"Task {taskId} should not report an error message");
        Assert.That(state.Exception, Is.Null, $"Task {taskId} should not report an exception");
    }

    private static async Task<GetTaskStateDto> GetTaskStateAsync(HttpClient httpClient, long taskId)
    {
        var response = await httpClient.GetAsync($"/api/v1/task/{taskId}").ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GetTaskStateDto>(JsonOptions).ConfigureAwait(false)
               ?? throw new InvalidOperationException("Task state response was empty");
    }

    private static Task<int> RunServerInBackgroundAsync(ApplicationSettings applicationSettings, string[] args)
    {
        var tcs = new TaskCompletionSource<int>();
        var thread = new Thread(() =>
        {
            try
            {
                var exitCode = ServerProgram.Main(applicationSettings, args);
                tcs.TrySetResult(exitCode);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true
        };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task DirectoryDeleteSafeAsync(string path)
    {
        if (!Directory.Exists(path))
            return;

        var retries = 5;
        while (true)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (IOException) when (--retries >= 0)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (--retries >= 0)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    /// <summary>
    /// A signin token is handed to a browser and could be read on the way there,
    /// so the server only accepts it once.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task SigninTokenOnlyWorksOnce_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = httpClient.BaseAddress };

            var issue = await client.PostAsJsonAsync("/api/v1/auth/issuesignintoken", new { password = "integration-test-password" }, JsonOptions).ConfigureAwait(false);
            issue.EnsureSuccessStatusCode();
            using var issued = JsonDocument.Parse(await issue.Content.ReadAsStringAsync().ConfigureAwait(false));
            var token = issued.RootElement.GetProperty("Token").GetString();

            var first = await client.PostAsJsonAsync("/api/v1/auth/signin", new { signinToken = token, rememberMe = false }, JsonOptions).ConfigureAwait(false);
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The first use of the token should sign in");

            var second = await client.PostAsJsonAsync("/api/v1/auth/signin", new { signinToken = token, rememberMe = false }, JsonOptions).ConfigureAwait(false);
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "The second use of the token should be refused");
            Assert.That(await second.Content.ReadAsStringAsync().ConfigureAwait(false), Does.Contain("already been used"));
        }).ConfigureAwait(false);
    }
}
