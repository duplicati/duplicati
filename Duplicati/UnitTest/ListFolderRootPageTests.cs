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
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The page of roots taken from all the roots of a version
/// </summary>
public class ListFolderRootPageTests
{
    private static IListFolderEntry[] Roots(int count)
        => Enumerable.Range(0, count)
            .Select(i => (IListFolderEntry)new LocalListDatabase.FolderEntry(i, $"/r{i:00}/", 0, true, false, DateTime.UnixEpoch, null))
            .ToArray();

    [Test]
    [Category("ListFolder")]
    public void NoRootsGiveAnEmptyPage()
    {
        var page = ListFolderHandler.GetPage(Roots(0), 0, 10);
        Assert.That(page.Items, Is.Empty);
        Assert.That((page.Page, page.PageSize, page.TotalPages, page.TotalCount), Is.EqualTo((0, 10, 0, 0L)));
    }

    [Test]
    [Category("ListFolder")]
    public void ThePagesTogetherAreAllTheRootsInOrder()
    {
        var roots = Roots(25);
        var pages = Enumerable.Range(0, 3).Select(p => ListFolderHandler.GetPage(roots, p * 10, 10)).ToArray();

        Assert.That(pages.SelectMany(p => p.Items).Select(x => x.Path), Is.EqualTo(roots.Select(x => x.Path)));
        Assert.That(pages.Select(p => p.Items.Count()), Is.EqualTo(new[] { 10, 10, 5 }));
        Assert.That(pages.Select(p => p.Page), Is.EqualTo(new[] { 0, 1, 2 }));
        Assert.That(pages.All(p => p.TotalPages == 3 && p.TotalCount == 25), Is.True);
    }

    [Test]
    [Category("ListFolder")]
    public void APagePastTheEndIsEmpty()
    {
        var page = ListFolderHandler.GetPage(Roots(20), 20, 10);
        Assert.That(page.Items, Is.Empty);
        Assert.That((page.Page, page.TotalPages, page.TotalCount), Is.EqualTo((2, 2, 20L)));
    }
}
