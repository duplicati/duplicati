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
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace Duplicati.UnitTest;

/// <summary>
/// The filters of a purge are applied inside the selected paths, the same way as those of a restore
/// </summary>
[TestFixture]
public class PurgeFilterTests : BasicSetupHelper
{
    private string Local(string name) => Path.Combine(DATAFOLDER, name.Replace('/', Path.DirectorySeparatorChar));

    private async Task BackupFilesAsync(params string[] names)
    {
        foreach (var name in names)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Local(name))!);
            File.WriteAllText(Local(name), name);
        }

        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task PurgeAsync(string[]? paths, params string[] filters)
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.PurgeFilesAsync(paths, FilterExpression.Deserialize(filters)));
    }

    /// <summary>
    /// Finds the files in the latest version by opening one folder at a time, as the web UI does
    /// </summary>
    private async Task<string[]> BrowseAsync()
    {
        var found = new List<string>();
        var folders = new Queue<string>([Util.AppendDirSeparator(DATAFOLDER)]);
        using var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(TestOptions) { ["version"] = "0" }, null);
        while (folders.TryDequeue(out var folder))
        {
            var res = await c.ListFolderAsync([folder], 0, 0, false);
            TestUtils.AssertResults(res);
            foreach (var entry in res.Entries.Items)
            {
                found.Add(Path.GetRelativePath(DATAFOLDER, entry.Path).Replace(Path.DirectorySeparatorChar, '/'));
                if (entry.IsDirectory)
                    folders.Enqueue(entry.Path);
            }
        }

        return found.Select(x => x.TrimEnd('/')).ToArray();
    }

    [Test]
    [Category("Purge")]
    [Category("SelectionFilter")]
    public async Task APurgeKeepsExcludedFilesAndTheirFolders()
    {
        await BackupFilesAsync("site/index.txt", "site/cache/gone.txt", "site/uploads/photo.txt", "site/uploads/sub/logo.txt", "other/other.txt");
        await PurgeAsync([Local("site/") + "*"], "-" + Local("site/uploads/sub/logo.txt"));

        Assert.That(await BrowseAsync(), Is.EquivalentTo(new[]
        {
            "site", "site/uploads", "site/uploads/sub", "site/uploads/sub/logo.txt", "other", "other/other.txt"
        }), "The folders of the kept file must stay, and the others go");
    }

    [Test]
    [Category("Purge")]
    [Category("SelectionFilter")]
    public async Task APurgeNeverAddsPathsFromTheFilters()
    {
        await BackupFilesAsync("site/index.txt", "site/image.png", "other/other.txt");
        await PurgeAsync([Local("site/") + "*"], "+*.txt");

        Assert.That(await BrowseAsync(), Is.EquivalentTo(new[] { "site", "site/image.png", "other", "other/other.txt" }));
    }

    [Test]
    [Category("Purge")]
    [Category("SelectionFilter")]
    public async Task BlankPathsDoNotPurgeEverythingElse()
    {
        await BackupFilesAsync("a.txt", "b.txt");
        Assert.ThrowsAsync<UserInformationException>(() => PurgeAsync([""], "-" + Local("a.txt")));
        Assert.That(await BrowseAsync(), Is.EquivalentTo(new[] { "a.txt", "b.txt" }));
    }

    private int RunPurgeCommand(out string output, params string[] arguments)
    {
        using var writer = new StringWriter();
        var exitCode = Duplicati.CommandLine.Program.RunCommandLine(writer, writer, _ => { },
            [.. new[] { "purge", "file://" + TARGETFOLDER }, .. arguments, .. TestOptions.Select(x => $"--{x.Key}={x.Value}")]);
        output = writer.ToString();
        return exitCode;
    }

    [Test]
    [Category("Purge")]
    [Category("SelectionFilter")]
    public async Task ThePurgeCommandTakesPathsAndFiltersAsRestoreDoes()
    {
        await BackupFilesAsync("site/index.txt", "site/uploads/photo.txt", "other/bare.txt", "other/sub/bare.txt", "other/kept.txt", "other/filtered.txt");

        // Nothing here may be read as a request to purge what is not excluded
        Assert.That(RunPurgeCommand(out var output), Is.EqualTo(200), output);
        Assert.That(RunPurgeCommand(out output, "", "--exclude=" + Local("site/") + "*"), Is.EqualTo(200), output);

        Assert.That(RunPurgeCommand(out output, Local("site/"), "--exclude=" + Local("site/uploads/") + "*"), Is.EqualTo(0), output);
        Assert.That(await BrowseAsync(), Is.EquivalentTo(new[]
        {
            "site", "site/uploads", "site/uploads/photo.txt", "other", "other/bare.txt", "other/sub", "other/sub/bare.txt", "other/kept.txt", "other/filtered.txt"
        }), "A folder includes its contents, except what is excluded");

        Assert.That(RunPurgeCommand(out output, "bare.txt"), Is.EqualTo(0), output);
        Assert.That(RunPurgeCommand(out output, "--include=*filtered.txt"), Is.EqualTo(0), output);
        Assert.That(await BrowseAsync(), Is.EquivalentTo(new[]
        {
            "site", "site/uploads", "site/uploads/photo.txt", "other", "other/sub", "other/kept.txt"
        }), "A bare name is found in all folders, and filters work without paths");
    }
}
