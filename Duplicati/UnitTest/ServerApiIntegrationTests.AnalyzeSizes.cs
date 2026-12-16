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
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The UI posts the sources, filters and options of the backup being edited, in camel case,
    /// and reads the totals by extension (#2467)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheSizesOfTheSourcesCanBeAnalyzedOverHttp_Async()
    {
        var source = Path.Combine(BASEFOLDER, "analyze-sizes-source");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "trace.etl"), new byte[3000]);
        File.WriteAllBytes(Path.Combine(source, "big.etl"), new byte[9000]);
        File.WriteAllBytes(Path.Combine(source, "notes.txt"), new byte[100]);
        File.WriteAllBytes(Path.Combine(source, "skip.log"), new byte[50]);

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var response = await httpClient.PostAsync("/api/v2/filesystem/analyze-sizes", Json(new JsonObject
            {
                ["sources"] = new JsonArray(Duplicati.Library.Common.IO.Util.AppendDirSeparator(source)),
                ["filters"] = new JsonArray("-*.log"),
                ["options"] = new JsonObject { ["skip-files-larger-than"] = "5000b" }
            })).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(response.IsSuccessStatusCode, Is.True, $"The request failed with {(int)response.StatusCode}: {body}");

            var root = (JsonNode.Parse(body) as JsonObject)!;
            Assert.That(GetIgnoreCase(root, "Success")!.GetValue<bool>(), Is.True, body);
            var data = (GetIgnoreCase(root, "Data") as JsonObject)!;
            Assert.That(GetIgnoreCase(data, "FileCount")!.GetValue<long>(), Is.EqualTo(2), body);
            Assert.That(GetIgnoreCase(data, "FileSize")!.GetValue<long>(), Is.EqualTo(3100), body);

            var extensions = (GetIgnoreCase(data, "Extensions") as JsonArray)!
                .Select(x => (GetIgnoreCase((JsonObject)x!, "Extension")!.GetValue<string>(), GetIgnoreCase((JsonObject)x!, "FileSize")!.GetValue<long>()))
                .ToArray();
            Assert.That(extensions, Is.EqualTo(new[] { (".etl", 3000L), (".txt", 100L) }), body);
        }).ConfigureAwait(false);
    }
}
