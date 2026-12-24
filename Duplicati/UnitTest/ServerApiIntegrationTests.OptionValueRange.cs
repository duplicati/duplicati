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
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The system information tells a client the range the server accepts for
    /// --backup-test-percentage, so the client can point out a value the backup would
    /// reject only after it has uploaded everything (duplicati/ngclient#126)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheSystemInfoGivesTheRangeOfTheBackupTestPercentage_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);

            var option = systemInfo.GetProperty("Options").EnumerateArray()
                .Single(x => x.GetProperty("Name").GetString() == "backup-test-percentage");

            Assert.That(option.TryGetProperty("ValueRange", out var range), Is.True, "The option has no ValueRange");
            Assert.That(range.GetProperty("Minimum").GetString(), Is.EqualTo("0"));
            Assert.That(range.GetProperty("Maximum").GetString(), Is.EqualTo("100"));

            // The other fields are what they were
            Assert.That(option.GetProperty("Type").GetString(), Is.EqualTo("Decimal"));
            Assert.That(option.GetProperty("DefaultValue").GetString(), Is.EqualTo("0.1"));

        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The options whose accessor checks or clamps the value against fixed bounds publish
    /// those bounds, an option with only a smallest value publishes no largest one, and no
    /// other option of the server or of a module gets a range
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheSystemInfoGivesTheRangesOfTheOptionsWithFixedBounds_Async()
    {
        var expected = new Dictionary<string, (string Minimum, string? Maximum)>
        {
            ["backup-test-percentage"] = ("0", "100"),
            ["cpu-intensity"] = ("1", "10"),
            ["restore-cache-evict"] = ("0", "100"),
            ["restore-test-sample-percent"] = ("0", "100"),
            ["keep-versions"] = ("0", null),
            ["retention-policy-minimum-versions"] = ("0", null),
            ["number-of-retries"] = ("0", null),
            ["backup-test-samples"] = ("0", null),
            ["concurrency-block-hashers"] = ("1", null),
            ["concurrency-compressors"] = ("1", null),
            ["concurrency-fileprocessors"] = ("1", null),
            ["sync-keep-snapshots"] = ("0", null),
            ["restore-file-processors"] = ("1", null),
            ["restore-volume-downloaders"] = ("1", null),
            ["restore-volume-decryptors"] = ("1", null),
            ["restore-volume-decompressors"] = ("1", null),
            ["restore-channel-buffer-size"] = ("0", null),
        };

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var systemInfo = await httpClient.GetFromJsonAsync<JsonElement>("/api/v1/systeminfo", JsonOptions).ConfigureAwait(false);

            var ranges = AllOptions(systemInfo)
                .Where(x => x.TryGetProperty("ValueRange", out _))
                .GroupBy(x => x.GetProperty("Name").GetString()!)
                .ToDictionary(
                    x => x.Key,
                    x => x.Select(o => ReadRange(o.GetProperty("ValueRange"))).Distinct().Single());

            Assert.That(ranges, Is.EquivalentTo(expected));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a published range; a bound that is left out is null
    /// </summary>
    private static (string Minimum, string? Maximum) ReadRange(JsonElement range)
        => (range.GetProperty("Minimum").GetString()!,
            range.TryGetProperty("Maximum", out var maximum) ? maximum.GetString() : null);

    /// <summary>
    /// Returns the options of the server and of every module in the system information
    /// </summary>
    private static IEnumerable<JsonElement> AllOptions(JsonElement systemInfo)
    {
        foreach (var property in systemInfo.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                // A list of options, such as Options and ServerOnlyOptions
                if (item.TryGetProperty("Name", out _) && item.TryGetProperty("Type", out _))
                    yield return item;

                // A list of modules, each with options of its own
                if (item.TryGetProperty("Options", out var moduleOptions) && moduleOptions.ValueKind == JsonValueKind.Array)
                    foreach (var option in moduleOptions.EnumerateArray())
                        yield return option;
            }
        }
    }
}
