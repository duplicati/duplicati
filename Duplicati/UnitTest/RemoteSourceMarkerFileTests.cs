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
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The files that leave a folder out of the backup, in a remote source on the form
/// "@mountpoint|url". They are looked up in the folder they are about, as in a local source.
/// </summary>
public class RemoteSourceMarkerFileTests : BasicSetupHelper
{
    private void Write(string relativePath, string text = "data")
    {
        var path = Path.Combine(DATAFOLDER, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>
    /// Backs up the data folder and gets the files in the backup
    /// </summary>
    /// <param name="remote">Whether the folder is given as a remote source or as a local one</param>
    /// <returns>The paths of the files, relative to the source, with forward slashes</returns>
    private async Task<string[]> BackUpAsync(bool remote)
    {
        var root = remote
            ? Path.Combine(Path.GetPathRoot(DATAFOLDER)!, "duplicati-virtual-markers")
            : DATAFOLDER;
        var source = remote
            ? $"@{root}|file://{DATAFOLDER.Replace('\\', '/')}?use-move-for-put=false"
            : root;

        var options = new Dictionary<string, string?>(TestOptions);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([source]));

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            return (await c.ListAsync(["*"], null)).Files
                .Where(x => !x.Path.EndsWith(Path.DirectorySeparatorChar))
                .Select(x => Path.GetRelativePath(root, x.Path).Replace('\\', '/'))
                .ToArray();
    }

    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnIgnoreFileLeavesOutItsOwnFolderAsync(bool remote)
    {
        Write("a.txt");
        Write("cache/CACHEDIR.TAG");
        Write("cache/b.txt");
        Write("docs/cache/CACHEDIR.TAG");
        Write("docs/cache/c.txt");
        Write("docs/d.txt");

        Assert.That(await BackUpAsync(remote), Is.EquivalentTo(new[] { "a.txt", "docs/d.txt" }));
    }

    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnIgnoreFileInTheSourceItselfDoesNotLeaveOutTheFoldersBelowAsync(bool remote)
    {
        Write("CACHEDIR.TAG");
        Write("a.txt");
        Write("docs/b.txt");
        Write("docs/deeper/c.txt");

        // The source folder is what the user asked for, so only the folders below it are checked
        Assert.That(await BackUpAsync(remote), Is.EquivalentTo(new[] { "CACHEDIR.TAG", "a.txt", "docs/b.txt", "docs/deeper/c.txt" }));
    }

    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnExclusionFileIsReadInAFolderBelowTheSourceAsync(bool remote)
    {
        Write("a.tmp");
        Write("docs/.duplicati-ignore", "*.tmp\n");
        Write("docs/b.tmp");
        Write("docs/c.txt");

        Assert.That(await BackUpAsync(remote), Is.EquivalentTo(new[] { "a.tmp", "docs/.duplicati-ignore", "docs/c.txt" }));
    }
}
