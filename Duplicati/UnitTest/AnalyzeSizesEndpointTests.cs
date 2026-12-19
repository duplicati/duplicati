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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Endpoints.V2;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The analyze-sizes request lets the UI show which file types take the most space
/// before the first backup (#2467)
/// </summary>
public class AnalyzeSizesEndpointTests : BasicSetupHelper
{
    [SetUp]
    public void WriteFiles()
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "trace1.etl"), new byte[3000]);
        Directory.CreateDirectory(Path.Combine(DATAFOLDER, "deep"));
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "deep", "trace2.ETL"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "notes.txt"), new byte[100]);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "README"), new byte[10]);
    }

    private Task<AnalyzeSizesResponseDto> AnalyzeAsync(string[]? filters = null, Dictionary<string, string>? options = null, CancellationToken cancelToken = default)
        => AnalyzeSizes.ExecuteAsync(new AnalyzeSizesRequestDto
        {
            Sources = [Duplicati.Library.Common.IO.Util.AppendDirSeparator(DATAFOLDER)],
            Filters = filters,
            Options = options
        }, cancelToken);

    [Test]
    [Category("Targeted")]
    public async Task TheFilesAreTotalledByExtensionLargestFirstAsync()
    {
        var response = await AnalyzeAsync();

        Assert.That(response.Success, Is.True, response.Error);
        Assert.That(response.Data!.FileCount, Is.EqualTo(4));
        Assert.That(response.Data.FileSize, Is.EqualTo(5110));
        Assert.That(response.Data.Extensions.Select(x => (x.Extension, x.FileCount, x.FileSize)), Is.EqualTo(new[]
        {
            (".etl", 2L, 5000L),
            (".txt", 1L, 100L),
            ("", 1L, 10L),
        }));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheFiltersOfTheBackupAreAppliedAsync()
    {
        // The exclusion the UI writes for an extension. A plain "-*.etl" leaves
        // trace2.ETL in on a case-sensitive file system, as the totals ignore case.
        var response = await AnalyzeAsync(filters: [@"-[(?i)(?s:.*)\.etl]"]);

        Assert.That(response.Success, Is.True, response.Error);
        Assert.That(response.Data!.Extensions.Select(x => x.Extension), Is.EqualTo(new[] { ".txt", "" }));
        Assert.That(response.Data.FileSize, Is.EqualTo(110));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheOptionsThatChooseFilesAreAppliedAsync()
    {
        var response = await AnalyzeAsync(options: new() { ["skip-files-larger-than"] = "2500b" });

        Assert.That(response.Success, Is.True, response.Error);
        Assert.That(response.Data!.Extensions.Single(x => x.Extension == ".etl").FileCount, Is.EqualTo(1));
    }

    [Test]
    [Category("Targeted")]
    public void OnlyTheOptionsThatChooseFilesArePassedOn()
    {
        var options = AnalyzeSizes.SelectScanOptions(new()
        {
            ["--exclude-files-attributes"] = "system,temporary",
            ["symlink-policy"] = "ignore",
            ["run-script-before"] = "evil.sh",
            ["send-mail-to"] = "someone@example.com",
            ["dbpath"] = "other.sqlite",
        });

        Assert.That(options.OrderBy(x => x.Key).Select(x => (x.Key, x.Value)), Is.EqualTo(new[]
        {
            ("exclude-files-attributes", "system,temporary"),
            ("symlink-policy", "ignore"),
        }));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheVariablesInSourcesAndFiltersAreExpandedAsync()
    {
        // The UI stores sources such as %MY_DOCUMENTS%/Pictures/ unexpanded
        const string name = "DUPLICATI_ANALYZE_SIZES_TEST";
        System.Environment.SetEnvironmentVariable(name, DATAFOLDER);
        try
        {
            var response = await AnalyzeSizes.ExecuteAsync(new AnalyzeSizesRequestDto
            {
                Sources = [$"%{name}%{Path.DirectorySeparatorChar}"],
                Filters = [$"-%{name}%{Path.DirectorySeparatorChar}deep{Path.DirectorySeparatorChar}"]
            }, CancellationToken.None);

            Assert.That(response.Success, Is.True, response.Error);
            Assert.That(response.Data!.FileCount, Is.EqualTo(3));
            Assert.That(response.Data.FileSize, Is.EqualTo(3110));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ARequestWithoutSourcesIsRefusedAsync()
    {
        var response = await AnalyzeSizes.ExecuteAsync(new AnalyzeSizesRequestDto { Sources = [" "] }, CancellationToken.None);

        Assert.That(response.Success, Is.False);
        Assert.That(response.StatusCode, Is.EqualTo("NoSources"));
    }

    [Test]
    [Category("Targeted")]
    public async Task ACancelledRequestIsReportedAsCancelledAsync()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        var response = await AnalyzeAsync(cancelToken: cancel.Token);

        Assert.That(response.Success, Is.False);
        Assert.That(response.StatusCode, Is.EqualTo("Cancelled"));
    }

    [Test]
    [Category("Targeted")]
    public async Task ACancelledRequestStopsTheWalkAsync()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        var results = await AnalyzeSizes.RunAsync([Duplicati.Library.Common.IO.Util.AppendDirSeparator(DATAFOLDER)], null, [], cancel.Token);

        Assert.That(results.FileCount, Is.Zero, "The walk should stop before it counts any file");
    }
}
