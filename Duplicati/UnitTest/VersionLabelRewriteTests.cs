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
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A purge and a repair write the filelist of a version again. The version must keep its label, in the
/// local database and in the new filelist, as a database recreate reads the labels from the newest one.
/// </summary>
public class VersionLabelRewriteTests : BasicSetupHelper
{
    private Dictionary<string, string?> Options => TestOptions.Expand(new { no_encryption = true });

    private async Task RunAsync(Func<Controller, Task> operation, object? extra = null)
    {
        using var c = new Controller("file://" + TARGETFOLDER, extra == null ? Options : Options.Expand(extra), null);
        await operation(c).ConfigureAwait(false);
    }

    /// <summary>
    /// The labels, oldest version first
    /// </summary>
    private async Task<string[]> LabelsAsync()
    {
        string[] labels = [];
        await RunAsync(async c => labels = (await c.ListAsync()).Filesets.OrderByDescending(x => x.Version).Select(x => x.Label ?? "").ToArray());
        return labels;
    }

    private async Task MakeVersionsAsync()
    {
        foreach (var label in new[] { "first", "second" })
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "keep.txt"), label);
            File.WriteAllText(Path.Combine(DATAFOLDER, "purge.txt"), label);
            await RunAsync(async c => TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER])), new { version_name = label });
            // The filelists are named by the second
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        Assert.That(await LabelsAsync(), Is.EqualTo(new[] { "first", "second" }));
    }

    private async Task RecreateAsync()
    {
        File.Delete(DBFILE);
        await RunAsync(async c => TestUtils.AssertResults(await c.RepairAsync()));
    }

    [Test]
    [Category("VersionLabel")]
    [TestCase("0,1", 2)]
    [TestCase("1", 1)]
    [TestCase("0", 1)]
    public async Task APurgeKeepsTheLabelsAsync(string versions, int rewritten)
    {
        await MakeVersionsAsync();
        await RunAsync(async c =>
        {
            var result = await c.PurgeFilesAsync(null, new FilterExpression("*purge.txt"));
            TestUtils.AssertResults(result);
            Assert.That(result.RewrittenFileLists, Is.EqualTo(rewritten));
        }, new { version = versions });
        Assert.That(await LabelsAsync(), Is.EqualTo(new[] { "first", "second" }), "After the purge");

        await RecreateAsync();
        Assert.That(await LabelsAsync(), Is.EqualTo(new[] { "first", "second" }), "After the recreate");
    }

    /// <summary>
    /// The new filelist has the name of the missing one, or another when the compression module is changed
    /// </summary>
    [Test]
    [Category("VersionLabel")]
    [TestCase("zip")]
    [TestCase("tzstd")]
    public async Task ARepairKeepsTheLabelsAsync(string module)
    {
        await MakeVersionsAsync();
        File.Delete(Directory.GetFiles(TARGETFOLDER, "*.dlist.*").OrderBy(x => x, StringComparer.Ordinal).Last());
        await RunAsync(async c => TestUtils.AssertResults(await c.RepairAsync()), new { compression_module = module });
        Assert.That(await LabelsAsync(), Is.EqualTo(new[] { "first", "second" }), "After the repair");

        await RecreateAsync();
        Assert.That(await LabelsAsync(), Is.EqualTo(new[] { "first", "second" }), "After the recreate");
    }
}
