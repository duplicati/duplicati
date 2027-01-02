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
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Listing only the backed up files that are no longer in the source, to find what was deleted (#2669)
/// </summary>
public class ListMissingFromSourceTests : BasicSetupHelper
{
    private string Data(params string[] parts) => Path.Combine([DATAFOLDER, .. parts]);

    private void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, path);
    }

    private async Task BackUpAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private async Task<string[]> ListAsync(Dictionary<string, string?> extra)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var option in extra)
            options[option.Key] = option.Value;

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.ListAsync([Path.Combine(DATAFOLDER, "*")], null);
        return result.Files.Select(x => x.Path).OrderBy(x => x).ToArray();
    }

    /// <summary>
    /// Backs up three files in two versions, and then deletes two of them
    /// </summary>
    private async Task BackUpAndDeleteAsync()
    {
        Write(Data("kept.txt"));
        Write(Data("deleted.txt"));
        await BackUpAsync();

        // A file that is only in the second version
        Write(Data("sub", "later.txt"));
        await BackUpAsync();

        File.Delete(Data("deleted.txt"));
        Directory.Delete(Data("sub"), true);
    }

    [Test]
    [Category("Targeted")]
    public async Task OnlyTheFilesThatAreGoneAreListedAsync([Values("true", "false")] string noLocalDb)
    {
        await BackUpAndDeleteAsync();

        var missing = await ListAsync(new() { ["list-missing-from-source"] = "true", ["no-local-db"] = noLocalDb });

        Assert.That(missing, Is.EqualTo(new[] { Data("deleted.txt"), Data("sub", "later.txt") }.OrderBy(x => x).ToArray()),
            "the deleted files are listed, and not the kept one or the folders");
    }

    [Test]
    [Category("Targeted")]
    public async Task EveryVersionCanBeSearchedAsync()
    {
        await BackUpAndDeleteAsync();

        // The oldest version does not hold the later file, but its deleted file is found
        var oldest = await ListAsync(new() { ["list-missing-from-source"] = "true", ["version"] = "1" });
        var all = await ListAsync(new() { ["list-missing-from-source"] = "true", ["all-versions"] = "true" });

        Assert.That(oldest, Is.EqualTo(new[] { Data("deleted.txt") }));
        Assert.That(all, Is.EqualTo(new[] { Data("deleted.txt"), Data("sub", "later.txt") }.OrderBy(x => x).ToArray()));
    }

    [Test]
    [Category("Targeted")]
    public async Task WithoutTheOptionEverythingIsListedAsync()
    {
        await BackUpAndDeleteAsync();

        var listed = await ListAsync(new());

        Assert.That(listed, Is.SupersetOf(new[] { Data("kept.txt"), Data("deleted.txt"), Data("sub", "later.txt") }));
    }
}
