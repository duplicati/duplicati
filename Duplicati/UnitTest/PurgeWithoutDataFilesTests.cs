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

using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Purging when every data file is missing removes the contents of all versions, and that is most
/// likely a problem with the destination. Suggested in issue #8518.
/// </summary>
[TestFixture]
public class PurgeWithoutDataFilesTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private string[] RemoteFiles(string pattern)
        => Directory.GetFiles(TARGETFOLDER, pattern).OrderBy(x => x).ToArray();

    private async Task MakeBackupsAsync()
    {
        // The empty file and the folder can be kept with replaced metadata, so no version counts as fully broken
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "empty"), []);
        foreach (var name in new[] { "a", "b" })
        {
            File.WriteAllBytes(Path.Combine(DATAFOLDER, name), RandomNumberGenerator.GetBytes(100 * 1024));
            using var c = new Controller(Target, TestOptions, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeIsRefusedAndChangesNothingWhenAllDataFilesAreMissing()
    {
        await MakeBackupsAsync();
        var moved = Directory.CreateDirectory(Path.Combine(TARGETFOLDER, "moved")).FullName;
        foreach (var file in RemoteFiles("*.dblock.*"))
            File.Move(file, Path.Combine(moved, Path.GetFileName(file)));
        var before = RemoteFiles("*");

        using (var c = new Controller(Target, TestOptions, null))
        {
            var error = Assert.CatchAsync<UserInformationException>(async () => await c.PurgeBrokenFilesAsync(null));
            Assert.That(error!.HelpID, Is.EqualTo("CannotPurgeWithNoBlockVolumes"));
        }
        Assert.That(RemoteFiles("*"), Is.EqualTo(before));

        // Once the data files are back, the backup works as before
        foreach (var file in Directory.GetFiles(moved))
            File.Move(file, Path.Combine(TARGETFOLDER, Path.GetFileName(file)));
        Directory.Delete(moved);

        using (var c = new Controller(Target, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        using (var c = new Controller(Target, TestOptions.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(null));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore");
    }

    [Test]
    [Category("Purge")]
    public async Task PurgeStillWorksWhenSomeDataFilesAreLeft()
    {
        await MakeBackupsAsync();
        File.Delete(RemoteFiles("*.dblock.*").First());

        using (var c = new Controller(Target, TestOptions, null))
            Assert.That((await c.PurgeBrokenFilesAsync(null)).Errors, Is.Empty);
        using (var c = new Controller(Target, TestOptions, null))
            Assert.That((await c.BackupAsync([DATAFOLDER])).Errors, Is.Empty);
    }
}
