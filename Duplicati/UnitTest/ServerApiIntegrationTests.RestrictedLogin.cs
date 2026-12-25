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
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Server;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests of the restricted login: a second password that can run backups and restore files,
/// but can not see or change the setup of the backups (issue #2901)
/// </summary>
public partial class ServerApiIntegrationTests
{
    private const string RestrictedPassword = "restricted-login-password";

    /// <summary>
    /// The endpoints the restricted login can use, with the lowest level that can use them.
    /// Before an endpoint is added here, check that it does not return a password, a destination or
    /// a setting, and that the input can not be used to do more than the level allows.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> RestrictedLoginEndpoints = new Dictionary<string, string>
    {
        ["GET /api/v1/acknowledgements"] = "Read",
        ["POST /api/v1/auth/issuetoken/{operation}"] = "Read",
        ["GET /api/v1/backup/{id}"] = "Read",
        ["GET /api/v1/backup/{id}/files"] = "Read",
        ["GET /api/v1/backup/{id}/filesets"] = "Read",
        ["GET /api/v1/backup/{id}/isactive"] = "Read",
        ["POST /api/v1/backup/{id}/restore"] = "Restore",
        ["POST /api/v1/backup/{id}/run"] = "Backup",
        ["POST /api/v1/backup/{id}/start"] = "Backup",
        ["GET /api/v1/backups"] = "Read",
        ["GET /api/v1/changelog"] = "Read",
        ["GET /api/v1/licenses"] = "Read",
        ["GET /api/v1/notification/{id}"] = "Read",
        ["GET /api/v1/notifications"] = "Read",
        ["GET /api/v1/progressstate"] = "Read",
        ["GET /api/v1/serverstate"] = "Read",
        ["POST /api/v1/serverstate/pause"] = "Backup",
        ["POST /api/v1/serverstate/resume"] = "Backup",
        ["GET /api/v1/systeminfo"] = "Read",
        ["GET /api/v1/task/{taskid}"] = "Read",
        ["POST /api/v1/task/{taskid}/abort"] = "Backup",
        ["POST /api/v1/task/{taskid}/stop"] = "Backup",
        ["GET /api/v1/tasks"] = "Read",
        ["POST /api/v1/tasks/stop"] = "Backup",
        ["GET /api/v1/uisettings"] = "Read",
        ["GET /api/v1/uisettings/{scheme}"] = "Read",
        ["POST /api/v2/backup/list-filesets"] = "Read",
        ["POST /api/v2/backup/list-folder"] = "Read",
        ["POST /api/v2/backup/list-versions"] = "Read",
        ["POST /api/v2/backup/search"] = "Read",
    };

    /// <summary>
    /// Calls every endpoint of the server that needs a login, and expects that the restricted
    /// login is refused by all but those that are listed for its level
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    [TestCase("Read")]
    [TestCase("Backup")]
    [TestCase("Restore")]
    public async Task TheRestrictedLoginIsRefusedByAllOtherEndpoints_Async(string level)
    {
        string[] levels = ["Read", "Backup", "Restore"];
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.RestrictedLoginExtension));
            await SetMcpServerEnabledForRestrictedLoginTestAsync(httpClient).ConfigureAwait(false);
            using var restricted = await CreateRestrictedClientAsync(httpClient, level).ConfigureAwait(false);

            var endpoints = ((IEndpointRouteBuilder)Webserver.App).DataSources
                .SelectMany(x => x.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(x => x.Metadata.GetMetadata<IAuthorizeData>() != null)
                .SelectMany(x => (x.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                    .Select(method => (Method: method, Route: "/" + x.RoutePattern.RawText!.Trim('/'))))
                .Distinct()
                .ToList();
            Assert.That(endpoints.Count, Is.GreaterThan(100), "The endpoints of the server were not found");
            Assert.That(endpoints.Select(x => $"{x.Method} {x.Route}"), Is.SupersetOf(RestrictedLoginEndpoints.Keys));
            Assert.That(endpoints.Any(x => x.Route.StartsWith("/mcp", StringComparison.Ordinal)), Is.True, "The MCP endpoint is not in the list");

            var wrong = new List<string>();
            foreach (var (method, route) in endpoints)
            {
                var name = $"{method} {route}";
                if (RestrictedLoginEndpoints.TryGetValue(name, out var needed) && Array.IndexOf(levels, level) >= Array.IndexOf(levels, needed))
                    continue;

                using var request = new HttpRequestMessage(new HttpMethod(method), Regex.Replace(route, @"\{[^}]*\}", "1"));
                if (method != "GET")
                    request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var response = await restricted.SendAsync(request).ConfigureAwait(false);
                if (await GetStatusAsync(response).ConfigureAwait(false) != HttpStatusCode.Forbidden)
                    wrong.Add($"{name}: {(int)response.StatusCode}");
            }

            Assert.That(wrong, Is.Empty, "These endpoints did not refuse the restricted login");
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    public async Task TheRestrictedLoginDoesNotSeeTheSetupOfABackup_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, RestoreDownloadPassphrase, "Restricted view",
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "send-mail-username", Value = "mail-user-name" }]).ConfigureAwait(false);
            using var restricted = await CreateRestrictedClientAsync(httpClient, "Restore").ConfigureAwait(false);

            // The folder of the destination and the options are seen with full access, and not with the restricted login
            var targetName = Path.GetFileName(TARGETFOLDER.TrimEnd(Path.DirectorySeparatorChar));
            foreach (var url in new[] { "/api/v1/backups", $"/api/v1/backup/{backupId}" })
            {
                var full = await httpClient.GetStringAsync(url).ConfigureAwait(false);
                Assert.That(full, Does.Contain(targetName));
                // The list does not have the settings
                if (url != "/api/v1/backups")
                    Assert.That(full, Does.Contain("mail-user-name"));

                var limited = await restricted.GetStringAsync(url).ConfigureAwait(false);
                Assert.That(limited, Does.Contain("Restricted view").And.Contain("\"file://\""));
                Assert.That(limited, Does.Not.Contain(targetName).And.Not.Contain("mail-user-name").And.Not.Contain("dblock-size"));
                Assert.That(limited, Does.Not.Contain(".sqlite"));
            }

            var status = await (await restricted.PostAsync("/api/v1/auth/status", null).ConfigureAwait(false)).Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
            Assert.That(status.GetProperty("accessLevel").GetString(), Is.EqualTo("Restore"));
            var fullStatus = await (await httpClient.PostAsync("/api/v1/auth/status", null).ConfigureAwait(false)).Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
            Assert.That(fullStatus.GetProperty("accessLevel").GetString(), Is.EqualTo("Full"));

            // The hash of the password is not shown in the server settings
            Assert.That(await httpClient.GetStringAsync("/api/v1/serversettings").ConfigureAwait(false), Does.Not.Contain("restricted-login"));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    public async Task TheRestrictedLoginRunsABackupAndRestoresToItsFolders_Async()
    {
        await File.WriteAllTextAsync(Path.Combine(DATAFOLDER, "report.txt"), "restricted content").ConfigureAwait(false);
        var root = Path.Combine(BASEFOLDER, "restricted-restore");
        Directory.CreateDirectory(root);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, RestoreDownloadPassphrase).ConfigureAwait(false);
            using var restricted = await CreateRestrictedClientAsync(httpClient, "Restore", root).ConfigureAwait(false);

            await RunTaskAndWaitAsync(restricted, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            await RestoreAndVerifyAsync(restricted, backupId, RestoreDownloadPassphrase, Path.Combine(root, "sub"), "restricted content").ConfigureAwait(false);

            async Task<HttpStatusCode> RestoreAsync(string? path, Dictionary<string, string?>? options = null)
            {
                using var response = await restricted.PostAsJsonAsync($"/api/v1/backup/{backupId}/restore",
                    new RestoreInputDto(null, null, RestoreDownloadPassphrase, "now", path, true, false, false, null, null, options), JsonOptions).ConfigureAwait(false);
                return response.StatusCode;
            }

            var outside = Path.Combine(BASEFOLDER, "restricted-restore-outside");
            foreach (var refused in new[] { outside, root + "2", Path.Combine(root, "..", "restricted-restore-outside"), "relative", "@file://" + root, "file://" + root })
                Assert.That(await RestoreAsync(refused).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.Forbidden), $"A restore to {refused} must be refused");
            Assert.That(await RestoreAsync(root, new() { ["run-script-before"] = "x" }).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await RestoreAsync(root, new() { ["skip-existing-files"] = "true", ["run-script-before"] = "x" }).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(Directory.Exists(outside), Is.False);

            // Keeping the files that are there is a choice on the restore page
            Assert.That(await RestoreAsync(root, new() { ["skip-existing-files"] = "true" }).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK));

            // The files can be put back where they were
            File.Delete(Path.Combine(DATAFOLDER, "report.txt"));
            using (var response = await restricted.PostAsJsonAsync($"/api/v1/backup/{backupId}/restore",
                new RestoreInputDto(null, null, RestoreDownloadPassphrase, "now", null, true, false, false, null, null), JsonOptions).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false);
                await WaitForTaskCompletionAsync(restricted, task!.ID).ConfigureAwait(false);
            }
            Assert.That(await File.ReadAllTextAsync(Path.Combine(DATAFOLDER, "report.txt")).ConfigureAwait(false), Is.EqualTo("restricted content"));

            // The files can be downloaded, but not a bug report
            var (_, tempId) = await RestoreForDownloadAsync(restricted, backupId).ConfigureAwait(false);
            using (var bugreport = await restricted.PostAsync($"/api/v1/auth/issuetoken/bugreport?id={tempId}", null).ConfigureAwait(false))
                Assert.That(bugreport.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            // A lower level can not download what others have restored
            using var reader = await CreateRestrictedClientAsync(httpClient, "Read").ConfigureAwait(false);
            using (var download = await reader.PostAsync($"/api/v1/auth/issuetoken/{RestoreDownload.TokenOperation}?id={tempId}", null).ConfigureAwait(false))
                Assert.That(download.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    public async Task AChangeOfTheRestrictedLoginEndsItsSessions_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // A password is needed, and the folders must be full paths
            Assert.That(await SetRestrictedLoginAsync(httpClient, null, "Read").ConfigureAwait(false), Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await SetRestrictedLoginAsync(httpClient, RestrictedPassword, "Restore", "relative").ConfigureAwait(false), Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await SetRestrictedLoginAsync(httpClient, RestrictedPassword, "Read", BASEFOLDER).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.BadRequest));

            // The two passwords must differ, whichever is set last
            Assert.That(await SetRestrictedLoginAsync(httpClient, "integration-test-password", "Read").ConfigureAwait(false), Is.EqualTo(HttpStatusCode.BadRequest));
            using var first = await CreateRestrictedClientAsync(httpClient, "Read").ConfigureAwait(false);
            using (var response = await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string> { ["server-passphrase"] = RestrictedPassword }).ConfigureAwait(false))
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            (await first.GetAsync("/api/v1/backups").ConfigureAwait(false)).EnsureSuccessStatusCode();

            // The rules are changed with the password kept
            Assert.That(await SetRestrictedLoginAsync(httpClient, null, "Backup").ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK));
            using (var ended = await first.GetAsync("/api/v1/backups").ConfigureAwait(false))
                Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using var second = new HttpClient { BaseAddress = httpClient.BaseAddress };
            await AuthenticateAsync(second, RestrictedPassword).ConfigureAwait(false);
            (await second.GetAsync("/api/v1/backups").ConfigureAwait(false)).EnsureSuccessStatusCode();

            using (var removed = await httpClient.DeleteAsync("/api/v2/restricted-login").ConfigureAwait(false))
                Assert.That(await GetStatusAsync(removed).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK));
            using (var ended = await second.GetAsync("/api/v1/backups").ConfigureAwait(false))
                Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            using (var login = await second.PostAsJsonAsync("/api/v1/auth/login", new { password = RestrictedPassword }, JsonOptions).ConfigureAwait(false))
                Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            // The session with full access was not touched
            (await httpClient.GetAsync("/api/v1/serversettings").ConfigureAwait(false)).EnsureSuccessStatusCode();
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    [Category("Websocket")]
    public async Task TheRestrictedLoginGetsAPartOfTheWebsocketServices_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            await CreateBackupAsync(httpClient, RestoreDownloadPassphrase, "Restricted websocket").ConfigureAwait(false);
            var targetName = Path.GetFileName(TARGETFOLDER.TrimEnd(Path.DirectorySeparatorChar));
            using var restricted = await CreateRestrictedClientAsync(httpClient, "Read").ConfigureAwait(false);

            static async Task<string> GetTokenAsync(HttpClient client)
                => (await (await client.PostAsync("/api/v1/auth/issuetoken/websocket", null).ConfigureAwait(false)).Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("Token").GetString()!;

            using var fullSocket = await ConnectAuthenticatedWebsocketAsync(httpClient.BaseAddress!, await GetTokenAsync(httpClient).ConfigureAwait(false)).ConfigureAwait(false);
            using var socket = await ConnectAuthenticatedWebsocketAsync(httpClient.BaseAddress!, await GetTokenAsync(restricted).ConfigureAwait(false)).ConfigureAwait(false);

            foreach (var service in new[] { "ServerSettings", "RemoteControl", "SystemStatus", "Scheduler" })
                Assert.That((await SubscribeAsync(socket, service).ConfigureAwait(false)).GetProperty("Success").GetBoolean(), Is.False, service);

            // Both follow the list of backups, with the same order, and get their own view of it
            Assert.That((await SubscribeAsync(fullSocket, "BackupList").ConfigureAwait(false)).GetProperty("Success").GetBoolean(), Is.True);
            Assert.That(await ReceiveTextAsync(fullSocket).ConfigureAwait(false), Does.Contain(targetName));
            Assert.That((await SubscribeAsync(socket, "BackupList").ConfigureAwait(false)).GetProperty("Success").GetBoolean(), Is.True);
            Assert.That(await ReceiveTextAsync(socket).ConfigureAwait(false), Does.Contain("Restricted websocket").And.Not.Contain(targetName));

            await CreateBackupAsync(httpClient, RestoreDownloadPassphrase, "Second websocket").ConfigureAwait(false);
            Assert.That(await ReceiveTextAsync(fullSocket).ConfigureAwait(false), Does.Contain("Second websocket").And.Contain(targetName));
            Assert.That(await ReceiveTextAsync(socket).ConfigureAwait(false), Does.Contain("Second websocket").And.Not.Contain(targetName));

            // The connection ends with the session
            Assert.That(await SetRestrictedLoginAsync(httpClient, null, "Backup").ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK));
            Assert.That((int?)await ReadUntilClosedAsync(socket).ConfigureAwait(false), Is.EqualTo(4401));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    [Category("RestrictedLogin")]
    public async Task ServerUtilSetsAndRemovesTheRestrictedLogin_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            using var toolClient = new HttpClient { BaseAddress = new Uri(httpClient.BaseAddress!, "/api/v1/") };
            toolClient.DefaultRequestHeaders.Authorization = httpClient.DefaultRequestHeaders.Authorization;
            var connection = new CommandLine.ServerUtil.Connection(toolClient);

            var result = await connection.SetRestrictedLoginAsync(new(RestrictedPassword, WebserverCore.Abstractions.RestrictedLoginLevel.Restore, [BASEFOLDER])).ConfigureAwait(false);
            Assert.That(result.Level, Is.EqualTo(WebserverCore.Abstractions.RestrictedLoginLevel.Restore));
            Assert.That(result.RestoreRoots, Is.EqualTo(new[] { BASEFOLDER }));

            using var restricted = new HttpClient { BaseAddress = httpClient.BaseAddress };
            await AuthenticateAsync(restricted, RestrictedPassword).ConfigureAwait(false);

            await connection.RemoveRestrictedLoginAsync().ConfigureAwait(false);
            using var ended = await restricted.GetAsync("/api/v1/backups").ConfigureAwait(false);
            Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.ThrowsAsync<CommandLine.ServerUtil.UserReportedException>(connection.RemoveRestrictedLoginAsync);
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("RestrictedLogin")]
    [TestCase(true, "set-restricted-login", "secret", "--level", "Restore", "--restore-root", "/a", "/b")]
    [TestCase(true, "set-restricted-login", "--keep-password", "--level", "read")]
    [TestCase(true, "remove-restricted-login")]
    [TestCase(false, "set-restricted-login", "secret")]
    [TestCase(false, "set-restricted-login", "secret", "--level", "Admin")]
    public void ServerUtilReadsTheRestrictedLoginArguments(bool valid, params string[] args)
        => Assert.That(CommandLine.ServerUtil.Program.CreateRootCommand().Parse(args).Errors, valid ? Is.Empty : Is.Not.Empty);

    /// <summary>
    /// Turns the MCP endpoint on, as it answers that it does not exist otherwise
    /// </summary>
    private static async Task SetMcpServerEnabledForRestrictedLoginTestAsync(HttpClient httpClient)
    {
        using var response = await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string> { ["enable-mcp-server"] = "True" }).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Creates or changes the restricted login
    /// </summary>
    private static async Task<HttpStatusCode> SetRestrictedLoginAsync(HttpClient httpClient, string? password, string level, params string[] restoreRoots)
    {
        using var response = await httpClient.PutAsJsonAsync("/api/v2/restricted-login", new { Password = password, Level = level, RestoreRoots = restoreRoots }).ConfigureAwait(false);
        return await GetStatusAsync(response).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates or changes the restricted login, and logs in with it
    /// </summary>
    private static async Task<HttpClient> CreateRestrictedClientAsync(HttpClient httpClient, string level, params string[] restoreRoots)
    {
        Assert.That(await SetRestrictedLoginAsync(httpClient, RestrictedPassword, level, restoreRoots).ConfigureAwait(false), Is.EqualTo(HttpStatusCode.OK));
        var client = new HttpClient { BaseAddress = httpClient.BaseAddress };
        await AuthenticateAsync(client, RestrictedPassword).ConfigureAwait(false);
        return client;
    }

    /// <summary>
    /// Gets the status of a response. The V2 API reports a failure in the envelope of the response, and not in the HTTP status.
    /// </summary>
    private static async Task<HttpStatusCode> GetStatusAsync(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK || !response.RequestMessage!.RequestUri!.AbsolutePath.StartsWith("/api/v2/", StringComparison.Ordinal))
            return response.StatusCode;

        var envelope = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        if (envelope.GetProperty("Success").GetBoolean())
            return HttpStatusCode.OK;

        // Other errors, such as those of the user input, have a name in place of a status
        return int.TryParse(envelope.GetProperty("StatusCode").GetString()?.Replace("HTTP-", ""), out var status)
            ? (HttpStatusCode)status
            : HttpStatusCode.BadRequest;
    }

    private static async Task<JsonElement> SubscribeAsync(System.Net.WebSockets.ClientWebSocket socket, string service)
    {
        var message = JsonSerializer.Serialize(new { Version = 1, Id = service, Action = "sub", Service = service });
        await socket.SendAsync(Encoding.UTF8.GetBytes(message), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(await ReceiveTextAsync(socket).ConfigureAwait(false));
    }

    private static async Task<string> ReceiveTextAsync(System.Net.WebSockets.ClientWebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var content = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
            content.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(content.ToArray());
        }
    }
}
