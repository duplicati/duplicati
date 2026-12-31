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
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A file or folder that is listed but cannot be examined is warned about, and not left out in silence
/// </summary>
public class InaccessibleEntryTests : BasicSetupHelper
{
    /// <summary>
    /// The names in a folder without the search permission can be listed, but the entries cannot
    /// be examined, so they look as if they do not exist
    /// </summary>
    [Test]
    [Category("Targeted")]
    [Platform("Linux,MacOsX")]
    [UnsupportedOSPlatform("windows")]
    public async Task EntriesOfAFolderThatCannotBeEnteredAreWarnedAboutAsync()
    {
        if (Environment.UserName == "root")
            Assert.Ignore("The permissions of a folder do not stop root");

        var locked = Path.Combine(DATAFOLDER, "locked");
        Directory.CreateDirectory(Path.Combine(locked, "sub"));
        TestUtils.WriteTestFile(Path.Combine(DATAFOLDER, "file.txt"), 1024);
        TestUtils.WriteTestFile(Path.Combine(locked, "a.txt"), 1024);
        TestUtils.WriteTestFile(Path.Combine(locked, "sub", "b.txt"), 1024);
        TestUtils.WriteTestFile(Path.Combine(locked, "c.txt"), 1024);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        try
        {
            using var controller = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null);
            var result = await controller.BackupAsync([DATAFOLDER]);

            var warnings = result.Warnings.Where(w => w.Contains("PermissionDenied")).ToList();
            // The files are listed in any order, so the first one may be either of them
            Assert.That(warnings.Count, Is.EqualTo(1), "Only the first entry is warned about by its path: " + string.Join(Environment.NewLine, result.Warnings));
            Assert.That(warnings[0], Does.Contain(Util.AppendDirSeparator(locked)), "The warning names an entry of the folder");
            Assert.That(result.Warnings.Count(w => w.Contains("FolderEntriesNotExamined") && w.Contains(locked)), Is.EqualTo(1), "The rest of the folder is warned about once: " + string.Join(Environment.NewLine, result.Warnings));
            Assert.That(result.ExaminedFiles, Is.EqualTo(1), "Only the file outside the folder is backed up");
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The filters decide if the entry is warned about, as for an entry that can be examined
    /// </summary>
    [Test]
    [Category("Targeted")]
    [Platform("Linux,MacOsX")]
    [UnsupportedOSPlatform("windows")]
    public async Task AnExcludedEntryThatCannotBeExaminedGivesNoWarningAsync()
    {
        if (Environment.UserName == "root")
            Assert.Ignore("The permissions of a folder do not stop root");

        var locked = Path.Combine(DATAFOLDER, "locked");
        Directory.CreateDirectory(locked);
        TestUtils.WriteTestFile(Path.Combine(DATAFOLDER, "file.txt"), 1024);
        TestUtils.WriteTestFile(Path.Combine(locked, "a.tmp"), 1024);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        try
        {
            using var controller = new Library.Main.Controller("file://" + TARGETFOLDER, TestOptions, null);
            var result = await controller.BackupAsync([DATAFOLDER], new Library.Utility.FilterExpression("*.tmp", false));

            Assert.That(result.Warnings, Is.Empty);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
