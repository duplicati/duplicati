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
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server tells a client that it pauses in the windows of the "pause-schedule" setting,
/// so the client only offers the setting on a server that uses it (#611)
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task SystemInfoReportsThePauseScheduleExtension_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.PauseScheduleExtension));
        }).ConfigureAwait(false);
    }

    [Test]
    [Category("Integration")]
    public async Task ThePauseScheduleIsSavedThroughTheServerSettings_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            const string schedule = "Mon-Fri 08:00-18:00;Sat,Sun 10:00-12:00";
            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string?> { ["pause-schedule"] = schedule }).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await ReadPauseScheduleAsync(httpClient).ConfigureAwait(false), Is.EqualTo(schedule));

            using var rejected = await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string?> { ["pause-schedule"] = "Mon 25:00-26:00" }).ConfigureAwait(false);
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await rejected.Content.ReadAsStringAsync().ConfigureAwait(false), Does.Contain("The pause schedule is not valid"));
            Assert.That(await ReadPauseScheduleAsync(httpClient).ConfigureAwait(false), Is.EqualTo(schedule), "A schedule that is not valid should not be stored");

            (await httpClient.PatchAsJsonAsync("/api/v1/serversettings", new Dictionary<string, string?> { ["pause-schedule"] = "" }).ConfigureAwait(false)).EnsureSuccessStatusCode();
            Assert.That(await ReadPauseScheduleAsync(httpClient).ConfigureAwait(false), Is.Null.Or.Empty);
        }).ConfigureAwait(false);
    }

    private static async Task<string?> ReadPauseScheduleAsync(System.Net.Http.HttpClient httpClient)
    {
        var settings = await httpClient.GetFromJsonAsync<Dictionary<string, string?>>("/api/v1/serversettings", JsonOptions).ConfigureAwait(false);
        return settings != null && settings.TryGetValue("pause-schedule", out var value) ? value : null;
    }
}
