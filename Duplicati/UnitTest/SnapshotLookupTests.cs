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
using System.Linq;
using Duplicati.Library.Snapshots;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A source that is a file adds its folder to the backup. The LVM and APFS snapshots only knew the
/// paths of the sources, so the lookup of the folder failed and no source was backed up.
/// </summary>
[TestFixture]
public class SnapshotLookupTests
{
    private static string? Find(string localPath, params string[] sources)
        => SnapshotLookup.FindByLocalPath(sources.Select(x => new KeyValuePair<string, string>(x, $"snapshot of {x}")).ToList(), localPath);

    [TestCase("/etc/")]
    [TestCase("/etc")]
    public void TheFolderOfASourceFileIsInTheSnapshotOfTheFile(string folder)
        => Assert.That(Find(folder, "/home/user/", "/etc/fstab"), Is.EqualTo("snapshot of /etc/fstab"));

    [Test]
    public void AFileInTheRootFolderHasTheRootFolder()
        => Assert.That(Find("/", "/file.txt"), Is.EqualTo("snapshot of /file.txt"));

    [Test]
    public void TheLongestSourceIsUsed()
        => Assert.That(Find("/home/user/data/file", "/home/", "/home/user/data/", "/home/user/"), Is.EqualTo("snapshot of /home/user/data/"));

    [Test]
    public void AFolderIsNotInTheSnapshotOfAFileWithAShorterName()
        => Assert.That(Find("/data/ab/", "/data/a", "/data/ab/c"), Is.EqualTo("snapshot of /data/ab/c"));

    [Test]
    public void ASourceFolderIsUsedBeforeASourceFile()
        => Assert.That(Find("/home/user/", "/home/user/file", "/home/"), Is.EqualTo("snapshot of /home/"));

    [TestCase("/etc/CACHEDIR.TAG", "/etc/fstab")]
    [TestCase("/CACHEDIR.TAG", "/file.txt")]
    public void AMarkerFileIsInTheSnapshotOfASourceFileInTheSameFolder(string marker, string source)
        => Assert.That(Find(marker, "/home/user/", source), Is.EqualTo($"snapshot of {source}"));

    [TestCase("/")]
    [TestCase("/var/")]
    [TestCase("/et/")]
    [TestCase("/etc/ssh/")]
    [TestCase("/etc/ssh/CACHEDIR.TAG")]
    public void OtherFoldersHaveNoSnapshot(string folder)
        => Assert.That(Find(folder, "/etc/fstab"), Is.Null);
}
