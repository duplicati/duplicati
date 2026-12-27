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
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// An imported configuration always got a new local database, also when it was imported to get a
/// lost backup back and the database was still there (#2885).
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task ImportCanKeepTheDatabaseOfTheConfiguration_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.ImportKeepDatabasePathExtension));

            async Task<HttpResponseMessage> PostImportAsync(byte[] config, bool? keep, bool direct = true, bool temporary = false)
                => await httpClient.PostAsJsonAsync("/api/v1/backups/import", new ImportBackupInputDto(
                    Convert.ToBase64String(config), cmdline: false, import_metadata: false, direct: direct, passphrase: null, temporary: temporary,
                    replace_settings: null, keep_database_path: keep), JsonOptions).ConfigureAwait(false);

            async Task<JsonNode> ReadAsync(HttpResponseMessage response)
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.True, body);
                return JsonNode.Parse(body)!;
            }

            async Task AssertRefusedAsync(Task<HttpResponseMessage> request, string reason)
            {
                var response = await request.ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.False, body);
                Assert.That(body, Does.Contain(reason));
            }

            async Task<string> DatabaseOfAsync(string id)
                => (await ReadAsync(await httpClient.GetAsync($"/api/v1/backup/{id}").ConfigureAwait(false)).ConfigureAwait(false))["Backup"]!["DBPath"]!.ToString();

            // Removes the backup from the server, and leaves its database, like lost server settings do
            async Task ForgetAsync(string id)
            {
                var deleted = await ReadAsync(await httpClient.DeleteAsync($"/api/v1/backup/{id}?delete-local-db=false").ConfigureAwait(false)).ConfigureAwait(false);
                await WaitForTaskCompletionAsync(httpClient, deleted["ID"]!.GetValue<long>()).ConfigureAwait(false);
            }

            var original = await CreateBackupAsync(httpClient, "integration-passphrase", backupName: "Keep database").ConfigureAwait(false);

            // The database is outside the data folder, as in the report
            var database = Path.Combine(BASEFOLDER, "keep-database", "custom.sqlite");
            Directory.CreateDirectory(Path.GetDirectoryName(database)!);
            await File.WriteAllTextAsync(database, "database").ConfigureAwait(false);
            (await httpClient.PostAsJsonAsync($"/api/v1/backup/{original}/updatedb", new { path = database }).ConfigureAwait(false)).EnsureSuccessStatusCode();
            var config = await ExportConfigurationAsync(httpClient, original).ConfigureAwait(false);

            // The backup is still there: a second one must not use the same database
            await AssertRefusedAsync(PostImportAsync(config, keep: true), "already used by the backup").ConfigureAwait(false);
            await AssertRefusedAsync(PostImportAsync(config, keep: true, direct: false), "already used by the backup").ConfigureAwait(false);
            await AssertRefusedAsync(PostImportAsync(config, keep: true, temporary: true), "temporary backup").ConfigureAwait(false);
            await ForgetAsync(original).ConfigureAwait(false);
            Assert.That(File.Exists(database), Is.True);

            // Without the choice, the import makes a copy with its own database, as before
            foreach (var keep in new bool?[] { null, false })
            {
                var copy = (await ReadAsync(await PostImportAsync(config, keep).ConfigureAwait(false)).ConfigureAwait(false))["Id"]!.ToString();
                Assert.That(await DatabaseOfAsync(copy).ConfigureAwait(false), Is.Not.EqualTo(database));
                await ForgetAsync(copy).ConfigureAwait(false);
                var draft = await ReadAsync(await PostImportAsync(config, keep, direct: false).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(draft["data"]!["Backup"]!["DBPath"]?.ToString(), Is.Null.Or.Empty);
            }

            var kept = (await ReadAsync(await PostImportAsync(config, keep: true).ConfigureAwait(false)).ConfigureAwait(false))["Id"]!.ToString();
            Assert.That(await DatabaseOfAsync(kept).ConfigureAwait(false), Is.EqualTo(database));
            await ForgetAsync(kept).ConfigureAwait(false);

            // Imported to the editor: the editor gets the path, and saves the backup with it
            var edited = (await ReadAsync(await PostImportAsync(config, keep: true, direct: false).ConfigureAwait(false)).ConfigureAwait(false))["data"]!;
            Assert.That(edited["Backup"]!["DBPath"]!.ToString(), Is.EqualTo(database));
            var saved = await ReadAsync(await httpClient.PostAsync("/api/v1/backups?existingdb=true", new StringContent(edited.ToJsonString(), System.Text.Encoding.UTF8, "application/json")).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(await DatabaseOfAsync(saved["ID"]!.ToString()).ConfigureAwait(false), Is.EqualTo(database));

            // The database was taken after the import to the editor
            edited["Backup"]!["Name"] = "Keep database, second";
            await AssertRefusedAsync(httpClient.PostAsync("/api/v1/backups?existingdb=true", new StringContent(edited.ToJsonString(), System.Text.Encoding.UTF8, "application/json")), "already used by the backup").ConfigureAwait(false);
            await ForgetAsync(saved["ID"]!.ToString()).ConfigureAwait(false);

            // Another backup that uses the database through its --dbpath option
            var withOption = await CreateBackupAsync(httpClient, "integration-passphrase", backupName: "Keep database, option",
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "--dbpath", Value = database }]).ConfigureAwait(false);
            await AssertRefusedAsync(PostImportAsync(config, keep: true), "already used by the backup").ConfigureAwait(false);
            await ForgetAsync(withOption).ConfigureAwait(false);

            // The tool gives the path itself, as when the folder was moved
            var moved = Path.Combine(BASEFOLDER, "keep-database", "moved.sqlite");
            File.Move(database, moved);
            await AssertRefusedAsync(PostImportAsync(config, keep: true), "does not exist").ConfigureAwait(false);

            var exportFile = Path.Combine(BASEFOLDER, "keep-database.json");
            await File.WriteAllBytesAsync(exportFile, config).ConfigureAwait(false);
            using var toolClient = new HttpClient { BaseAddress = new Uri(httpClient.BaseAddress!, "/api/v1/") };
            toolClient.DefaultRequestHeaders.Authorization = httpClient.DefaultRequestHeaders.Authorization;
            var imported = await new CommandLine.ServerUtil.Connection(toolClient)
                .ImportBackupAsync(exportFile, null, false, new Dictionary<string, string> { ["dbpath"] = moved }, keepDatabasePath: true).ConfigureAwait(false);
            Assert.That(await DatabaseOfAsync(imported.ID).ConfigureAwait(false), Is.EqualTo(moved));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A database in the data folder is exported with a path relative to that folder, and an imported
    /// backup with that database has the versions of the original at once.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ImportThatKeepsTheDatabaseHasTheVersions_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            await File.WriteAllTextAsync(Path.Combine(this.DATAFOLDER, "keep.txt"), "content").ConfigureAwait(false);
            var original = await CreateBackupAsync(httpClient, "integration-passphrase", backupName: "Keep versions").ConfigureAwait(false);

            async Task<JsonNode> SendAsync(HttpMethod method, string path)
            {
                using var request = new HttpRequestMessage(method, path);
                var response = await httpClient.SendAsync(request).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.True, body);
                return JsonNode.Parse(body)!;
            }

            var started = await SendAsync(HttpMethod.Post, $"/api/v1/backup/{original}/run").ConfigureAwait(false);
            await WaitForTaskCompletionAsync(httpClient, started["ID"]!.GetValue<long>()).ConfigureAwait(false);
            var config = await ExportConfigurationAsync(httpClient, original).ConfigureAwait(false);
            Assert.That(Path.IsPathRooted(JsonNode.Parse(config)!["Backup"]!["DBPath"]!.ToString()), Is.False);

            var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/backup/{original}?delete-local-db=false").ConfigureAwait(false);
            await WaitForTaskCompletionAsync(httpClient, deleted["ID"]!.GetValue<long>()).ConfigureAwait(false);

            var response = await httpClient.PostAsJsonAsync("/api/v1/backups/import", new ImportBackupInputDto(
                Convert.ToBase64String(config), cmdline: false, import_metadata: false, direct: true, passphrase: null, temporary: false,
                replace_settings: null, keep_database_path: true), JsonOptions).ConfigureAwait(false);
            Assert.That(response.IsSuccessStatusCode, Is.True, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            var id = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false))!["Id"]!.ToString();

            var versions = (await SendAsync(HttpMethod.Get, $"/api/v1/backup/{id}/filesets").ConfigureAwait(false)).AsArray();
            Assert.That(versions.Count, Is.EqualTo(1), "The database has the version the original made");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A backup with the "--dbpath" option uses the database of the option and not the stored one,
    /// so the option names the database that has to exist and be free.
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ImportThatKeepsTheDatabaseChecksTheDatabaseOfTheOption_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<HttpResponseMessage> PostImportAsync(byte[] config)
                => await httpClient.PostAsJsonAsync("/api/v1/backups/import", new ImportBackupInputDto(
                    Convert.ToBase64String(config), cmdline: false, import_metadata: false, direct: true, passphrase: null, temporary: false,
                    replace_settings: null, keep_database_path: true), JsonOptions).ConfigureAwait(false);

            async Task AssertRefusedAsync(byte[] config, string reason)
            {
                var response = await PostImportAsync(config).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.False, body);
                Assert.That(body, Does.Contain(reason));
            }

            async Task ForgetAsync(string id)
            {
                var response = await httpClient.DeleteAsync($"/api/v1/backup/{id}?delete-local-db=false").ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.True, body);
                await WaitForTaskCompletionAsync(httpClient, JsonNode.Parse(body)!["ID"]!.GetValue<long>()).ConfigureAwait(false);
            }

            var database = Path.Combine(BASEFOLDER, "keep-database-option", "option.sqlite");
            Directory.CreateDirectory(Path.GetDirectoryName(database)!);
            await File.WriteAllTextAsync(database, "database").ConfigureAwait(false);

            // The backup has not run, so there is no database at its stored path
            var original = await CreateBackupAsync(httpClient, "integration-passphrase", backupName: "Keep database of option",
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "--dbpath", Value = database }]).ConfigureAwait(false);
            var config = await ExportConfigurationAsync(httpClient, original).ConfigureAwait(false);

            // The original still uses the database of the option
            await AssertRefusedAsync(config, "already used by the backup").ConfigureAwait(false);
            await ForgetAsync(original).ConfigureAwait(false);

            // The database of the option is free, and a missing one at the stored path does not matter
            var imported = await PostImportAsync(config).ConfigureAwait(false);
            var importedBody = await imported.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(imported.IsSuccessStatusCode, Is.True, importedBody);
            await ForgetAsync(JsonNode.Parse(importedBody)!["Id"]!.ToString()).ConfigureAwait(false);

            File.Delete(database);
            await AssertRefusedAsync(config, "does not exist").ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A server without the choice ignores it and imports with a new database, so the tool must
    /// not send the import to it.
    /// </summary>
    [Test]
    public void ServerUtilDoesNotImportToAServerThatCannotKeepTheDatabase()
    {
        var handler = new RecordingSystemInfoHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/api/v1/") };

        var ex = Assert.ThrowsAsync<CommandLine.ServerUtil.UserReportedException>(() => new CommandLine.ServerUtil.Connection(client)
            .ImportBackupAsync(Path.Combine(BASEFOLDER, "not-read.json"), null, false, new Dictionary<string, string>(), keepDatabasePath: true));

        Assert.That(ex!.Message, Does.Contain("existing local database"));
        Assert.That(handler.Requests, Is.EqualTo(new[] { "GET /api/v1/systeminfo" }));
    }

    /// <summary>
    /// Answers as a server that reports no API extensions, and records the requests
    /// </summary>
    private sealed class RecordingSystemInfoHandler : HttpMessageHandler
    {
        /// <summary>
        /// The requests that were made, as the method and the path
        /// </summary>
        public List<string> Requests { get; } = [];

        /// <inheritdoc/>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"APIExtensions\":[]}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
