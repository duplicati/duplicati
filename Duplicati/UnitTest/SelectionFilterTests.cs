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

using System.Linq;
using Duplicati.Library.Utility;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The file picker sends an entry that is unchecked below a checked folder with a leading minus (issue #8371)
/// </summary>
[TestFixture]
public class SelectionFilterTests
{
    private static string[] Selected(params string[] selection)
        => new[] { "/a/", "/a/1.txt", "/a/b/", "/a/b/2.txt", "/a/b/c/3.txt", "/a/bb/4.txt", "/d/5.txt" }
            .Where(x => FilterExpression.Matches(Runner.CreateSelectionFilter(selection)!, x))
            .ToArray();

    [Test]
    public void ASelectionWithoutExcludesIsUsedAsItIs()
    {
        Assert.That(Runner.CreateSelectionFilter(null), Is.Null);
        Assert.That(Runner.CreateSelectionFilter([""]), Is.Null);
        Assert.That(Runner.CreateSelectionFilter(["/a/*", "@/a/-b.txt", "[/d/.*]"]), Is.Null);
    }

    [Test]
    public void ExcludesWinRegardlessOfTheOrder()
    {
        var expected = new[] { "/a/", "/a/1.txt", "/a/bb/4.txt" };
        Assert.That(Selected("/a/*", "-/a/b/*"), Is.EqualTo(expected));
        Assert.That(Selected("-/a/b/*", "/a/*"), Is.EqualTo(expected));
        Assert.That(Selected("[/a/.*]", "-[/a/b/.*]"), Is.EqualTo(expected));
    }

    [Test]
    public void AnExcludedFileKeepsTheRestOfTheFolder()
        => Assert.That(Selected("/a/*", "-@/a/b/2.txt"), Is.EqualTo(new[] { "/a/", "/a/1.txt", "/a/b/", "/a/b/c/3.txt", "/a/bb/4.txt" }));

    [Test]
    public void OnlyExcludesSelectEverythingElse()
        => Assert.That(Selected("-/a/*", ""), Is.EqualTo(new[] { "/d/5.txt" }));
}
