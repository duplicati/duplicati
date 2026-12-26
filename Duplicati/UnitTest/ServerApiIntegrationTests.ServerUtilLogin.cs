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

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using ServerUtilProgram = Duplicati.CommandLine.ServerUtil.Program;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// ServerUtil saves the login, uses it for the next command, and revokes it with the logout command
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ServerUtilSavesUsesAndRevokesTheLogin_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var address = httpClient.BaseAddress!;
            using var settingsFile = new Library.Utility.TempFile();
            File.WriteAllText(settingsFile, "[]");
            string[] options = ["--hosturl", address.ToString(), "--settings-file", settingsFile];

            Assert.That(await ServerUtilProgram.MainAsync(["login", "--password", "integration-test-password", .. options]).ConfigureAwait(false), Is.EqualTo(0));
            var (firstToken, _) = ReadSavedLogin(settingsFile);
            Assert.That(firstToken, Is.Not.Null.And.Not.Empty);

            // The saved login is used instead of a password, and replaced by the next one
            Assert.That(await ServerUtilProgram.MainAsync(["list-backups", .. options]).ConfigureAwait(false), Is.EqualTo(0));
            var (token, nonce) = ReadSavedLogin(settingsFile);
            Assert.That(token, Is.Not.Null.And.Not.Empty.And.Not.EqualTo(firstToken));

            Assert.That(await ServerUtilProgram.MainAsync(["logout", .. options]).ConfigureAwait(false), Is.EqualTo(0));
            Assert.That(ReadSavedLogin(settingsFile), Is.EqualTo(((string?)null, (string?)null)));

            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh") { Content = JsonContent.Create(new { Nonce = nonce }) };
            request.Headers.Add("Cookie", $"RefreshToken_{address.Port}={token}");
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = address };
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            // There is nothing to log out from now, and no password is asked for
            Assert.That(await ServerUtilProgram.MainAsync(["logout", .. options]).ConfigureAwait(false), Is.EqualTo(0));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the login that ServerUtil saved
    /// </summary>
    /// <param name="settingsFile">The settings file of ServerUtil</param>
    private static (string? Token, string? Nonce) ReadSavedLogin(string settingsFile)
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(settingsFile));
        var saved = settings.RootElement[0];
        return (saved.GetProperty("RefreshToken").GetString(), saved.GetProperty("RefreshNonce").GetString());
    }
}
