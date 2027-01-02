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
using System.Collections.Generic;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Utility;
using Duplicati.WebserverCore.Endpoints.Shared;
using Duplicati.WebserverCore.Exceptions;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace Duplicati.UnitTest;

/// <summary>
/// The filters of a restore are applied inside the selected paths (issue #8371)
/// </summary>
[TestFixture]
public class RestoreFilterTests : BasicSetupHelper
{
    private static readonly string[] Entries = ["/a/", "/a/1.txt", "/a/b/", "/a/b/2.txt", "/a/b/c/3.txt", "/a/bb/4.txt", "/d/5.txt"];

    private static string[] Select(string[]? paths, params string[] filters)
    {
        var filter = PathSelectionFilter.Create(paths, SelectionFilterParser.Parse(filters));
        return Entries.Where(x => FilterExpression.Matches(filter, x)).ToArray();
    }

    [Test]
    [Category("SelectionFilter")]
    public void FiltersAreAppliedInsideThePaths()
    {
        var withoutB = new[] { "/a/", "/a/1.txt", "/a/bb/4.txt" };
        Assert.That(Select(["/a/*"], "-/a/b/*"), Is.EqualTo(withoutB));
        Assert.That(Select(["/a/*"], "-/a/b/"), Is.EqualTo(withoutB), "An excluded folder covers its contents");
        Assert.That(Select(["/a/*"], "-@/a/b/"), Is.EqualTo(withoutB), "A literal excluded folder covers its contents");
        Assert.That(Select(["/a/*"], "-[/a/b/.*]"), Is.EqualTo(withoutB));
        Assert.That(Select(["/a/*"], "+/a/b/2.txt", "-/a/b/*"), Is.EqualTo(new[] { "/a/", "/a/1.txt", "/a/b/2.txt", "/a/bb/4.txt" }), "The first match decides");
        Assert.That(Select(["/a/*"], "+*.txt"), Is.EqualTo(new[] { "/a/1.txt", "/a/b/2.txt", "/a/b/c/3.txt", "/a/bb/4.txt" }));
    }

    [Test]
    [Category("SelectionFilter")]
    public void AFolderPathCoversItsContents()
    {
        var allOfA = new[] { "/a/", "/a/1.txt", "/a/b/", "/a/b/2.txt", "/a/b/c/3.txt", "/a/bb/4.txt" };
        Assert.That(Select(["/a/"]), Is.EqualTo(allOfA), "A folder path selects the folder and its contents");
        Assert.That(Select(["/a/b/"]), Is.EqualTo(new[] { "/a/b/", "/a/b/2.txt", "/a/b/c/3.txt" }));
        Assert.That(Select(["@/a/b/"]), Is.EqualTo(new[] { "/a/b/", "/a/b/2.txt", "/a/b/c/3.txt" }), "A literal folder path covers its contents");
        Assert.That(Select(["/a/"], "-/a/b/"), Is.EqualTo(new[] { "/a/", "/a/1.txt", "/a/bb/4.txt" }), "An excluded folder still leaves out its contents");
        Assert.That(Select(["/a/1.txt"]), Is.EqualTo(new[] { "/a/1.txt" }), "A file path is unchanged");
    }

    [Test]
    [Category("SelectionFilter")]
    public void FiltersNeverAddPaths()
        => Assert.That(Select(["/a/1.txt"], "+/d/*", "-/a/b/*"), Is.EqualTo(new[] { "/a/1.txt" }));

    [Test]
    [Category("SelectionFilter")]
    public void WithoutPathsTheFiltersApplyToEverything()
    {
        Assert.That(Select(null, "-/a/*"), Is.EqualTo(new[] { "/d/5.txt" }));
        Assert.That(Select([""], "-/a/*"), Is.EqualTo(new[] { "/d/5.txt" }));
        Assert.That(Select(null), Is.EqualTo(Entries));
    }

    [Test]
    [Category("SelectionFilter")]
    public void InvalidFiltersAreRefused()
    {
        foreach (var filter in new[] { "/a/b/*", "-", "+", "", "-[(]", null })
            Assert.Throws<BadRequestException>(() => SelectionFilterParser.Parse(["-/x", filter!]), filter ?? "null");
    }

    [Test]
    [Category("SelectionFilter")]
    public void AStreamFollowsTheFileItBelongsTo()
    {
        static bool Selected(string path, string[]? paths, params string[] filters)
            => LocalRestoreDatabase.IsAlternateDataStreamSelected(
                PathSelectionFilter.Create(paths, SelectionFilterParser.Parse(filters)), path, path[..path.LastIndexOf(':')]);

        const string stream = @"C:\a\x.txt:Zone.Identifier";
        Assert.That(Selected(stream, [@"C:\a\*"]), Is.True);
        Assert.That(Selected(stream, [@"C:\a\x.txt"]), Is.True, "Selected with the file");
        Assert.That(Selected(stream, [stream]), Is.True, "Selected on its own");
        Assert.That(Selected(stream, [@"C:\b\*"]), Is.False);
        Assert.That(Selected(stream, [@"C:\a\*"], "+*.txt"), Is.True, "Included with the file");
        Assert.That(Selected(stream, [@"C:\a\*"], @"-C:\a\x.txt"), Is.False, "Left out with the file");
        Assert.That(Selected(stream, null, @"-C:\a\x.txt"), Is.False, "Left out with the file, without paths");
        Assert.That(Selected(stream, [@"C:\a\*"], "-*:Zone.Identifier"), Is.False, "Left out on its own");
        Assert.That(Selected(@"C:\a\b:stream", [@"C:\a\*"], @"-C:\a\b\*"), Is.False, "Left out with the folder");
    }

    [Test]
    [Category("SelectionFilter")]
    public async Task ARestoreLeavesOutExcludedFiles([Values] bool legacy, [Values] bool withoutDatabase)
    {
        foreach (var name in new[] { "site/index.txt", "site/uploads/photo.txt", "site/uploads-old/kept.txt", "other/other.txt" })
        {
            var path = Path.Combine(DATAFOLDER, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }

        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["restore-path"] = RESTOREFOLDER,
            ["restore-legacy"] = legacy.ToString(),
            ["no-local-db"] = withoutDatabase.ToString()
        };
        var site = Util.AppendDirSeparator(Path.Combine(DATAFOLDER, "site"));
        var filter = FilterExpression.Deserialize(["-" + Util.AppendDirSeparator(site + "uploads") + "*"]);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.RestoreAsync([site + "*"], filter));

        Assert.That(
            Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(File.ReadAllText),
            Is.EquivalentTo(new[] { "site/index.txt", "site/uploads-old/kept.txt" }));
        Assert.That(Directory.GetDirectories(RESTOREFOLDER, "uploads", SearchOption.AllDirectories), Is.Empty);
    }
}
