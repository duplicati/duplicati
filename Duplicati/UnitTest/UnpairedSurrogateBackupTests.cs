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
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup on Windows keeps names that hold a surrogate without its pair, which UTF-8 cannot write,
/// and a restore gives them back unchanged
/// </summary>
[TestFixture]
[Platform("Win")]
[SupportedOSPlatform("windows")]
public class UnpairedSurrogateBackupTests : BasicSetupHelper
{
    /// <summary>The files, by their path below the data folder, and their content</summary>
    private static readonly (string Path, string Content)[] Files =
    [
        // Two names that become the same when a surrogate is replaced by U+FFFD
        ("a\uD800.txt", "one"),
        ("a\uD801.txt", "two"),
        // A file in such a folder, with the second half of a pair in its name
        ("folder\uDBFF\\in\uDC00.txt", "inner"),
        // A real character in the range used for the bytes
        ("real\uEFFC.txt", "private use"),
        // A pair, which keeps its text
        ("emoji \U0001F600.txt", "emoji")
    ];

    /// <summary>
    /// Returns the paths and contents below a folder, read by .NET, which keeps the names as they are
    /// </summary>
    private static List<string> ReadAll(string folder)
        => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(x => Escape(Path.GetRelativePath(folder, x)) + "=" + File.ReadAllText(x))
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Writes a name with its code units, as the test output cannot show a surrogate without its pair
    /// </summary>
    private static string Escape(string name)
        => string.Concat(name.Select(c => c < 0x7F ? c.ToString() : $"<{(int)c:X4}>"));

    private void CreateFiles()
    {
        foreach (var (path, content) in Files)
        {
            var full = Path.Combine(DATAFOLDER, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    private async Task<Library.Interface.IBackupResults> BackupAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        var results = await c.BackupAsync([DATAFOLDER]);
        Assert.That(results.Errors, Is.Empty);
        Assert.That(results.Warnings, Is.Empty);
        return results;
    }

    private async Task RestoreAndCompareAsync()
    {
        var options = new Dictionary<string, string?>(TestOptions) { ["restore-path"] = RESTOREFOLDER, ["restore-permissions"] = "true" };
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var results = await c.RestoreAsync(null);
            Assert.That(results.Errors, Is.Empty);
            Assert.That(results.Warnings, Is.Empty);
        }

        Assert.That(ReadAll(RESTOREFOLDER), Is.EqualTo(ReadAll(DATAFOLDER)));
    }

    [Test]
    public async Task NamesWithUnpairedSurrogatesAreBackedUpAndRestored([Values] bool recreate)
    {
        CreateFiles();
        Assert.That((await BackupAsync()).AddedFiles, Is.EqualTo(Files.Length));

        var second = await BackupAsync();
        Assert.That((second.AddedFiles, second.DeletedFiles, second.ModifiedFiles), Is.EqualTo((0L, 0L, 0L)), "The stored paths must match the listed ones");

        if (recreate)
        {
            File.Delete(DBFILE);
            using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
            var results = await c.RepairAsync();
            Assert.That(results.Errors, Is.Empty);
            Assert.That(results.Warnings, Is.Empty);
        }

        await RestoreAndCompareAsync();
    }

    [Test]
    public async Task TheRestoreTestFindsTheFiles()
    {
        CreateFiles();
        await BackupAsync();

        var options = new Dictionary<string, string?>(TestOptions) { ["restore-test-sample-count"] = "100", ["restore-test-compare-source"] = "true" };
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.RestoreTestAsync();
        Assert.That(results.Errors, Is.Empty);
        Assert.That(results.Warnings, Is.Empty);
    }

    [Test]
    public void ALinkBelowSuchAFolderIsFollowed()
    {
        // A junction needs no privilege to make
        var inside = Path.Combine(DATAFOLDER, "t\uD800");
        var outside = Path.Combine(RESTOREFOLDER, "o\uD800");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        var junction = Path.Combine(RawFileName.EncodeUtf16(inside), "link");
        new SystemIOWindows().CreateJunction(junction, RawFileName.EncodeUtf16(outside));

        Assert.That(Util.ResolveAllLinks(Path.Combine(junction, "file")), Is.EqualTo(RawFileName.EncodeUtf16(Path.Combine(outside, "file"))));
        Assert.That(Util.IsPathInsideTarget(Path.Combine(junction, "file"), RawFileName.EncodeUtf16(inside)), Is.False);
        Assert.That(SystemIO.IO_OS.GetSymlinkTarget(new PathString(junction)), Is.EqualTo(RawFileName.EncodeUtf16(outside)));
    }
}
