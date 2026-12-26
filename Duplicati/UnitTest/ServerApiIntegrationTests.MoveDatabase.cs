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
/// The stored database path of a backup is not used when the advanced option "dbpath" is set, so it
/// cannot be moved with the requests that change the stored path
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task ADatabaseWithThePathInAnOptionIsNotMoved_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var target = BuildFileBackendUrl(Path.Combine(BASEFOLDER, "movedb-target"));
            var database = Path.Combine(BASEFOLDER, "movedb-option.sqlite");
            var moved = Path.Combine(BASEFOLDER, "movedb-moved.sqlite");
            File.WriteAllText(database, "the database");

            var created = await httpClient.PostAsync("/api/v1/backups", Json(new JsonObject
            {
                ["Backup"] = new JsonObject
                {
                    ["Name"] = "Database path in an option",
                    ["TargetURL"] = target,
                    ["Sources"] = new JsonArray(this.DATAFOLDER),
                    ["Settings"] = new JsonArray(
                        new JsonObject { ["Name"] = "--no-encryption", ["Value"] = "true", ["Filter"] = "" },
                        new JsonObject { ["Name"] = "--dbpath", ["Value"] = database, ["Filter"] = "" })
                }
            })).ConfigureAwait(false);
            var body = await created.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(created.IsSuccessStatusCode, Is.True, body);
            var id = GetIgnoreCase((JsonNode.Parse(body) as JsonObject)!, "ID")!.GetValue<string>();

            foreach (var request in new[] { "movedb", "updatedb" })
            {
                var response = await httpClient.PostAsync($"/api/v1/backup/{id}/{request}", Json(new JsonObject { ["path"] = moved })).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), request);
                Assert.That(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Does.Contain("dbpath"));
            }

            Assert.That(File.Exists(database), Is.True);
            Assert.That(File.Exists(moved), Is.False);
        }).ConfigureAwait(false);
    }
}
