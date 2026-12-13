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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Server.Database;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The global options of the server can hold secrets. The endpoints that list them
    /// returned the values as they are stored, and a command line that was exported
    /// without passwords still carried them (GHSA-v7xv-8739-5q5r)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task GlobalPasswordOptionsAreNotReturnedByTheApi_Async()
    {
        const string mailPassword = "global-mail-value";
        const string placeholder = Connection.PASSWORD_PLACEHOLDER;

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            async Task<string> GetAsync(string path)
            {
                using var response = await httpClient.GetAsync(path).ConfigureAwait(false);
                var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(response.IsSuccessStatusCode, Is.True, content);
                return content;
            }

            Task<HttpResponseMessage> PatchAsync(Dictionary<string, string?> values)
                => httpClient.PatchAsJsonAsync("/api/v1/serversettings", values);

            (await PatchAsync(new() { ["--send-mail-password"] = mailPassword, ["--number-of-retries"] = "7" }).ConfigureAwait(false)).EnsureSuccessStatusCode();

            // The backup has no mail password of its own, so the exported one is the global one
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);

            var settings = await GetAsync("/api/v1/serversettings").ConfigureAwait(false);
            Assert.That(settings, Does.Not.Contain(mailPassword));
            Assert.That((string?)JsonNode.Parse(settings)!["--send-mail-password"], Is.EqualTo(placeholder));
            Assert.That((string?)JsonNode.Parse(settings)!["--number-of-retries"], Is.EqualTo("7"));

            var setting = await GetAsync("/api/v1/serversetting/--send-mail-password").ConfigureAwait(false);
            Assert.That(setting, Does.Not.Contain(mailPassword));
            Assert.That(setting, Does.Contain(placeholder));

            var defaults = await GetAsync("/api/v1/backupdefaults").ConfigureAwait(false);
            var applicationOptions = JsonNode.Parse(defaults)!["ApplicationOptions"]!.AsArray()
                .ToDictionary(n => (string)n!["Name"]!, n => (string?)n!["Value"]);
            Assert.That(defaults, Does.Not.Contain(mailPassword));
            Assert.That(applicationOptions["--send-mail-password"], Is.EqualTo(placeholder));
            Assert.That(applicationOptions["--number-of-retries"], Is.EqualTo("7"));

            foreach (var export in new[] { "export-cmdline", "export-argsonly" })
            {
                var withoutPasswords = await GetAsync($"/api/v1/backup/{backupId}/{export}").ConfigureAwait(false);
                Assert.That(withoutPasswords, Does.Not.Contain(mailPassword), export);
                Assert.That(withoutPasswords, Does.Not.Contain("send-mail-password"), export);
                Assert.That(withoutPasswords, Does.Not.Contain("integration-passphrase"), export);
                Assert.That(withoutPasswords, Does.Contain("--number-of-retries="), export);
            }

            // The client sends the options it did not change back as it got them, which keeps the stored secret
            (await PatchAsync(new() { ["--send-mail-password"] = placeholder, ["--number-of-retries"] = "8" }).ConfigureAwait(false)).EnsureSuccessStatusCode();
            (await httpClient.PutAsJsonAsync("/api/v1/serversetting/--send-mail-password", placeholder).ConfigureAwait(false)).EnsureSuccessStatusCode();

            foreach (var export in new[] { "export-cmdline", "export-argsonly" })
            {
                var withPasswords = await GetAsync($"/api/v1/backup/{backupId}/{export}?export-passwords=true").ConfigureAwait(false);
                Assert.That(withPasswords, Does.Contain(mailPassword), export);
                Assert.That(withPasswords, Does.Contain("--number-of-retries=8"), export);
                Assert.That(withPasswords, Does.Not.Contain(placeholder), export);
            }

            // A placeholder for an option that is not stored cannot be restored
            using var rejected = await PatchAsync(new() { ["--ftp-password"] = placeholder }).ConfigureAwait(false);
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        }).ConfigureAwait(false);
    }
}
