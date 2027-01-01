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
using Duplicati.Library.Main.Operation.Backup;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Exclusion files in the source folders, written like a .gitignore file (#5934)
/// </summary>
public class ExclusionFileTests : BasicSetupHelper
{
    [Test]
    [Category("Targeted")]
    [TestCase("*.tmp", "a.tmp", false, true)]
    [TestCase("*.tmp", "sub/deeper/a.tmp", false, true)]
    [TestCase("*.tmp", "a.tmp.txt", false, null)]
    [TestCase("build/", "build", true, true)]
    [TestCase("build/", "sub/build", true, true)]
    [TestCase("build/", "build", false, null)]
    [TestCase("/top.txt", "top.txt", false, true)]
    [TestCase("/top.txt", "sub/top.txt", false, null)]
    [TestCase("sub/file.txt", "sub/file.txt", false, true)]
    [TestCase("sub/file.txt", "other/sub/file.txt", false, null)]
    [TestCase("**/logs", "logs", true, true)]
    [TestCase("**/logs", "a/b/logs", true, true)]
    [TestCase("docs/**", "docs/a/b.txt", false, true)]
    [TestCase("docs/**", "docs", true, null)]
    [TestCase("a/**/z.txt", "a/z.txt", false, true)]
    [TestCase("a/**/z.txt", "a/b/c/z.txt", false, true)]
    [TestCase("file?.txt", "file1.txt", false, true)]
    [TestCase("file?.txt", "file10.txt", false, null)]
    [TestCase("[ab].txt", "b.txt", false, true)]
    [TestCase("[!ab].txt", "b.txt", false, null)]
    [TestCase("[!ab].txt", "c.txt", false, true)]
    [TestCase("\\#hash", "#hash", false, true)]
    [TestCase("# a comment", "# a comment", false, null)]
    [TestCase("trailing   ", "trailing", false, true)]
    public void APatternMatchesLikeAGitignoreFile(string pattern, string path, bool isFolder, bool? expected)
        => Assert.That(ExclusionFileRules.Parse(pattern, true).Match(path, isFolder), Is.EqualTo(expected));

    [Test]
    [Category("Targeted")]
    public void TheLastMatchingRuleDecides()
    {
        var rules = ExclusionFileRules.Parse("# temporary files\n\n*.tmp\r\n!keep.tmp\n", true);

        Assert.Multiple(() =>
        {
            Assert.That(rules.Match("a.tmp", false), Is.True);
            Assert.That(rules.Match("keep.tmp", false), Is.False, "the later line includes it again");
            Assert.That(rules.Match("a.txt", false), Is.Null);
        });
    }

    [Test]
    [Category("Targeted")]
    public void CaseIsComparedAsAsked()
    {
        Assert.That(ExclusionFileRules.Parse("*.TMP", true).Match("a.tmp", false), Is.Null);
        Assert.That(ExclusionFileRules.Parse("*.TMP", false).Match("a.tmp", false), Is.True);
    }

    private string Data(params string[] parts) => Path.Combine([DATAFOLDER, .. parts]);

    private void Write(string path, string text = "data")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<string[]> BackUpAsync(Dictionary<string, string?>? extraOptions = null)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var option in extraOptions ?? [])
            options[option.Key] = option.Value;

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            return (await c.ListAsync([Path.Combine(DATAFOLDER, "*")], null)).Files
                .Select(x => Path.GetRelativePath(DATAFOLDER, x.Path).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/'))
                .ToArray();
    }

    private void WriteTree()
    {
        Write(Data(".duplicati-ignore"), "*.tmp\nbuild/\n/top-only.txt\n");
        Write(Data("a.txt"));
        Write(Data("a.tmp"));
        Write(Data("top-only.txt"));
        Write(Data("build", "out.bin"));
        Write(Data("sub", "b.txt"));
        Write(Data("sub", "b.tmp"));
        Write(Data("sub", "top-only.txt"));
        Write(Data("sub", "build", "out.bin"));

        // A file further down takes precedence over the one above
        Write(Data("sub", "kept", ".duplicati-ignore"), "!*.tmp\n*.txt\n");
        Write(Data("sub", "kept", "c.tmp"));
        Write(Data("sub", "kept", "c.txt"));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheExclusionFilesLeaveOutWhatTheyMatchAsync()
    {
        WriteTree();
        var paths = await BackUpAsync();

        Assert.Multiple(() =>
        {
            Assert.That(paths, Is.SupersetOf(new[]
            {
                ".duplicati-ignore", "a.txt", "sub", "sub/b.txt", "sub/top-only.txt",
                "sub/kept", "sub/kept/.duplicati-ignore", "sub/kept/c.tmp",
            }));
            Assert.That(paths, Has.No.Member("a.tmp"));
            Assert.That(paths, Has.No.Member("sub/b.tmp"));
            Assert.That(paths, Has.No.Member("top-only.txt"), "an anchored line only matches at the folder of the file");
            Assert.That(paths.Where(x => x.Split('/').Contains("build")), Is.Empty, "a folder line leaves out the folder and what is in it");
            Assert.That(paths, Has.No.Member("sub/kept/c.txt"), "the file further down adds its own lines");
        });
    }

    [Test]
    [Category("Targeted")]
    public async Task AnEmptyNameReadsNoExclusionFilesAsync()
    {
        WriteTree();
        var paths = await BackUpAsync(new() { ["exclusion-file-name"] = "" });

        Assert.That(paths, Is.SupersetOf(new[] { "a.tmp", "top-only.txt", "build/out.bin", "sub/b.tmp", "sub/kept/c.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AnotherNameCanBeUsedAsync()
    {
        Write(Data(".backupignore"), "*.tmp\n");
        Write(Data(".duplicati-ignore"), "*.txt\n");
        Write(Data("a.tmp"));
        Write(Data("a.txt"));

        var paths = await BackUpAsync(new() { ["exclusion-file-name"] = ".backupignore" });

        Assert.That(paths, Has.Member("a.txt"));
        Assert.That(paths, Has.No.Member("a.tmp"));
    }
}
