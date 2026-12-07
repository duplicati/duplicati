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
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A connection string is a saved destination, so one without a URL cannot be used by any backup.
/// The server stored it anyway, and a stored one could also be updated to have no URL.
/// </summary>
public partial class ServerApiIntegrationTests
{
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    [Category("Integration")]
    public async Task AConnectionStringWithoutAUrlIsRefused_Async(string? baseUrl)
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var created = await httpClient.PostAsync("/api/v2/connection-strings", Json(new JsonObject
            {
                ["Name"] = "Without a URL",
                ["Description"] = null,
                ["BaseUrl"] = baseUrl
            })).ConfigureAwait(false);
            var createdBody = await created.Content.ReadAsStringAsync().ConfigureAwait(false);
            AssertRefused(created.StatusCode, createdBody);

            var stored = await httpClient.GetStringAsync("/api/v2/connection-strings").ConfigureAwait(false);
            Assert.That(stored, Does.Not.Contain("Without a URL"), "Nothing should be stored");

            var validUrl = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "connection-with-url"));
            var valid = await httpClient.PostAsync("/api/v2/connection-strings", Json(new JsonObject
            {
                ["Name"] = "With a URL",
                ["Description"] = null,
                ["BaseUrl"] = validUrl
            })).ConfigureAwait(false);
            var validBody = await valid.Content.ReadAsStringAsync().ConfigureAwait(false);
            var data = GetIgnoreCase(JsonNode.Parse(validBody) as JsonObject, "Data") as JsonObject;
            var id = GetIgnoreCase(data, "ID")?.GetValue<long>() ?? 0;
            Assert.That(id, Is.GreaterThan(0), validBody);

            var updated = await httpClient.PutAsync($"/api/v2/connection-string/{id}", Json(new JsonObject
            {
                ["Name"] = "With a URL",
                ["Description"] = null,
                ["BaseUrl"] = baseUrl
            })).ConfigureAwait(false);
            var updatedBody = await updated.Content.ReadAsStringAsync().ConfigureAwait(false);
            AssertRefused(updated.StatusCode, updatedBody);

            var after = await httpClient.GetStringAsync($"/api/v2/connection-string/{id}").ConfigureAwait(false);
            var afterData = GetIgnoreCase(JsonNode.Parse(after) as JsonObject, "Data") as JsonObject;
            Assert.That(GetIgnoreCase(afterData, "BaseUrl")?.GetValue<string>(), Is.EqualTo(validUrl), "The stored URL should be kept");
        }).ConfigureAwait(false);
    }

    private static void AssertRefused(HttpStatusCode statusCode, string body)
    {
        // A request the binding rejects gets a plain 400; one the endpoint rejects gets a failure with HTTP-400
        if (statusCode == HttpStatusCode.BadRequest)
            return;

        Assert.That(statusCode, Is.EqualTo(HttpStatusCode.OK), body);
        var envelope = JsonNode.Parse(body) as JsonObject;
        Assert.That(GetIgnoreCase(envelope, "Success")?.GetValue<bool>(), Is.False, body);
        Assert.That(GetIgnoreCase(envelope, "StatusCode")?.GetValue<string>(), Is.EqualTo("HTTP-400"), body);
    }
}
