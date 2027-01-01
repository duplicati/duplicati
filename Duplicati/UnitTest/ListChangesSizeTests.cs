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
/// The sizes in a comparison of two versions are those of the files. Folders have no size.
/// </summary>
[TestFixture]
public class ListChangesSizeTests : BasicSetupHelper
{
    private string PathOf(params string[] parts) => Path.Combine([DATAFOLDER, .. parts]);

    private void Write(string folder, string name, int size)
    {
        Directory.CreateDirectory(PathOf(folder));
        File.WriteAllBytes(PathOf(folder, name), new byte[size]);
    }

    private async Task BackupAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    [Test]
    [Category("Targeted")]
    public async Task FoldersDoNotCountInTheSizes([Values] bool useDatabase)
    {
        Write("kept", "a.bin", 100);
        Write("removed", "b.bin", 20);
        Directory.CreateDirectory(PathOf("removed", "empty"));
        await BackupAsync();

        Directory.Delete(PathOf("removed"), true);
        Write("added", "c.bin", 3);
        Directory.CreateDirectory(PathOf("added", "empty"));
        await BackupAsync();

        var options = new Dictionary<string, string?>(TestOptions) { ["no-local-db"] = (!useDatabase).ToString() };
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.ListChangesAsync(null!, null!);
        TestUtils.AssertResults(results);

        Assert.That((results.AddedFolders, results.DeletedFolders), Is.EqualTo((2L, 2L)));
        Assert.That((results.PreviousSize, results.CurrentSize, results.AddedSize, results.DeletedSize), Is.EqualTo((120L, 103L, 3L, 20L)));
    }

    /// <summary>
    /// Another backup in the same folder has its own prefix, and is not a version of this one
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task VersionsWithAnotherPrefixAreNotCompared([Values] bool useDatabase)
    {
        Write("kept", "a.bin", 100);
        await BackupAsync();
        Write("added", "b.bin", 20);
        await BackupAsync();

        Write("other", "c.bin", 3);
        File.Delete(DBFILE + "-other");
        using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(TestOptions) { ["prefix"] = "other", ["dbpath"] = DBFILE + "-other" }, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var options = new Dictionary<string, string?>(TestOptions) { ["no-local-db"] = (!useDatabase).ToString() };
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var results = await c.ListChangesAsync(null!, null!);
            TestUtils.AssertResults(results);
            Assert.That((results.PreviousSize, results.CurrentSize), Is.EqualTo((100L, 120L)));
        }

        // The other lists read the versions from the destination in the same way
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var results = await c.ListFilesetsAsync();
            TestUtils.AssertResults(results);
            Assert.That(results.Filesets.Count(), Is.EqualTo(2));
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task AddedAndDeletedEmptyFoldersHaveNoSize()
    {
        Write("kept", "a.bin", 100);
        Directory.CreateDirectory(PathOf("removed"));
        await BackupAsync();

        Directory.Delete(PathOf("removed"));
        Directory.CreateDirectory(PathOf("added"));
        await BackupAsync();

        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        var results = await c.ListChangesAsync(null!, null!);
        TestUtils.AssertResults(results);
        Assert.That((results.PreviousSize, results.CurrentSize, results.AddedSize, results.DeletedSize), Is.EqualTo((100L, 100L, 0L, 0L)));
    }
}
